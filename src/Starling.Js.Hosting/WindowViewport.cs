// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom.Events;

namespace Starling.Js.Hosting;

/// <summary>The layout viewport of one Window in CSS pixels. An embedded engine has no
/// physical screen or window frame, so the viewport is also the Web-exposed screen area
/// and the client window (CSSOM View).</summary>
public sealed class WindowViewport
{
    private readonly Func<ILayoutHost?> _layoutHost;

    // CSSOM View: the document's MediaQueryList objects, in creation order. A list only
    // needs to outlive script's references while it has a change listener, which
    // _listened holds; the rest are weak so per-frame matchMedia(q).matches calls
    // do not accumulate.
    private readonly List<WeakReference<MediaQueryList>> _queries = [];
    private readonly HashSet<MediaQueryList> _listened = new(ReferenceEqualityComparer.Instance);
    private int _pruneAt = MinPruneAt;

    private const int MinPruneAt = 64;

    public WindowViewport(double width, double height, Func<ILayoutHost?> layoutHost)
    {
        Width = width;
        Height = height;
        _layoutHost = layoutHost;
        Screen = new Screen(this);
        VisualViewport = new VisualViewport(this);
    }

    public double Width { get; private set; }
    public double Height { get; private set; }
    public string Orientation => Width >= Height ? "landscape-primary" : "portrait-primary";
    public double ScrollX => _layoutHost()?.GetRootScrollMetrics().ScrollLeft ?? 0;
    public double ScrollY => _layoutHost()?.GetRootScrollMetrics().ScrollTop ?? 0;

    public Screen Screen { get; }
    public VisualViewport VisualViewport { get; }

    /// <summary>The client window's position on the screen area, which it fills.</summary>
    public int ScreenX => 0;
    public int ScreenY => 0;
    public int OuterWidth => (int)Width;
    public int OuterHeight => (int)Height;

    // CSSOM View moveTo() step 3, and the same step of moveBy(), resizeTo() and resizeBy():
    // return unless the target is an auxiliary browsing context created by script. Starling
    // creates no auxiliary browsing contexts.
    public void MoveTo(int x, int y)
    {
    }

    public void MoveBy(int x, int y)
    {
    }

    public void ResizeTo(int width, int height)
    {
    }

    public void ResizeBy(int x, int y)
    {
    }

    internal ILayoutHost? LayoutHost => _layoutHost();

    /// <summary>True when the window has media queries to reevaluate.</summary>
    public bool HasMediaQueries => _queries.Count != 0;

    public MediaQueryList MatchMedia(string query)
    {
        var list = new MediaQueryList(query, () => _layoutHost()?.MatchMedia(query) ?? false, UpdateRetention);
        if (_queries.Count >= _pruneAt)
        {
            _queries.RemoveAll(r => !r.TryGetTarget(out _));
            _pruneAt = Math.Max(MinPruneAt, _queries.Count * 2);
        }

        _queries.Add(new WeakReference<MediaQueryList>(list));
        return list;
    }

    /// <summary>CSSOM View "evaluate media queries and report changes": each list whose
    /// result changed since the last report, in creation order, with its change event.</summary>
    public IReadOnlyList<(MediaQueryList Target, MediaQueryListEvent Change)> ReportMediaQueryChanges()
    {
        List<(MediaQueryList, MediaQueryListEvent)>? changes = null;
        _queries.RemoveAll(r => !r.TryGetTarget(out _));
        _pruneAt = Math.Max(MinPruneAt, _queries.Count * 2);
        foreach (var reference in _queries)
        {
            if (!reference.TryGetTarget(out var list))
            {
                continue;
            }

            // A once listener removed by an earlier dispatch does not report its removal.
            UpdateRetention(list);
            if (list.Reevaluate() is { } change)
            {
                (changes ??= []).Add((list, change));
            }
        }

        return changes is null ? Array.Empty<(MediaQueryList, MediaQueryListEvent)>() : changes;
    }

    private void UpdateRetention(MediaQueryList list)
    {
        if (list.HasEventListener("change"))
        {
            _listened.Add(list);
        }
        else
        {
            _listened.Remove(list);
        }
    }

    /// <summary>Records a new viewport size. Returns true when the size changed, which
    /// also changes the visual viewport's size.</summary>
    public bool Resize(double width, double height)
    {
        if (width == Width && height == Height)
        {
            return false;
        }

        Width = width;
        Height = height;
        return true;
    }
}

/// <summary>CSSOM View Screen. The Web-exposed screen area is the viewport, and
/// colors are 24 bits deep.</summary>
public sealed class Screen(WindowViewport viewport)
{
    public int Width => (int)viewport.Width;
    public int Height => (int)viewport.Height;
    public int AvailWidth => Width;
    public int AvailHeight => Height;
    public int ColorDepth => 24;
    public int PixelDepth => 24;
}

/// <summary>CSSOM View VisualViewport. Starling does not pinch-zoom, so the visual
/// viewport is the layout viewport at scale 1, less any classic scrollbars.</summary>
public sealed class VisualViewport(WindowViewport viewport) : EventTarget
{
    public double OffsetLeft => 0;
    public double OffsetTop => 0;
    public double PageLeft => viewport.ScrollX;
    public double PageTop => viewport.ScrollY;
    public double Width => viewport.LayoutHost?.GetRootScrollMetrics() is { ClientWidth: > 0 } metrics ? metrics.ClientWidth : viewport.Width;
    public double Height => viewport.LayoutHost?.GetRootScrollMetrics() is { ClientHeight: > 0 } metrics ? metrics.ClientHeight : viewport.Height;
    public double Scale => 1;
}
