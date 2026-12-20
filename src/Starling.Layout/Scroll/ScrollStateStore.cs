using System.Diagnostics;
using Starling.Css.Media;
using Starling.Dom;

namespace Starling.Layout.Scroll;

/// <summary>
/// The legal scroll offsets on one axis, in CSS px. The offset 0 shows the
/// scroll origin, so the range always contains it: <see cref="Min"/> is
/// negative when overflow on the side past the origin is reachable, as in a
/// reverse flex container, and <see cref="Max"/> is positive when the other
/// side overflows.
/// </summary>
public readonly record struct ScrollRange
{
    private ScrollRange(double min, double max)
    {
        Min = min;
        Max = max;
    }

    /// <summary>No scrolling on the axis.</summary>
    public static ScrollRange None => default;

    public double Min { get; }

    public double Max { get; }

    /// <summary>The range from <paramref name="min"/> to <paramref name="max"/>,
    /// widened to contain 0.</summary>
    public static ScrollRange Of(double min, double max) => new(Math.Min(0, min), Math.Max(0, max));

    /// <summary>The distance the offset can travel.</summary>
    public double Length => Max - Min;

    public double Clamp(double offset) => Math.Clamp(offset, Min, Max);
}

/// <summary>
/// Read-side snapshot of one scroll container's state. Offsets are CSS px,
/// already clamped to the legal range. The scrollport is the padding-box size
/// from the last layout (the <c>clientWidth</c>/<c>clientHeight</c> source),
/// and the ranges hold the legal offsets for the scrollable overflow of the
/// last layout.
/// </summary>
public readonly record struct ScrollState(
    double OffsetX,
    double OffsetY,
    double ScrollportWidth,
    double ScrollportHeight,
    ScrollRange RangeX,
    ScrollRange RangeY,
    bool PendingEvent)
{
    /// <summary>The scrollable overflow width: the <c>scrollWidth</c> source.</summary>
    public double OverflowWidth => ScrollportWidth + RangeX.Length;

    /// <summary>The scrollable overflow height: the <c>scrollHeight</c> source.</summary>
    public double OverflowHeight => ScrollportHeight + RangeY.Length;

    public double MinOffsetX => RangeX.Min;

    public double MinOffsetY => RangeY.Min;

    public double MaxOffsetX => RangeX.Max;

    public double MaxOffsetY => RangeY.Max;
}

/// <summary>
/// The one shared scroll store for a document.
/// Keyed by <see cref="Element"/> because boxes
/// are rebuilt on every relayout while elements are stable — the same pattern
/// the script-animation store uses. Holds, per scroll container: the clamped
/// offset, the scrollport (padding box) and scrollable overflow from the last
/// layout, and a pending-event flag set on any offset change (drained once per
/// frame by the frame pump). One extra root entry models the document
/// scroller.
/// </summary>
/// <remarks>
/// <para><b>Scrolling never dirties layout.</b> The offset is paint-time and
/// hit-test-time state only. <see cref="Write"/> clamps, stores, and flags —
/// it flushes nothing. Geometry flows the other way: the layout engine
/// measures scrollport + overflow into the store after each pass, then
/// <see cref="ReconcileAfterLayout"/> re-clamps every entry against the fresh
/// geometry (a clamp that moves an offset flags the event like any other
/// scroll).</para>
/// <para><b>Layout gate.</b> The layout engine brackets each pass with
/// <see cref="BeginLayoutPass"/>/<see cref="EndLayoutPass"/>; offset writes
/// during a pass throw in DEBUG builds. The offset must never feed a layout
/// input (e.g. <c>ConstraintSpace</c>) — a write mid-pass is the loudest
/// symptom of that bug.</para>
/// <para>Not thread-safe; same single-threaded use as the layout tree it
/// mirrors.</para>
/// </remarks>
public sealed class ScrollStateStore
{
    private struct Entry
    {
        public double X, Y;             // clamped offset
        public double PortW, PortH;     // scrollport = padding box
        public ScrollRange RangeX, RangeY;
        public ScrollEdges Scrolled;
        public bool Pending;            // scroll event owed to this target
        public int Generation;          // last layout pass that measured this entry
        public int MovedAt;             // OffsetVersion after the offset last moved
        public ScrollbarAxes Bars;      // when each axis shows its scrollbar
        public int GeometryAt;          // GeometryVersion after the bar geometry last changed
    }

    private struct StickyEntry
    {
        public StickyConstraints C;
        public int Generation;      // last layout pass that recorded this entry
    }

    private readonly Dictionary<Element, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Element, StickyEntry> _sticky = new(ReferenceEqualityComparer.Instance);
    private readonly List<Element> _scratch = [];
    private Entry _root;
    private ViewportOverflow _viewportOverflow;
    private int _generation;
    private int _layoutPassDepth;
    private long _geometryRecords;

    // ---- Reads (bindings, paint, hit testing) -------------------------------

    /// <summary>Snapshot for <paramref name="element"/>'s scroll container, or
    /// false when the element is not a scroll container in the current layout
    /// (and holds no offset written since).</summary>
    public bool TryGet(Element element, out ScrollState state)
    {
        if (_entries.TryGetValue(element, out var e))
        {
            state = Snapshot(in e);
            return true;
        }
        state = default;
        return false;
    }

    /// <summary>The document scroller's entry. Scrollport = viewport,
    /// overflow = page extent, offset = root scroll position (synced from the
    /// shell's root scroller in v1).</summary>
    public ScrollState Root => Snapshot(in _root);

    public ScrollEdges LastRelativeScroll(Element? element) =>
        element is null ? _root.Scrolled : _entries.GetValueOrDefault(element).Scrolled;

    /// <summary>The viewport's overflow from the last layout: <c>auto</c> on both axes before one.</summary>
    public ViewportOverflow ViewportOverflow => _viewportOverflow;

    /// <summary>Offset lookup shaped for the paint/hit-test scroll-offset
    /// funcs (<c>DisplayListBuilder.Build</c> et al.). (0,0) for non-scrollers.</summary>
    public (double X, double Y) GetOffset(Element element)
        => _entries.TryGetValue(element, out var e) ? (e.X, e.Y) : (0, 0);

    /// <summary>True when any sticky element recorded constraints in the last
    /// layout. Lets hot read paths (client rects) skip per-element shift
    /// lookups entirely on the overwhelmingly common sticky-free page.</summary>
    public bool HasStickyEntries => _sticky.Count > 0;

    /// <summary>The layout-time sticky constraints for <paramref name="element"/>,
    /// or false when the last layout recorded none (the element is not sticky,
    /// or no scroll model was attached to its layout).</summary>
    public bool TryGetStickyConstraints(Element element, out StickyConstraints constraints)
    {
        if (_sticky.TryGetValue(element, out var e))
        {
            constraints = e.C;
            return true;
        }
        constraints = default;
        return false;
    }

    /// <summary>
    /// The paint-time sticky shift for <paramref name="element"/> at the
    /// current scroll offsets — pure arithmetic over the recorded
    /// <see cref="StickyConstraints"/> and the bound scroller's offset, no
    /// layout. (0,0) for non-sticky elements.
    /// Shaped like <see cref="GetOffset"/> so paint/hit-test/rect paths can
    /// pre-bind it once. Runs per sticky box per scroll tick: two dictionary
    /// reads plus branches, nothing allocated.
    /// </summary>
    public (double X, double Y) GetStickyShift(Element element)
    {
        if (_sticky.Count == 0 || !_sticky.TryGetValue(element, out var e))
        {
            return (0, 0);
        }

        ref readonly var c = ref e.C;
        double offX, offY, portW, portH;
        if (c.Scroller is null)
        {
            offX = _root.X; offY = _root.Y; portW = _root.PortW; portH = _root.PortH;
        }
        else if (_entries.TryGetValue(c.Scroller, out var sc))
        {
            offX = sc.X; offY = sc.Y; portW = sc.PortW; portH = sc.PortH;
        }
        else
        {
            // The scroller's entry vanished mid-frame (it will reconcile on
            // the next layout). Treat as unscrolled rather than guessing.
            offX = 0; offY = 0; portW = 0; portH = 0;
        }

        return (ComputeAxisShift(c.NaturalX - offX, c.Width, c.Left, c.Right, portW,
                    c.NaturalX - c.CbX, c.CbRight - (c.NaturalX + c.Width)),
                ComputeAxisShift(c.NaturalY - offY, c.Height, c.Top, c.Bottom, portH,
                    c.NaturalY - c.CbY, c.CbBottom - (c.NaturalY + c.Height)));
    }

    /// <summary>
    /// One axis of the sticky shift. <paramref name="position"/> is the
    /// element's natural start edge in scrollport space (natural − offset).
    /// The doc's formula for <c>top: T</c>: when that position falls below
    /// <c>T</c>, shift down by the difference; mirrored for the end inset
    /// against the scrollport extent; and the result is clamped so the box
    /// never leaves its containing block — the available slack toward the end
    /// is <c>containingBlock.end − natural.end</c>, toward the start
    /// <c>natural.start − containingBlock.start</c>. When both insets are set
    /// and the scrollport is too small to honor both, the start inset is
    /// applied last and wins — the CSS over-constrained precedence
    /// (top/left beat bottom/right).
    /// </summary>
    private static double ComputeAxisShift(
        double position, double size, double? startInset, double? endInset,
        double portExtent, double slackToStart, double slackToEnd)
    {
        var target = position;
        if (endInset is { } e && target + size > portExtent - e)
        {
            target = portExtent - e - size;
        }

        if (startInset is { } st && target < st)
        {
            target = st;
        }

        var shift = target - position;
        if (shift == 0)
        {
            return 0;
        }

        // Containing-block clamp; a box larger than its CB has no slack.
        var lo = -Math.Max(0, slackToStart);
        var hi = Math.Max(0, slackToEnd);
        return Math.Clamp(shift, lo, hi);
    }

    /// <summary>True when any entry (or the root) owes a scroll event.</summary>
    public bool HasPendingEvents
    {
        get
        {
            if (_root.Pending)
            {
                return true;
            }

            foreach (var kv in _entries)
            {
                if (kv.Value.Pending)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Collect every element owing a scroll event into
    /// <paramref name="targets"/> (cleared first) and clear the flags;
    /// <paramref name="rootPending"/> reports (and clears) the document
    /// scroller's flag. The frame pump drains this once per frame,
    /// before <c>requestAnimationFrame</c> callbacks.
    /// </summary>
    public void DrainPendingEventTargets(List<Element> targets, out bool rootPending)
    {
        ArgumentNullException.ThrowIfNull(targets);
        targets.Clear();
        rootPending = _root.Pending;
        _root.Pending = false;
        foreach (var kv in _entries)
        {
            if (kv.Value.Pending)
            {
                targets.Add(kv.Key);
            }
        }

        foreach (var el in targets)
        {
            var e = _entries[el];
            e.Pending = false;
            _entries[el] = e;
        }
    }

    // ---- Writes (input routing, bindings) -----------------------------------

    /// <summary>
    /// Set <paramref name="element"/>'s scroll offset. Clamps to the legal
    /// range for the last-measured geometry, stores, and sets the
    /// pending-event flag when the offset actually moved. Flushes nothing —
    /// callers that need fresh geometry first (the <c>scrollTop</c> setter)
    /// flush layout before writing. Writes to a box that is not a scroll
    /// container clamp to (0,0), matching CSSOM's no-op semantics.
    /// </summary>
    public void Write(Element element, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(element);
        WriteDestination(element, x, y, relative: false);
    }

    /// <summary>Root-scroller variant of <see cref="Write"/>. The shells sync
    /// their root scroll position through here in v1.</summary>
    public void WriteRoot(double x, double y) => WriteDestination(null, x, y, relative: false);

    /// <summary>Coordinates are resolved CSS pixel offsets. Only relative operations change scroll direction.
    /// A null element targets the viewport.</summary>
    public void WriteDestination(Element? element, double x, double y, bool relative)
    {
        AssertNotInLayoutPass();
        var entry = element is null ? _root : _entries.GetValueOrDefault(element);
        if (!WriteEntry(ref entry, x, y, relative))
        {
            return;
        }

        entry.MovedAt = element is null ? ++OffsetVersion : RecordElementMove();
        if (element is null)
        {
            _root = entry;
        }
        else
        {
            _entries[element] = entry;
        }
    }

    /// <summary>
    /// Scrolls the document scroller for user input, such as a wheel or a key. [Spec] CSS
    /// Overflow 3 §3.1: the user cannot scroll an axis whose viewport overflow is
    /// <c>hidden</c>, so that axis keeps its offset. Script scrolls through <see cref="WriteRoot"/>.
    /// </summary>
    public void UserScrollRoot(double x, double y)
        => WriteRoot(
            _viewportOverflow.X == ViewportOverflowValue.Hidden ? _root.X : x,
            _viewportOverflow.Y == ViewportOverflowValue.Hidden ? _root.Y : y);

    /// <summary>
    /// Bumps every time any stored offset actually moves — script/input writes,
    /// post-layout re-clamps, and entry drops alike. Readers that cache work
    /// derived from scroll offsets compare it to detect a stale cache.
    /// </summary>
    public int OffsetVersion { get; private set; }

    // The hit index stores element offsets. The query supplies the document offset.
    internal int ElementOffsetVersion { get; private set; }

    private int RecordElementMove()
    {
        ElementOffsetVersion = ++OffsetVersion;
        return ElementOffsetVersion;
    }

    /// <summary>
    /// Bumps every time the geometry of a scrollbar can change: the document scroller's scrollport
    /// or scroll range changes, an axis of a scroll container starts or stops showing a bar, the
    /// scrollport or scroll range of an axis that shows one changes, or a container that shows a bar
    /// is dropped. An axis whose overflow is <c>scroll</c> always shows one, and an axis whose overflow
    /// is <c>auto</c> shows one while it has a scroll range. Readers that cache scrollbar paint compare
    /// it to detect a stale cache.
    /// </summary>
    public int GeometryVersion { get; private set; }

    // GeometryVersion after the document scroller's geometry, or an entry with bars that was dropped, last changed.
    private int _rootGeometryAt;
    private int _barsDroppedAt;

    /// <summary>Whether, since <see cref="GeometryVersion"/> was <paramref name="version"/>, only the
    /// scrollbars of the scroll containers in <paramref name="elements"/> changed.</summary>
    public bool GeometryChangedOnlyWithin(int version, IReadOnlySet<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (GeometryVersion == version)
        {
            return true;
        }

        if (_rootGeometryAt > version || _barsDroppedAt > version)
        {
            return false;
        }

        foreach (var (element, entry) in _entries)
        {
            if (entry.GeometryAt > version && !elements.Contains(element))
            {
                return false;
            }
        }

        return true;
    }

    // OffsetVersion after an entry with an offset was last dropped.
    private int _droppedAt;

    /// <summary>Whether, since <see cref="OffsetVersion"/> was <paramref name="version"/>, only the
    /// scroll containers in <paramref name="elements"/> moved: the document did not scroll, and no
    /// other container moved or lost its offset.</summary>
    public bool MovedOnlyWithin(int version, IReadOnlySet<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (OffsetVersion == version)
        {
            return true;
        }

        if (_root.MovedAt > version || _droppedAt > version)
        {
            return false;
        }

        foreach (var (element, entry) in _entries)
        {
            if (entry.MovedAt > version && !elements.Contains(element))
            {
                return false;
            }
        }

        return true;
    }

    // ---- Layout-side surface (internal: the layout engine only) -------------

    /// <summary>Marks a layout pass in progress: external offset writes are
    /// illegal until the matching <see cref="EndLayoutPass"/> (DEBUG throw).
    /// Also opens a new measurement generation so <see cref="ReconcileAfterLayout"/>
    /// can drop entries the new layout no longer measures. The gate is a
    /// counter, so a layout pass nested inside another (e.g. a flush forced
    /// mid-pass) cannot reopen the outer pass's gate early.</summary>
    internal void BeginLayoutPass()
    {
        _layoutPassDepth++;
        _generation++;
    }

    /// <summary>Closes one nesting level of the layout gate; offset writes are
    /// legal again when the outermost pass ends. Always runs (finally) so an
    /// aborted layout cannot wedge the gate shut; an unbalanced call is
    /// clamped rather than letting the gate go negative.</summary>
    internal void EndLayoutPass()
    {
        if (_layoutPassDepth > 0)
        {
            _layoutPassDepth--;
        }
    }

    /// <summary>Record a scroll container's fresh geometry. Offsets and the
    /// pending flag are preserved; clamping waits for
    /// <see cref="ReconcileAfterLayout"/> so one pass clamps everything once.</summary>
    internal void RecordGeometry(Element element, double scrollportWidth, double scrollportHeight, ScrollRange rangeX, ScrollRange rangeY,
        ScrollbarAxes bars)
    {
        _geometryRecords++;
        var known = _entries.TryGetValue(element, out var e);
        var port = e.PortW != scrollportWidth || e.PortH != scrollportHeight;
        var changed = known
            ? AxisChanged(e.Bars.PaintsX(e.RangeX), bars.PaintsX(rangeX), port || e.RangeX != rangeX)
              || AxisChanged(e.Bars.PaintsY(e.RangeY), bars.PaintsY(rangeY), port || e.RangeY != rangeY)
            : bars.Paints(rangeX, rangeY);
        if (changed)
        {
            e.GeometryAt = ++GeometryVersion;
        }

        e.Bars = bars;
        e.PortW = scrollportWidth;
        e.PortH = scrollportHeight;
        e.RangeX = rangeX;
        e.RangeY = rangeY;
        e.Generation = _generation;
        _entries[element] = e;
    }

    private static bool AxisChanged(bool painted, bool paints, bool geometryChanged)
        => painted != paints || (paints && geometryChanged);

    /// <summary>Record the document scroller's geometry (scrollport = viewport,
    /// overflow = page extent) and the viewport's overflow.</summary>
    internal void RecordRootGeometry(double scrollportWidth, double scrollportHeight, double overflowWidth, double overflowHeight,
        ViewportOverflow overflow)
    {
        var rangeX = ScrollRange.Of(0, overflowWidth - scrollportWidth);
        var rangeY = ScrollRange.Of(0, overflowHeight - scrollportHeight);
        if (_root.PortW != scrollportWidth || _root.PortH != scrollportHeight || _root.RangeX != rangeX || _root.RangeY != rangeY
            || _viewportOverflow != overflow)
        {
            _rootGeometryAt = ++GeometryVersion;
        }

        _viewportOverflow = overflow;

        _root.PortW = scrollportWidth;
        _root.PortH = scrollportHeight;
        _root.RangeX = rangeX;
        _root.RangeY = rangeY;
        _root.Generation = _generation;
    }

    /// <summary>Record one sticky element's layout-time constraints. Runs from
    /// the position pass, which walks the full tree every pass (full and
    /// incremental alike), so every live sticky element re-records each pass
    /// and stale entries are swept by generation in the reconcile steps.</summary>
    internal void RecordSticky(Element element, in StickyConstraints constraints)
    {
        _sticky[element] = new StickyEntry { C = constraints, Generation = _generation };
    }

    /// <summary>Drop sticky entries the pass that just ended did not re-record
    /// (the element left the tree or stopped being sticky). Shared by the full
    /// and scoped reconciles — unlike scroll geometry, sticky constraints are
    /// re-recorded by EVERY pass, so the generation test is exact for both.</summary>
    private void SweepStickyEntries()
    {
        if (_sticky.Count == 0)
        {
            return;
        }

        _scratch.Clear();
        foreach (var kv in _sticky)
        {
            if (kv.Value.Generation != _generation)
            {
                _scratch.Add(kv.Key);
            }
        }

        foreach (var el in _scratch)
        {
            _sticky.Remove(el);
        }

        _scratch.Clear();
    }

    /// <summary>
    /// Post-layout reconcile: re-clamp every entry against the geometry the
    /// pass just measured. When content shrank or a scrollport grew, the
    /// stored offset can exceed the new range — the clamp pulls it in and
    /// sets the pending-event flag like any other scroll. Entries the pass
    /// did not measure (the element stopped being a scroll container, or left
    /// the tree) are dropped; their next appearance starts at offset (0,0),
    /// matching engine behavior for display:none round-trips.
    /// </summary>
    internal void ReconcileAfterLayout()
    {
        SweepStickyEntries();
        if (ClampEntry(ref _root))
        {
            _root.MovedAt = ++OffsetVersion;
        }

        if (_entries.Count == 0)
        {
            return;
        }

        _scratch.Clear();
        foreach (var kv in _entries)
        {
            _scratch.Add(kv.Key);
        }

        foreach (var el in _scratch)
        {
            var e = _entries[el];
            if (e.Generation != _generation)
            {
                _entries.Remove(el);
                if (e.Bars.Paints(e.RangeX, e.RangeY))
                {
                    _barsDroppedAt = ++GeometryVersion;
                }
                if (e.X != 0 || e.Y != 0)
                {
                    _droppedAt = RecordElementMove();
                }

                continue;
            }
            if (ClampEntry(ref e))
            {
                e.MovedAt = RecordElementMove();
                _entries[el] = e;
            }
        }
        _scratch.Clear();
    }

    /// <summary>
    /// Scoped-pass reconcile (incremental relayout): re-clamp every entry and
    /// the root against their current geometry, with no generation-based
    /// dropping — a scoped pass deliberately re-measures only relaid scroll
    /// containers, so an unmeasured entry is fresh, not stale. The layout
    /// session drops dead entries itself (element detached or no longer a
    /// scroll container) before calling this.
    /// </summary>
    internal void ClampAllEntries()
    {
        SweepStickyEntries();
        if (ClampEntry(ref _root))
        {
            _root.MovedAt = ++OffsetVersion;
        }

        if (_entries.Count == 0)
        {
            return;
        }

        _scratch.Clear();
        foreach (var kv in _entries)
        {
            _scratch.Add(kv.Key);
        }

        foreach (var el in _scratch)
        {
            var e = _entries[el];
            if (ClampEntry(ref e))
            {
                e.MovedAt = RecordElementMove();
                _entries[el] = e;
            }
        }
        _scratch.Clear();
    }

    /// <summary>Copy every entry's element into <paramref name="into"/>
    /// (cleared first) so the layout session can audit entries against the
    /// live box tree without iterating the dictionary it mutates.</summary>
    internal void CollectEntryElements(List<Element> into)
    {
        into.Clear();
        foreach (var kv in _entries)
        {
            into.Add(kv.Key);
        }
    }

    /// <summary>Drop one entry — the scoped-pass equivalent of the
    /// generation-mismatch drop in <see cref="ReconcileAfterLayout"/>.</summary>
    internal void RemoveEntry(Element element)
    {
        if (!_entries.Remove(element, out var e))
        {
            return;
        }

        if (e.Bars.Paints(e.RangeX, e.RangeY))
        {
            _barsDroppedAt = ++GeometryVersion;
        }

        if (e.X != 0 || e.Y != 0)
        {
            _droppedAt = RecordElementMove();
        }
    }

    /// <summary>Total <see cref="RecordGeometry"/> calls over this store's
    /// lifetime — the observable that pins re-measurement scoping in tests
    /// (an untouched scroll container's entry is never re-recorded by an
    /// incremental relayout of a sibling).</summary>
    internal long GeometryRecords => _geometryRecords;

    // ---- Internals -----------------------------------------------------------

    private static ScrollState Snapshot(ref readonly Entry e)
        => new(e.X, e.Y, e.PortW, e.PortH, e.RangeX, e.RangeY, e.Pending);

    /// <summary>Clamp-and-store an offset write into <paramref name="e"/>.
    /// Returns true when the offset moved (flag set).</summary>
    private static bool WriteEntry(ref Entry e, double x, double y, bool relative)
    {
        if (double.IsNaN(x))
        {
            x = 0;
        }

        if (double.IsNaN(y))
        {
            y = 0;
        }

        var nx = e.RangeX.Clamp(x);
        var ny = e.RangeY.Clamp(y);
        if (nx == e.X && ny == e.Y)
        {
            return false;
        }

        if (relative && nx != e.X)
        {
            e.Scrolled = (e.Scrolled & ScrollEdges.Y) | (nx > e.X ? ScrollEdges.Right : ScrollEdges.Left);
        }

        if (relative && ny != e.Y)
        {
            e.Scrolled = (e.Scrolled & ScrollEdges.X) | (ny > e.Y ? ScrollEdges.Bottom : ScrollEdges.Top);
        }

        e.X = nx;
        e.Y = ny;
        e.Pending = true;
        return true;
    }

    /// <summary>Re-clamp one entry's offset against the geometry last recorded for it, after a
    /// relayout of that container alone.</summary>
    internal void ClampEntry(Element element)
    {
        if (_entries.TryGetValue(element, out var e) && ClampEntry(ref e))
        {
            e.MovedAt = RecordElementMove();
            _entries[element] = e;
        }
    }

    /// <summary>Re-clamp <paramref name="e"/>'s offset against its own
    /// geometry. Returns true when the offset moved (flag set).</summary>
    private static bool ClampEntry(ref Entry e)
    {
        var nx = e.RangeX.Clamp(e.X);
        var ny = e.RangeY.Clamp(e.Y);
        if (nx == e.X && ny == e.Y)
        {
            return false;
        }

        e.X = nx;
        e.Y = ny;
        e.Pending = true;
        return true;
    }

    /// <summary>The scroll invariant, loud: nothing may write a scroll
    /// offset while layout is running — the offset is not a layout input, and
    /// a write mid-pass means some layout code is reading it back in.
    /// Compiled out of release
    /// builds.</summary>
    [Conditional("DEBUG")]
    private void AssertNotInLayoutPass()
    {
        if (_layoutPassDepth > 0)
        {
            throw new InvalidOperationException(
                "ScrollStateStore offset write during a layout pass. Scroll offsets are paint/hit-test state. Layout must never read or write them.");
        }
    }
}
