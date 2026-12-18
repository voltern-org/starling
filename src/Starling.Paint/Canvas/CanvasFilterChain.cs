// SPDX-License-Identifier: Apache-2.0
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Canvas;
using Starling.Dom;
using Starling.Dom.Svg;
using Starling.Paint.Backend;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Paint.Canvas;

internal abstract record CanvasFilterChain(string Text, double Reach) : CanvasFilter(Text)
{
    public abstract Image<Rgba32> Apply(Image<Rgba32> input, RectangleF bounds);

    internal sealed record Css(string Text, FilterFunction[] Functions)
        : CanvasFilterChain(Text, Math.Ceiling(FilterFunction.HaloPadding(Functions)))
    {
        public override Image<Rgba32> Apply(Image<Rgba32> input, RectangleF bounds) =>
            ImageSharpBackend.ApplyFilterChain(input, Functions, 1, BlurEdge.Transparent);
    }

    private sealed record Reference(string Text, double Reach, SvgNode.Filter Filter) : CanvasFilterChain(Text, Reach)
    {
        public override Image<Rgba32> Apply(Image<Rgba32> input, RectangleF bounds) =>
            // Unlike a missing target, a filter with no primitive tree produces no pixels.
            SvgRenderer.ApplyFilter(input, Filter, 1, () => bounds) ?? new Image<Rgba32>(input.Width, input.Height);
    }

    private sealed record Sequence(string Text, double Reach, CanvasFilterChain[] Steps) : CanvasFilterChain(Text, Reach)
    {
        public override Image<Rgba32> Apply(Image<Rgba32> input, RectangleF bounds)
        {
            var current = input;
            try
            {
                foreach (var step in Steps)
                {
                    var next = step.Apply(current, bounds);
                    if (!ReferenceEquals(current, input) && !ReferenceEquals(current, next))
                    {
                        current.Dispose();
                    }

                    current = next;
                }

                return current;
            }
            catch
            {
                if (!ReferenceEquals(current, input))
                {
                    current.Dispose();
                }

                throw;
            }
        }
    }

    public static CanvasFilterChain? ResolveList(string text, Document document, Func<Document, CanvasFilterChain?>[] steps)
    {
        var resolved = new CanvasFilterChain[steps.Length];
        double reach = 0;
        for (var i = 0; i < steps.Length; i++)
        {
            if (steps[i](document) is not { } step)
            {
                return null;
            }

            resolved[i] = step;
            reach += step.Reach;
        }

        return new Sequence(text, reach, resolved);
    }

    public static CanvasFilterChain? ResolveSvg(string text, Document document, string url)
    {
        // Fragment-only CSS URLs stay local even under a different document base URL.
        string fragment;
        if (url.StartsWith('#'))
        {
            fragment = url[1..];
        }
        else if (document.ResolveUrl(url) is { Fragment: { } id } target
            && target == document.Url with { Fragment = id })
        {
            fragment = id;
        }
        else
        {
            return null;
        }

        if (fragment.Length == 0 || document.GetElementById(Uri.UnescapeDataString(fragment)) is not SvgElement { LocalName: "filter" } element)
        {
            return null;
        }

        // A draw can follow a DOM edit before layout synchronizes the retained SVG scene.
        var filter = new SvgNode.Filter();
        double reach = 0;
        foreach (var child in element.Children)
        {
            if (child is not SvgElement || SvgNodeAttributes.Create(child.LocalName, filter, child) is not SvgNode.FilterPrimitive primitive)
            {
                continue;
            }

            SvgNodeAttributes.Read(primitive, child.LocalName, child.GetAttribute, style: null);
            switch (primitive.Effect)
            {
                case SvgFilterEffect.Blur blur:
                    var sigma = float.IsFinite(blur.StdDeviation) ? Math.Clamp(blur.StdDeviation, 0, (float)CanvasBlur.MaxSigma) : 0;
                    primitive.Effect = new SvgFilterEffect.Blur(sigma);
                    reach += CanvasBlur.Extent(sigma);
                    break;
                case SvgFilterEffect.Offset offset when float.IsFinite(offset.Dx) && float.IsFinite(offset.Dy):
                    reach += Math.Max(Math.Abs(MathF.Round(offset.Dx)), Math.Abs(MathF.Round(offset.Dy)));
                    break;
            }

            filter.AddChild(primitive);
        }

        return new Reference(text, reach, filter);
    }
}
