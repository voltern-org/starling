using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Layout.Verification;

namespace Starling.Layout;

/// <summary>
/// Top-level layout façade. Consumes a parsed <see cref="Document"/>, runs the
/// style engine, builds a box tree, then performs layout.
/// </summary>
/// <remarks>
/// Current scope covers block and inline layout, floats, positioning, flexbox,
/// grid, word wrap, and simple adjacent-sibling margin collapse. Table
/// formatting is still approximated through the user-agent stylesheet. The box
/// tree's <c>Frame</c> values are CSS px in the document's coordinate space.
/// </remarks>
public sealed class LayoutEngine
{
    private readonly StyleEngine _style;
    private readonly ITextMeasurer _measurer;
    private readonly IImageResolver _images;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly CancellationToken _abort;

    public LayoutEngine(
        StyleEngine style,
        ITextMeasurer? measurer = null,
        IImageResolver? images = null,
        ILoggerFactory? loggerFactory = null,
        CancellationToken abort = default)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        _measurer = measurer ?? DefaultTextMeasurer.Instance;
        _images = images ?? NullImageResolver.Instance;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<LayoutEngine>();
        _abort = abort;
    }

    /// <summary>
    /// Dual-run layout verification. When set, every <c>LayoutDocument</c>
    /// call lays the document out a second time and checks that the two outputs are
    /// geometrically identical, logging the first divergence. Defaults to the
    /// <see cref="LayoutVerifier.EnvVar"/> env switch; tests set it directly.
    /// Doubles layout cost, so it is a debug/CI tool only.
    /// </summary>
    public bool VerifyLayout { get; init; } = LayoutVerifier.Enabled;

    /// <summary>
    /// Optional per-document scroll store.
    /// When set, every <c>LayoutDocument</c> call runs under the store's
    /// layout gate (offset writes mid-pass throw in DEBUG), measures each
    /// scroll container's scrollport + scrollable overflow after the position
    /// pass, and re-clamps every stored offset against the fresh geometry.
    /// Null (the default) leaves layout byte-for-byte unchanged.
    /// </summary>
    public Scroll.ScrollStateStore? ScrollState { get; init; }

    public BlockBox LayoutDocument(Document document, Size viewport)
        => LayoutDocument(document, viewport, nowMs: null);

    /// <summary>
    /// Layout overload that threads a monotonic frame clock into the cascade.
    /// When <paramref name="nowMs"/> is non-null, each element is computed
    /// via <see cref="StyleEngine.ComputeWithAnimations"/> so the box tree
    /// reflects any in-flight CSS animations + transitions at that instant.
    /// </summary>
    public BlockBox LayoutDocument(Document document, Size viewport, double? nowMs)
    {
        ArgumentNullException.ThrowIfNull(document);

        var scroll = ScrollState;
        scroll?.BeginLayoutPass();
        try
        {
            var root = LayoutOnce(document, viewport, nowMs);

            if (VerifyLayout)
            {
                Verify(root, document, viewport, nowMs);
            }

            if (scroll is not null)
            {
                // Measure after the position pass (LayoutOnce ran it): the
                // overflow union includes positioned descendants, whose
                // frames only exist now. Then re-clamp every stored offset
                // against the fresh geometry.
                Scroll.ScrollOverflowMeasurer.Measure(root, viewport, scroll);
                scroll.ReconcileAfterLayout();
            }

            return root;
        }
        finally
        {
            scroll?.EndLayoutPass();
        }
    }

    /// <summary>
    /// Lays out the current value of text control box <paramref name="control"/> in place, in a laid-out
    /// tree that is current except for the control's value. The control's
    /// size does not depend on its value, so only its run's fragments, its
    /// <see cref="Box.Box.TextControl"/> lines and, for a scroll container, its scroll range change; every
    /// box keeps its frame. A swap between the value and the placeholder replaces the control's run.
    /// Returns false when the page needs a full layout instead: <paramref name="control"/> is not a
    /// laid-out text control, or it sizes to its text and that size changed. The control's text may
    /// then be partly laid out.
    /// </summary>
    public bool TryRelayoutTextControlValue(Box.Box control)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (control.Element is not { } element || !HtmlFormControls.IsTextControl(element)
            || control.TextControl?.Text is not { Parent: { } holder } run || control.Style is not { } style)
        {
            return false;
        }

        var shown = BoxTreeBuilder.ShownControlValue(element);
        if (shown is not null && !run.IsPlaceholder)
        {
            run.Text = shown;
        }
        else if (shown is not null || !run.IsPlaceholder)
        {
            var next = BoxTreeBuilder.ControlRun(_style, element, style);
            next.Parent = holder;
            holder.Children[holder.Children.IndexOf(run)] = next;
        }

        var inline = new Inline.InlineLayout(_measurer, hasFirstLetterRules: false);
        var textarea = Inline.InlineLayout.IsTextarea(element);
        var sizesToContent = Inline.InlineLayout.SizesToContent(control);
        var height = control.TextControlHeight;
        if (textarea)
        {
            inline.RelayoutTextareaText(control);
        }
        else
        {
            inline.RelayoutInputText(control);
        }

        // A control sized to its text changes size only when its text's width or line count does, and
        // only on an axis whose used size follows the text.
        var verticalInput = !textarea && control.VerticalInput;
        var inlineAxis = verticalInput ? Css.Properties.PropertyId.Height : Css.Properties.PropertyId.Width;
        if (sizesToContent
            && ((textarea && FollowsContent(control, Css.Properties.PropertyId.Height) && control.TextControlHeight != height)
                || (FollowsContent(control, inlineAxis)
                    && (textarea ? inline.TextareaContentWidth(control) : inline.ContentSizedInputWidth(control))
                        != (verticalInput ? height : control.TextControlWidth))))
        {
            return false;
        }

        // A scroll container's content adds nothing to its ancestors' extents, and a value outside one
        // adds nothing either, so only the boxes inside the control hold stale extents.
        for (var box = control.TextControl?.Text.Parent; box is not null && !ReferenceEquals(box, control); box = box.Parent)
        {
            box.ScrollExtentValid = false;
        }

        if (ScrollState is { } scroll && (Scroll.ScrollOverflowMeasurer.Classify(control) & Scroll.ScrollBoxFlags.ScrollContainer) != 0)
        {
            Scroll.ScrollOverflowMeasurer.MeasureContainerUncached(control, scroll);
            scroll.ClampEntry(element);
        }

        return true;
    }

    // A length or percentage sets the size whatever the content, except for a flex or grid item, whose
    // automatic minimum size reads the content.
    private static bool FollowsContent(Box.Box control, Css.Properties.PropertyId axis)
        => control.Style?.Get(axis) is not (Css.Values.CssLength or Css.Values.CssPercentage)
            || Block.BlockLayout.IsFlexContainer(control.Parent?.Style) || Block.BlockLayout.IsGridContainer(control.Parent?.Style);

    /// <summary>
    /// Whether <paramref name="root"/> is still the tree
    /// <see cref="LayoutDocument(Document, Size, double?)"/> would build at
    /// <paramref name="nowMs"/>. <paramref name="root"/> must come from a layout
    /// of <paramref name="document"/> without a timestamp, and the document,
    /// viewport and resources must not have changed since. Advances
    /// <paramref name="style"/>'s animation and transition bookkeeping the way
    /// a layout at <paramref name="nowMs"/> does. False when an animation or
    /// transition changes any element's style at <paramref name="nowMs"/>.
    /// </summary>
    public static bool StaticTreeHoldsAt(StyleEngine style, Document document, BlockBox root, double nowMs)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);

        using var _ = StarlingTelemetry.Span("layout", "static_tree_check");
        return new BoxTreeBuilder(style, images: null, nowMs).StylesMatchStaticTree(document, root);
    }

    /// <summary>
    /// Re-lays the document out a second time (full rebuild) and compares it to
    /// <paramref name="produced"/>. Today both sides are a full rebuild, so this
    /// is an identity check that proves the harness itself; once the incremental
    /// path lands, <paramref name="produced"/> becomes the incremental output and
    /// this stays the always-correct reference it is checked against.
    /// </summary>
    private void Verify(BlockBox produced, Document document, Size viewport, double? nowMs)
    {
        using var _ = StarlingTelemetry.Span("layout", "verify");
        var reference = LayoutOnce(document, viewport, nowMs);
        var divergence = LayoutVerifier.FindFirstDivergence(produced, reference);
        if (divergence is { } d)
        {
            StarlingTelemetry.Counter("layout.verify.divergent", 1);
            LayoutEngineLog.LayoutDivergence(_log, d.ToString());
        }
        else
        {
            StarlingTelemetry.Counter("layout.verify.ok", 1);
        }
    }

    private BlockBox LayoutOnce(Document document, Size viewport, double? nowMs)
    {
        StarlingTelemetry.Counter("layout.runs", 1);
        using var span = StarlingTelemetry.Span("layout", "run");
        Activity.Current?.SetTag("layout.viewport_width", viewport.Width);
        Activity.Current?.SetTag("layout.viewport_height", viewport.Height);

        return QueryContainers.Layout(document, _style, retainStyles: true, pass => new QueryContainers.PassLayout(LayoutPass(document, viewport, nowMs, pass.Cache), GeometryKept: false));
    }

    private BlockBox LayoutPass(Document document, Size viewport, double? nowMs, CascadeCache cache)
    {
        BlockBox root;
        using (StarlingTelemetry.Span("layout", "box_tree_build"))
        {
            var builder = new BoxTreeBuilder(_style, _images, nowMs);
            root = builder.Build(document, cache);
        }

        BlockLayout block;
        using (StarlingTelemetry.Span("layout", "block"))
        {
            block = new BlockLayout(_measurer, viewport, _style.HasFirstLetterRules || _style.HasFirstLineRules, _abort);
            block.Layout(root);
        }

        // Second pass: place position:absolute / fixed descendants and apply
        // position:relative offsets. The viewport rect doubles as the
        // initial containing block and as the fixed-positioning anchor.
        using (StarlingTelemetry.Span("layout", "position"))
        {
            var positioning = new Starling.Layout.Position.PositionLayout(block, viewport, ScrollState, _style);
            positioning.LayoutPositioned(root);
        }

        return root;
    }
}

internal static partial class LayoutEngineLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "layout divergence: {Divergence}")]
    public static partial void LayoutDivergence(ILogger logger, string divergence);
}
