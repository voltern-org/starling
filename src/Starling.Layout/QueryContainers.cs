// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout;

/// <summary>
/// Feeds laid-out query-container sizes back into the cascade for <c>cq*</c>
/// units and <c>@container</c> size queries (CSS Containment 3 §5, CSS Values 4
/// §6.1.3). A container's size is known only after layout, so a document with
/// size containers is styled and laid out again with the measured sizes.
/// </summary>
internal static class QueryContainers
{
    // Each pass can settle one more level of containers whose own size depends
    // on an outer container's units. Deeper chains keep the last measured sizes.
    private const int MaxPasses = 4;

    // What the last layout of each document converged on. Script-forced
    // layouts rebuild the document many times with the same container sizes,
    // and most of its styles unchanged.
    private static readonly ConditionalWeakTable<Document, Converged> s_converged = new();

    /// <summary>The container sizes a layout converged on and, when it may be
    /// reused, the styles it computed under them with the rule inputs it had.</summary>
    private sealed record Converged(Dictionary<Element, QueryContainer> Sizes)
    {
        public RetainedStyles? Styles { get; init; }
    }

    private sealed record RetainedStyles(
        StyleEngine.RuleInputs Inputs,
        CascadeCache Cache,
        ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)> Reads);

    /// <summary>Run <paramref name="layoutPass"/> (style, box tree, layout) until the
    /// measured container sizes match the sizes it was styled with. The first pass
    /// uses the sizes the last layout of <paramref name="document"/> converged on;
    /// it ends the loop only if layout measures those sizes again. Each later pass
    /// gets the previous pass's styles, minus those that read a container size the
    /// new measurements change and their descendants. A pass in which no style
    /// would change is skipped. Leaves <see cref="StyleEngine.ContainerSizeLookup"/>
    /// set to the final sizes.</summary>
    /// <remarks>
    /// <para>Size containment keeps a container's size independent of its
    /// content, so the sizes form layers that settle in one order and a verified
    /// start returns the sizes a layout without one converges on.</para>
    /// <para>With <paramref name="retainStyles"/>, the first pass also starts from
    /// the styles the last such layout computed. The document's style change
    /// log, the sheets that changed and the interaction state then decide which
    /// elements restyle; the selectors confine most changes to a few elements.
    /// When the log is incomplete, or the media, fonts or property registrations
    /// changed, every element matches again, and a style that comes out equal
    /// keeps its object.</para>
    /// </remarks>
    public static BlockBox Layout(
        Document document, StyleEngine style, bool retainStyles, Func<StylePass, PassLayout> layoutPass)
    {
        s_converged.TryGetValue(document, out var previous);
        var used = previous?.Sizes;
        var cache = new CascadeCache();
        var reads = NewReads();
        IReadOnlyList<StyleChange>? retainedChanges = null;
        // The passes below change the kept cache in place, so the stored styles
        // stay valid only if this layout converges and stores them again.
        if (retainStyles && previous?.Styles is { } kept)
        {
            var complete = DrainStyleChanges(document, out var changes);
            cache = kept.Cache;
            reads = kept.Reads;
            style.InvalidateSince(cache, document, kept.Inputs, complete, changes);
            retainedChanges = complete ? changes : null;
        }
        else if (retainStyles)
        {
            // The log records from its first drain on.
            DrainStyleChanges(document, out _);
        }

        style.ContainerSizeReads = reads;
        style.ContainerSizeLookup = used is null ? null : Lookup(used);
        var converged = false;
        try
        {
            var (root, geometryKept) = layoutPass(new StylePass(cache, retainedChanges));
            for (var pass = 1; pass < MaxPasses; pass++)
            {
                // Sizes measured from the same geometry are the sizes used.
                if (geometryKept && used is not null)
                {
                    converged = true;
                    break;
                }

                var measured = Measure(root);
                if (measured.Count == 0 && used is null)
                {
                    converged = true;
                    break;
                }

                if (used is not null && SameSizes(used, measured))
                {
                    converged = true;
                    break;
                }

                used = measured;
                style.ContainerSizeLookup = Lookup(measured);
                if (Invalidate(style, cache, ref reads) is not { } requeried)
                {
                    converged = true;
                    break;
                }

                style.ContainerSizeReads = reads;
                (root, geometryKept) = layoutPass(new StylePass(cache, RetainedChanges: null, requeried));
            }

            if (converged)
            {
                s_converged.AddOrUpdate(document, new Converged(used ?? [])
                {
                    Styles = retainStyles
                        ? new RetainedStyles(style.CaptureRuleInputs(), cache, KeptReads(cache, reads))
                        : null,
                });
            }
            else
            {
                s_converged.Remove(document);
            }

            return root;
        }
        finally
        {
            style.ContainerSizeReads = null;
        }
    }

    /// <summary>The styles one pass of <see cref="Layout"/> builds boxes
    /// from. <paramref name="RetainedChanges"/> lists the document changes
    /// since the layout that last kept <paramref name="Cache"/>, which marks
    /// only what they reach; it is null when the pass restyles more, such as
    /// the first pass of a document, a pass after the change log restarted,
    /// or a later pass for new container sizes. <paramref name="Requeried"/>, on a later pass, lists the elements
    /// whose styles read a container size that changed; the cache dropped their styles and their descendants'.</summary>
    public sealed record StylePass(CascadeCache Cache, IReadOnlyList<StyleChange>? RetainedChanges, IReadOnlyList<Element>? Requeried = null);

    /// <summary>The root one pass of <see cref="Layout"/> laid out. <paramref name="GeometryKept"/>
    /// is true when no box moved or resized since the document's last converged
    /// layout, so the query container sizes that layout measured still hold.</summary>
    public readonly record struct PassLayout(BlockBox Root, bool GeometryKept);

    /// <summary>Drains <paramref name="document"/>'s style change log, as
    /// <see cref="Document.TryDrainStyleChanges"/> does. The log restarts,
    /// so the styles retained for the document no longer know every write
    /// since they were computed and are dropped.</summary>
    internal static bool DrainStyleChanges(Document document, out IReadOnlyList<StyleChange> changes)
    {
        if (s_converged.TryGetValue(document, out var previous) && previous.Styles is not null)
        {
            s_converged.AddOrUpdate(document, previous with { Styles = null });
        }

        return document.TryDrainStyleChanges(out changes);
    }

    /// <summary>The container sizes the last layout of
    /// <paramref name="document"/> converged on, or null when it did not.</summary>
    internal static Dictionary<Element, QueryContainer>? ConvergedSizes(Document document)
        => s_converged.TryGetValue(document, out var converged) ? converged.Sizes : null;

    /// <summary>Whether the query containers of <paramref name="root"/> have
    /// exactly <paramref name="sizes"/>.</summary>
    internal static bool SizesHold(Dictionary<Element, QueryContainer> sizes, BlockBox root)
        => SameSizes(sizes, Measure(root));

    // Null when there are no containers, which incremental layout requires
    // to reconcile instead of rebuilding.
    private static Func<Element, QueryContainer?>? Lookup(Dictionary<Element, QueryContainer> sizes)
        => sizes.Count == 0 ? null : el => sizes.TryGetValue(el, out var size) ? size : null;

    private static bool ReadsChanged(StyleEngine style, CascadeCache cache, Element element, IReadOnlyList<ContainerRead> reads)
    {
        foreach (var read in reads)
        {
            if (style.ContainerReadChanged(element, read, cache))
            {
                return true;
            }
        }

        return false;
    }

    private static ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)> NewReads()
        => new(ReferenceEqualityComparer.Instance);

    // Removes from cache every style that reads a container size the current
    // lookup changes, with the styles of its element's descendants, which inherit
    // from it. Returns those elements and the elements of uncached styles that read
    // a changed size, such as pseudo-element styles, or null when no style would
    // change: the next pass would then repeat this one. reads keeps the entries of
    // the styles that stay cached.
    private static List<Element>? Invalidate(
        StyleEngine style,
        CascadeCache cache,
        ref ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)> reads)
    {
        var requeried = new List<Element>();
        foreach (var (_, read) in reads)
        {
            if (ReadsChanged(style, cache, read.Element, read.Reads))
            {
                requeried.Add(read.Element);
            }
        }

        // A shared style can serve an element under another container, so each
        // cached element checks its own container against the size its style read.
        var stale = new List<Element>();
        foreach (var (element, computed) in cache.ElementEntries)
        {
            if (reads.TryGetValue(computed, out var read)
                && ReadsChanged(style, cache, element, read.Reads))
            {
                stale.Add(element);
            }
        }

        if (requeried.Count == 0 && stale.Count == 0)
        {
            return null;
        }

        foreach (var element in stale)
        {
            RemoveSubtree(cache, element);
        }

        // Sharing entries may hold removed styles; the next pass rebuilds them.
        cache.ClearShared();
        reads = KeptReads(cache, reads);
        requeried.AddRange(stale);
        return requeried;
    }

    // The entries of reads whose style the cache still holds.
    private static ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)> KeptReads(
        CascadeCache cache,
        ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)> reads)
    {
        var kept = NewReads();
        if (reads.IsEmpty)
        {
            return kept;
        }

        foreach (var (_, computed) in cache.ElementEntries)
        {
            if (reads.TryGetValue(computed, out var read))
            {
                kept.TryAdd(computed, read);
            }
        }

        return kept;
    }

    // Evicts root and every element whose style inherits through it.
    internal static void RemoveSubtree(CascadeCache cache, Element root)
    {
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            cache.Remove(element);
            foreach (var child in FlatTree.Children(element))
            {
                if (child is Element el)
                {
                    stack.Push(el);
                }
            }

            if (element.ShadowRoot is null)
            {
                continue;
            }

            // A host child that no slot takes is outside the flat tree, but
            // its style still inherits from the host.
            for (var child = element.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Element el && ReferenceEquals(FlatTree.InheritanceParent(el), element))
                {
                    stack.Push(el);
                }
            }
        }
    }

    private static Dictionary<Element, QueryContainer> Measure(BlockBox root)
    {
        var sizes = new Dictionary<Element, QueryContainer>();
        var stack = new Stack<Box.Box>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var box = stack.Pop();
            foreach (var child in box.Children)
            {
                stack.Push(child);
            }

            // A box that size containment does not apply to, such as a
            // non-atomic inline or a table cell, is not an eligible query container.
            if (box.Element is not { } element || !IntrinsicSizes.ContainmentApplies(box) || box.Style is not { } style)
            {
                continue;
            }

            var width = box.Frame.Width - box.Padding.Horizontal - box.Border.Horizontal;
            var height = box.Frame.Height - box.Padding.Vertical - box.Border.Vertical;
            if (QueryContainer.FromContentBox(style, width, height) is { } container)
            {
                sizes.TryAdd(element, container);
            }
        }

        return sizes;
    }

    private static bool SameSizes(
        Dictionary<Element, QueryContainer> a,
        Dictionary<Element, QueryContainer> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var (element, size) in a)
        {
            if (!b.TryGetValue(element, out var other)
                || other.Width != size.Width
                || other.Height != size.Height
                || other.IsVertical != size.IsVertical
                || other.SupportsWidth != size.SupportsWidth
                || !other.Names.SequenceEqual(size.Names, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
