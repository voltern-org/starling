// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Compositor;
using Starling.Dom;

namespace Starling.Layout.Scroll;

internal enum SnapStrictness
{
    None = 0,
    Proximity,
    Mandatory,
}

internal enum SnapAlign
{
    None = 0,
    Start,
    End,
    Center,
}

internal readonly record struct SnapTargetKey(Element? Element, PseudoElement? Pseudo);

internal sealed class SnapCandidate
{
    public required Rect Area { get; init; }
    public required double Point { get; init; }
    public required bool Large { get; init; }
    public required double RangeLow { get; init; }
    public required double RangeHigh { get; init; }
    public required bool Always { get; init; }
    public required int Order { get; init; }
    public required SnapTargetKey Key { get; init; }

    // CSS Scroll Snap 1 §4.1.3: aligned areas can separate on relayout.
    // Prefer the focused or targeted area before falling back to tree order.
    public int Priority => Key.Element is { OwnerDocument: { } doc } element
        && (doc.FocusedElement == element || doc.TargetElement == element) ? 1 : 0;
}

internal sealed class SnapAxis
{
    public SnapStrictness Strictness { get; init; }
    public List<SnapCandidate> Candidates { get; init; } = [];
    public bool Snaps => Strictness == SnapStrictness.Mandatory && Candidates.Count != 0;
}

internal readonly record struct SnapResolution(double X, double Y, SnapTargetKey? XKey, SnapTargetKey? YKey);

/// <summary>
/// CSS Scroll Snap 1 snap positions for one scroll container. Snap areas are
/// measured from the laid-out box tree and a programmatic destination is
/// resolved against them (sections 4-6).
/// </summary>
internal sealed class ScrollSnapContainer
{
    public required double PortW { get; init; }
    public required double PortH { get; init; }
    public required double SnapLeft { get; init; }
    public required double SnapRight { get; init; }
    public required double SnapTop { get; init; }
    public required double SnapBottom { get; init; }
    public required ScrollRange RangeX { get; init; }
    public required ScrollRange RangeY { get; init; }
    public required SnapAxis X { get; init; }
    public required SnapAxis Y { get; init; }
    public required bool Pair { get; init; }

    public bool HasAnySnap => X.Strictness != SnapStrictness.None || Y.Strictness != SnapStrictness.None;

    private sealed class SnapOption
    {
        public required double Offset { get; init; }
        public required SnapCandidate Candidate { get; init; }
    }

    internal SnapResolution Resolve(
        bool relative,
        double startX, double startY,
        double rawX, double rawY,
        double destX, double destY,
        SnapTargetKey? preferX, SnapTargetKey? preferY)
    {
        destX = RangeX.Clamp(destX);
        destY = RangeY.Clamp(destY);
        if (Pair)
        {
            return ResolvePair(relative, startX, startY, rawX, rawY, destX, destY, preferX, preferY);
        }

        var dirX = relative ? Direction(rawX - startX) : 0;
        var dirY = relative ? Direction(rawY - startY) : 0;

        var usePreferX = preferX is { } px && HasKey(X, px);
        var usePreferY = preferY is { } py && HasKey(Y, py);
        var trapX = dirX != 0 ? FindAlwaysTrap(X, startX, rawX, dirX) : null;
        var trapY = dirY != 0 ? FindAlwaysTrap(Y, startY, rawY, dirY) : null;

        var optionsX = X.Snaps
            ? BuildOptions(X, horizontal: true, destX, startX, dirX, trapX, usePreferX ? preferX : null)
            : [];
        var optionsY = Y.Snaps
            ? BuildOptions(Y, horizontal: false, destY, startY, dirY, trapY, usePreferY ? preferY : null)
            : [];
        if (X.Snaps && optionsX.Count == 0 && usePreferX)
        {
            optionsX = BuildOptions(X, horizontal: true, destX, startX, dirX, trapX, prefer: null);
        }

        if (Y.Snaps && optionsY.Count == 0 && usePreferY)
        {
            optionsY = BuildOptions(Y, horizontal: false, destY, startY, dirY, trapY, prefer: null);
        }

        if (X.Snaps && optionsX.Count == 0 && dirX != 0 && trapX is null)
        {
            optionsX = BuildOptions(X, horizontal: true, destX, startX, 0, trap: null, prefer: usePreferX ? preferX : null);
        }

        if (Y.Snaps && optionsY.Count == 0 && dirY != 0 && trapY is null)
        {
            optionsY = BuildOptions(Y, horizontal: false, destY, startY, 0, trap: null, prefer: usePreferY ? preferY : null);
        }

        if (optionsX.Count == 0 && optionsY.Count == 0)
        {
            return new SnapResolution(destX, destY, null, null);
        }

        if (optionsY.Count == 0)
        {
            return ResolveSingle(optionsX, horizontal: true, destX, destY);
        }

        if (optionsX.Count == 0)
        {
            return ResolveSingle(optionsY, horizontal: false, destY, destX);
        }

        return ResolvePair(optionsX, optionsY, destX, destY);
    }

    private SnapResolution ResolvePair(
        bool relative,
        double startX, double startY,
        double rawX, double rawY,
        double destX, double destY,
        SnapTargetKey? preferX, SnapTargetKey? preferY)
    {
        if (!X.Snaps || !Y.Snaps)
        {
            return new SnapResolution(destX, destY, null, null);
        }

        var pairs = new List<(SnapCandidate X, SnapCandidate Y)>();
        var preferred = new List<(SnapCandidate X, SnapCandidate Y)>();
        foreach (var x in X.Candidates)
        {
            foreach (var y in Y.Candidates)
            {
                if (x.Order != y.Order || x.Key != y.Key || !IsVisible(x, x.Point, y.Point))
                {
                    continue;
                }

                pairs.Add((x, y));
                if ((preferX is null || x.Key == preferX) && (preferY is null || y.Key == preferY))
                {
                    preferred.Add((x, y));
                }
            }
        }

        var pool = preferred.Count != 0 ? preferred : pairs;
        if (pool.Count == 0)
        {
            return new SnapResolution(destX, destY, null, null);
        }

        var dirX = rawX - startX;
        var dirY = rawY - startY;
        (SnapCandidate X, SnapCandidate Y)? selected = null;
        if (relative && (Math.Abs(dirX) > 1e-9 || Math.Abs(dirY) > 1e-9))
        {
            var bestScore = double.NegativeInfinity;
            foreach (var pair in pool)
            {
                var dx = pair.X.Point - startX;
                var dy = pair.Y.Point - startY;
                var dot = (dx * dirX) + (dy * dirY);
                var lengthSquared = (dx * dx) + (dy * dy);
                if (dot <= 0 || lengthSquared <= 1e-18)
                {
                    continue;
                }

                var score = (dot * dot) / lengthSquared;
                if (score > bestScore + 1e-9
                    || (Math.Abs(score - bestScore) <= 1e-9 && selected is { } current && pair.X.Order < current.X.Order))
                {
                    bestScore = score;
                    selected = pair;
                }
            }
        }

        (SnapCandidate X, SnapCandidate Y) chosen;
        if (selected is { } selectedPair)
        {
            chosen = selectedPair;
        }
        else
        {
            chosen = pool[0];
            var bestDistance = double.PositiveInfinity;
            var bestOrder = int.MaxValue;
            foreach (var pair in pool)
            {
                var dx = pair.X.Point - destX;
                var dy = pair.Y.Point - destY;
                var distance = (dx * dx) + (dy * dy);
                if (distance < bestDistance - 1e-9
                    || (Math.Abs(distance - bestDistance) <= 1e-9 && pair.X.Order < bestOrder))
                {
                    bestDistance = distance;
                    bestOrder = pair.X.Order;
                    chosen = pair;
                }
            }
        }

        return new SnapResolution(chosen.X.Point, chosen.Y.Point, chosen.X.Key, chosen.Y.Key);
    }

    private SnapResolution ResolveSingle(List<SnapOption> options, bool horizontal, double dest, double other)
    {
        var ordered = OrderOptions(options, dest);
        foreach (var option in ordered)
        {
            var (x, y) = horizontal ? (option.Offset, other) : (other, option.Offset);
            if (!IsVisible(option.Candidate, x, y))
            {
                continue;
            }

            return horizontal
                ? new SnapResolution(option.Offset, other, option.Candidate.Key, null)
                : new SnapResolution(other, option.Offset, null, option.Candidate.Key);
        }

        return horizontal
            ? new SnapResolution(dest, other, null, null)
            : new SnapResolution(other, dest, null, null);
    }

    private SnapResolution ResolvePair(List<SnapOption> xOptions, List<SnapOption> yOptions, double destX, double destY)
    {
        var xs = OrderOptions(xOptions, destX);
        var ys = OrderOptions(yOptions, destY);
        SnapOption? bestX = null, bestY = null;
        var bestCost = double.PositiveInfinity;
        var bestPriority = -1;
        var bestOrder = int.MaxValue;
        var bestSum = int.MaxValue;

        foreach (var ox in xs)
        {
            var dx = Math.Abs(ox.Offset - destX);
            if (dx > bestCost + 1e-9)
            {
                break;
            }

            foreach (var oy in ys)
            {
                var cost = dx + Math.Abs(oy.Offset - destY);
                if (cost > bestCost + 1e-9)
                {
                    break;
                }

                var orderMax = Math.Max(ox.Candidate.Order, oy.Candidate.Order);
                var orderSum = ox.Candidate.Order + oy.Candidate.Order;
                var priority = ox.Candidate.Priority + oy.Candidate.Priority;
                if (cost >= bestCost - 1e-9
                    && (priority < bestPriority || (priority == bestPriority
                        && (orderMax > bestOrder || (orderMax == bestOrder && orderSum >= bestSum)))))
                {
                    continue;
                }

                if (!IsVisible(ox.Candidate, ox.Offset, oy.Offset)
                    || !IsVisible(oy.Candidate, ox.Offset, oy.Offset))
                {
                    continue;
                }

                bestX = ox;
                bestY = oy;
                bestCost = cost;
                bestPriority = priority;
                bestOrder = orderMax;
                bestSum = orderSum;
            }
        }

        return bestX is { } x && bestY is { } y
            ? new SnapResolution(x.Offset, y.Offset, x.Candidate.Key, y.Candidate.Key)
            : new SnapResolution(destX, destY, null, null);
    }

    private List<SnapOption> BuildOptions(
        SnapAxis axis, bool horizontal, double dest, double start, int dir, double? trap, SnapTargetKey? prefer)
    {
        var result = new List<SnapOption>();
        if (axis.Strictness != SnapStrictness.Mandatory || axis.Candidates.Count == 0)
        {
            return result;
        }

        if (trap is { } trapped)
        {
            foreach (var candidate in axis.Candidates)
            {
                if (candidate.Always && Math.Abs(candidate.Point - trapped) <= 1e-6)
                {
                    result.Add(new SnapOption { Offset = trapped, Candidate = candidate });
                }
            }

            if (result.Count != 0)
            {
                return result;
            }
        }

        var snapshotSpan = (horizontal ? SnapRight - SnapLeft : SnapBottom - SnapTop);
        foreach (var candidate in axis.Candidates)
        {
            if (prefer is { } key && candidate.Key != key)
            {
                continue;
            }

            if (dir == 0 || Ahead(candidate.Point, start, dir))
            {
                result.Add(new SnapOption { Offset = candidate.Point, Candidate = candidate });
            }

            if (!candidate.Large || candidate.RangeHigh < candidate.RangeLow - 1e-9)
            {
                continue;
            }

            foreach (var (low, high) in ValidLargeIntervals(axis, candidate, snapshotSpan))
            {
                var chosen = Math.Clamp(dest, low, high);
                if (dir != 0 && !Ahead(chosen, start, dir))
                {
                    continue;
                }

                result.Add(new SnapOption { Offset = chosen, Candidate = candidate });
            }
        }

        return result;
    }

    private static List<(double Low, double High)> ValidLargeIntervals(
        SnapAxis axis, SnapCandidate candidate, double snapshotSpan)
    {
        var points = new List<double>();
        foreach (var other in axis.Candidates)
        {
            if (!ReferenceEquals(other, candidate))
            {
                points.Add(other.Point);
            }
        }

        points.Sort();
        var intervals = new List<(double Low, double High)>();
        var start = double.NegativeInfinity;
        foreach (var point in points)
        {
            Add(start, point);
            start = point;
        }

        Add(start, double.PositiveInfinity);
        return intervals;

        void Add(double low, double high)
        {
            if (double.IsFinite(low) && double.IsFinite(high) && high - low <= snapshotSpan + 1e-9)
            {
                return;
            }

            var lo = Math.Max(low, candidate.RangeLow);
            var hi = Math.Min(high, candidate.RangeHigh);
            if (lo <= hi + 1e-9)
            {
                intervals.Add((lo, Math.Max(lo, hi)));
            }
        }
    }

    private static double? FindAlwaysTrap(SnapAxis axis, double start, double rawEnd, int dir)
    {
        double? best = null;
        foreach (var candidate in axis.Candidates)
        {
            if (!candidate.Always)
            {
                continue;
            }

            var point = candidate.Point;
            var between = dir > 0
                ? point > start + 1e-9 && point <= rawEnd + 1e-9
                : point < start - 1e-9 && point >= rawEnd - 1e-9;
            if (!between)
            {
                continue;
            }

            if (best is null || Math.Abs(point - start) < Math.Abs(best.Value - start))
            {
                best = point;
            }
        }

        return best;
    }

    private static List<SnapOption> OrderOptions(List<SnapOption> options, double dest)
    {
        options.Sort((a, b) =>
        {
            var distance = Math.Abs(a.Offset - dest).CompareTo(Math.Abs(b.Offset - dest));
            if (distance != 0)
            {
                return distance;
            }
            var priority = b.Candidate.Priority.CompareTo(a.Candidate.Priority);
            return priority != 0 ? priority : a.Candidate.Order.CompareTo(b.Candidate.Order);
        });
        return options;
    }

    private static bool Ahead(double point, double start, int dir)
        => dir > 0 ? point > start + 1e-9 : point < start - 1e-9;

    private static int Direction(double delta)
        => delta > 1e-9 ? 1 : delta < -1e-9 ? -1 : 0;

    private static bool HasKey(SnapAxis axis, SnapTargetKey key)
    {
        foreach (var candidate in axis.Candidates)
        {
            if (candidate.Key == key)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsVisible(SnapCandidate candidate, double x, double y)
    {
        var left = candidate.Area.X - x;
        var top = candidate.Area.Y - y;
        return Visible1D(left, left + candidate.Area.Width, SnapLeft, SnapRight)
            && Visible1D(top, top + candidate.Area.Height, SnapTop, SnapBottom);
    }

    private static bool Visible1D(double low, double high, double snapLow, double snapHigh)
    {
        if (high > low)
        {
            return high > snapLow && low < snapHigh;
        }

        return low >= snapLow && low <= snapHigh;
    }
}

internal static class ScrollSnap
{
    private readonly record struct SnapTypeSpec(bool Any, bool X, bool Y, SnapStrictness Strictness, bool Pair);

    private readonly record struct AlignSpec(bool Any, SnapAlign Block, SnapAlign Inline, bool Always)
    {
        public static AlignSpec None => new(false, SnapAlign.None, SnapAlign.None, false);
    }

    internal static void MeasureFor(
        Box.Box container, bool isRoot, ScrollStateStore store, TransformInputs transforms)
    {
        var root = store.Root;
        var viewport = new Size(root.ScrollportWidth, root.ScrollportHeight);
        var snap = MeasureContainer(container, isRoot, viewport, store, transforms);
        if (isRoot)
        {
            store.RecordRootSnap(snap);
        }
        else if (container.Element is { } element)
        {
            store.RecordSnap(element, snap);
        }
    }

    private static ScrollSnapContainer? MeasureContainer(
        Box.Box container, bool isRoot, Size viewport, ScrollStateStore store, TransformInputs transforms)
    {
        var style = StyleOf(container, transforms);
        if (style is null)
        {
            return null;
        }

        var type = ParseType(style);
        if (!type.Any)
        {
            return null;
        }

        double portW, portH;
        ScrollRange rangeX, rangeY;
        if (isRoot)
        {
            portW = viewport.Width;
            portH = viewport.Height;
            rangeX = store.Root.RangeX;
            rangeY = store.Root.RangeY;
        }
        else
        {
            if (container.Element is not { } element || !store.TryGet(element, out var state))
            {
                return null;
            }

            portW = state.ScrollportWidth;
            portH = state.ScrollportHeight;
            rangeX = state.RangeX;
            rangeY = state.RangeY;
        }

        var (scrollX, scrollY) = isRoot ? (true, true) : ScrollableAxes(style);
        var activeX = type.X && scrollX;
        var activeY = type.Y && scrollY;
        if (!activeX && !activeY)
        {
            return null;
        }

        var pair = type.Pair && activeX && activeY;

        var left = ResolveInset(style, PropertyId.ScrollPaddingLeft, portW, viewport);
        var right = ResolveInset(style, PropertyId.ScrollPaddingRight, portW, viewport);
        var top = ResolveInset(style, PropertyId.ScrollPaddingTop, portH, viewport);
        var bottom = ResolveInset(style, PropertyId.ScrollPaddingBottom, portH, viewport);
        var snapLeft = left;
        var snapRight = Math.Max(snapLeft, portW - right);
        var snapTop = top;
        var snapBottom = Math.Max(snapTop, portH - bottom);

        var mode = WritingMode(style);
        var direction = Direction(style);
        var vertical = IsVertical(mode);
        var xCandidates = new List<SnapCandidate>();
        var yCandidates = new List<SnapCandidate>();
        var order = 0;

        foreach (var child in container.Children)
        {
            Walk(child, blockedX: false, blockedY: false);
        }

        return new ScrollSnapContainer
        {
            PortW = portW,
            PortH = portH,
            SnapLeft = snapLeft,
            SnapRight = snapRight,
            SnapTop = snapTop,
            SnapBottom = snapBottom,
            RangeX = rangeX,
            RangeY = rangeY,
            X = new SnapAxis { Strictness = activeX ? type.Strictness : SnapStrictness.None, Candidates = xCandidates },
            Y = new SnapAxis { Strictness = activeY ? type.Strictness : SnapStrictness.None, Candidates = yCandidates },
            Pair = pair,
        };

        void Walk(Box.Box box, bool blockedX, bool blockedY)
        {
            var boxStyle = StyleOf(box, transforms);
            if (boxStyle is null || box.VisuallySuppressed)
            {
                return;
            }

            var align = ParseAlign(boxStyle);
            if (align.Any && (box.Element is not null || box.Generated is not null)
                && ((!blockedX && activeX && AxisAlign(align, vertical, axisX: true) != SnapAlign.None)
                    || (!blockedY && activeY && AxisAlign(align, vertical, axisX: false) != SnapAlign.None)))
            {
                var rect = AreaRect(box, boxStyle, container, isRoot, transforms, viewport);
                var key = KeyOf(box);
                if (key is { } targetKey)
                {
                    var boxOrder = order++;
                    if (!blockedX && activeX)
                    {
                        AddCandidate(xCandidates, rect, align, vertical, axisX: true, startHigh: StartIsHigh(axisX: true, mode, direction),
                            rangeX, snapLeft, snapRight, align.Always, boxOrder, targetKey);
                    }

                    if (!blockedY && activeY)
                    {
                        AddCandidate(yCandidates, rect, align, vertical, axisX: false, startHigh: StartIsHigh(axisX: false, mode, direction),
                            rangeY, snapTop, snapBottom, align.Always, boxOrder, targetKey);
                    }
                }
            }

            var boxType = ParseType(boxStyle);
            var (boxScrollX, boxScrollY) = ScrollableAxes(boxStyle);
            var childBlockedX = blockedX || boxScrollX || (boxType.Any && boxType.X);
            var childBlockedY = blockedY || boxScrollY || (boxType.Any && boxType.Y);
            foreach (var child in box.Children)
            {
                Walk(child, childBlockedX, childBlockedY);
            }
        }
    }

    private static void AddCandidate(
        List<SnapCandidate> candidates, Rect area, AlignSpec align, bool vertical, bool axisX, bool startHigh,
        ScrollRange range, double snapLow, double snapHigh, bool always, int order, SnapTargetKey key)
    {
        var alignment = AxisAlign(align, vertical, axisX);
        if (alignment == SnapAlign.None)
        {
            return;
        }

        var low = axisX ? area.X : area.Y;
        var high = low + (axisX ? area.Width : area.Height);
        var raw = alignment switch
        {
            SnapAlign.Start => startHigh ? high - snapHigh : low - snapLow,
            SnapAlign.End => startHigh ? low - snapLow : high - snapHigh,
            SnapAlign.Center => ((low + high) / 2) - ((snapLow + snapHigh) / 2),
            _ => double.NaN,
        };
        if (double.IsNaN(raw))
        {
            return;
        }

        var point = range.Clamp(raw);
        var span = high - low;
        var snapSpan = snapHigh - snapLow;
        var large = span > snapSpan + 1e-9;
        var rangeLow = point;
        var rangeHigh = point;
        if (large)
        {
            var a = range.Clamp(high - snapHigh);
            var b = range.Clamp(low - snapLow);
            rangeLow = Math.Min(a, b);
            rangeHigh = Math.Max(a, b);
        }

        candidates.Add(new SnapCandidate
        {
            Area = area,
            Point = point,
            Large = large,
            RangeLow = rangeLow,
            RangeHigh = rangeHigh,
            Always = always,
            Order = order,
            Key = key,
        });
    }

    private static Rect AreaRect(
        Box.Box box, ComputedStyle style, Box.Box container, bool isRoot, TransformInputs transforms, Size viewport)
    {
        var local = LocalBorderRect(box);
        var map = BoxCoordinates.Map(box, isRoot ? null : container, transforms, scroll: null);
        var rect = map.MapBounds(local);
        if (!isRoot)
        {
            rect = new Rect(rect.X - container.Border.Left, rect.Y - container.Border.Top, rect.Width, rect.Height);
        }

        var marginTop = ResolveMargin(style, PropertyId.ScrollMarginTop, viewport);
        var marginRight = ResolveMargin(style, PropertyId.ScrollMarginRight, viewport);
        var marginBottom = ResolveMargin(style, PropertyId.ScrollMarginBottom, viewport);
        var marginLeft = ResolveMargin(style, PropertyId.ScrollMarginLeft, viewport);
        return new Rect(
            rect.X - marginLeft,
            rect.Y - marginTop,
            rect.Width + marginLeft + marginRight,
            rect.Height + marginTop + marginBottom);
    }

    private static Rect LocalBorderRect(Box.Box box)
    {
        if (box.BlockFragments is { Count: > 0 } fragments)
        {
            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (var fragment in fragments)
            {
                var r = fragment.BorderBox;
                left = Math.Min(left, r.X);
                top = Math.Min(top, r.Y);
                right = Math.Max(right, r.Right);
                bottom = Math.Max(bottom, r.Bottom);
            }

            return new Rect(left, top, right - left, bottom - top);
        }

        return new Rect(0, 0, box.Frame.Width, box.Frame.Height);
    }

    private static SnapTargetKey? KeyOf(Box.Box box)
    {
        if (box.Generated is { } generated)
        {
            return new SnapTargetKey(generated.Origin, generated.Kind);
        }

        return box.Element is { } element ? new SnapTargetKey(element, null) : null;
    }

    private static ComputedStyle? StyleOf(Box.Box box, TransformInputs transforms)
        => transforms.StyleOf(box) ?? box.Style;

    private static SnapTypeSpec ParseType(ComputedStyle style)
    {
        var value = style.Get(PropertyId.ScrollSnapType);
        if (value is CssKeyword { Name: "none" })
        {
            return default;
        }

        if (value is CssKeyword single)
        {
            return TypeSpec(single.Name, mandatory: false, style);
        }

        if (value is not CssValueList list)
        {
            return default;
        }

        var axis = string.Empty;
        var mandatory = false;
        foreach (var item in list.Values)
        {
            if (item is not CssKeyword keyword)
            {
                continue;
            }

            switch (keyword.Name)
            {
                case "none":
                    return default;
                case "mandatory":
                    mandatory = true;
                    break;
                case "x":
                case "y":
                case "block":
                case "inline":
                case "both":
                case "pair":
                    axis = keyword.Name;
                    break;
            }
        }

        return axis.Length == 0 ? default : TypeSpec(axis, mandatory, style);
    }

    private static SnapTypeSpec TypeSpec(string axis, bool mandatory, ComputedStyle style)
    {
        if (axis == "pair")
        {
            return new SnapTypeSpec(true, true, true,
                mandatory ? SnapStrictness.Mandatory : SnapStrictness.Proximity, Pair: true);
        }

        var vertical = IsVertical(WritingMode(style));
        var x = axis is "x" or "both" || (axis == "inline" && !vertical) || (axis == "block" && vertical);
        var y = axis is "y" or "both" || (axis == "inline" && vertical) || (axis == "block" && !vertical);
        if (!x && !y)
        {
            return default;
        }

        return new SnapTypeSpec(true, x, y, mandatory ? SnapStrictness.Mandatory : SnapStrictness.Proximity, Pair: false);
    }

    private static AlignSpec ParseAlign(ComputedStyle style)
    {
        var value = style.Get(PropertyId.ScrollSnapAlign);
        if (value is CssKeyword { Name: "none" })
        {
            return AlignSpec.None;
        }

        SnapAlign block;
        SnapAlign inline;
        if (value is CssKeyword single)
        {
            block = inline = ParseAlignKeyword(single.Name);
        }
        else if (value is CssValueList list)
        {
            block = SnapAlign.None;
            inline = SnapAlign.None;
            var first = true;
            foreach (var item in list.Values)
            {
                if (item is not CssKeyword keyword)
                {
                    continue;
                }

                if (first)
                {
                    block = ParseAlignKeyword(keyword.Name);
                    inline = block;
                    first = false;
                }
                else
                {
                    inline = ParseAlignKeyword(keyword.Name);
                }
            }
        }
        else
        {
            return AlignSpec.None;
        }

        if (block == SnapAlign.None && inline == SnapAlign.None)
        {
            return AlignSpec.None;
        }

        var stop = style.Get(PropertyId.ScrollSnapStop) is CssKeyword { Name: "always" };
        return new AlignSpec(true, block, inline, stop);
    }

    private static SnapAlign ParseAlignKeyword(string name) => name switch
    {
        "start" => SnapAlign.Start,
        "end" => SnapAlign.End,
        "center" => SnapAlign.Center,
        _ => SnapAlign.None,
    };

    private static SnapAlign AxisAlign(AlignSpec align, bool vertical, bool axisX)
    {
        if (vertical)
        {
            return axisX ? align.Block : align.Inline;
        }

        return axisX ? align.Inline : align.Block;
    }

    private static bool StartIsHigh(bool axisX, string mode, string direction)
    {
        var vertical = IsVertical(mode);
        var rtl = direction.Equals("rtl", StringComparison.OrdinalIgnoreCase);
        if (axisX)
        {
            if (!vertical)
            {
                return rtl;
            }

            return mode.Equals("vertical-rl", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("sideways-rl", StringComparison.OrdinalIgnoreCase);
        }

        if (!vertical)
        {
            return false;
        }

        var sidewaysLr = mode.Equals("sideways-lr", StringComparison.OrdinalIgnoreCase);
        return rtl ^ sidewaysLr;
    }

    private static bool IsVertical(string mode)
        => mode.StartsWith("vertical", StringComparison.OrdinalIgnoreCase)
            || mode.StartsWith("sideways", StringComparison.OrdinalIgnoreCase);

    private static string WritingMode(ComputedStyle style)
        => style.Get(PropertyId.WritingMode) is CssKeyword { Name: var name } ? name : "horizontal-tb";

    private static string Direction(ComputedStyle style)
        => style.Get(PropertyId.Direction) is CssKeyword { Name: var name } ? name : "ltr";

    private static (bool X, bool Y) ScrollableAxes(ComputedStyle style)
        => (IsScrollable(style.Get(PropertyId.OverflowX)), IsScrollable(style.Get(PropertyId.OverflowY)));

    private static bool IsScrollable(CssValue value)
        => value is CssKeyword { Name: var name }
            && (name.Equals("auto", StringComparison.OrdinalIgnoreCase)
                || name.Equals("scroll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("hidden", StringComparison.OrdinalIgnoreCase));

    private static double ResolveInset(ComputedStyle style, PropertyId property, double basis, Size viewport)
    {
        var value = BlockLayout.ResolveLength(style, property, basis, viewport, allowAuto: true);
        return value is { } px && double.IsFinite(px) ? Math.Max(0, px) : 0;
    }

    private static double ResolveMargin(ComputedStyle style, PropertyId property, Size viewport)
    {
        var value = BlockLayout.ResolveLength(style, property, percentageBasis: null, viewport, allowAuto: false);
        return value is { } px && double.IsFinite(px) ? px : 0;
    }
}
