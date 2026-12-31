// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Bindings;
using Starling.Css.Media;
using Starling.Dom;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    internal sealed partial class LiveImages
    {
        // A display:none ancestor keeps the last measured source size. The
        // removing steps clear it, including for descendants.
        private sealed class AutoSizeState
        {
            internal ImageSourceSize? Size;
            internal double Ratio;
        }

        private ConditionalWeakTable<Element, AutoSizeState>? _autoSizes;
        private int _autoSizeVersion = -1;
        private int _autoRenderVersion = -1;
        private Action? _refreshAutoSizes;
        private bool _awaitingResize;
        private bool HasAutoSizeChanges => !_awaitingResize && _autoSizes is not null && Layout is not null
            && (_autoSizeVersion != _document.LayoutInvalidationVersion || _autoRenderVersion != _document.RenderInvalidationVersion);

        private ImageSourceSize? AutoSize(Element image, string? sizes)
        {
            if (!AllowsAutoSizes(image, sizes))
            {
                return null;
            }

            var state = (_autoSizes ??= []).GetValue(image, static _ => new AutoSizeState());
            if (image.IsConnected && Layout is { } layout && Measure(image, layout) is { } size)
            {
                state.Size = size;
                state.Ratio = size.Fit == ImageSourceFit.Width ? 0 : Srcset.AttributeRatio(image);
            }

            return state.Size;
        }

        private static ImageSourceSize? Measure(Element image, ILayoutHost layout)
        {
            if (!layout.TryGetBoxSizes(image, out var box))
            {
                return null;
            }
            var fit = layout.GetComputedProperty(image, "object-fit") switch
            {
                "contain" or "scale-down" => ImageSourceFit.Contain,
                "cover" => ImageSourceFit.Cover,
                _ => ImageSourceFit.Width,
            };
            return new ImageSourceSize(box.ContentWidth, box.ContentHeight, fit);
        }

        internal void ResetAutoSizes(Element root)
        {
            if (_autoSizes is null)
            {
                return;
            }

            if (_autoSizes.TryGetValue(root, out var item))
            {
                item.Size = null;
            }
            foreach (var node in root.ShadowIncludingDescendants())
            {
                if (node is Element element && _autoSizes.TryGetValue(element, out var child))
                {
                    child.Size = null;
                }
            }
        }

        private void RefreshAutoSizes()
        {
            _awaitingResize = false;
            if (!HasAutoSizeChanges || _autoSizes is null || Layout is not { } layout)
            {
                return;
            }

            _autoSizeVersion = _document.LayoutInvalidationVersion;
            _autoRenderVersion = _document.RenderInvalidationVersion;
            foreach (var (image, previous) in _autoSizes)
            {
                if (!image.IsConnected || !ReferenceEquals(image.OwnerDocument, _document) || _scheduledSet.Contains(image)
                    || !AllowsAutoSizes(image, image.GetAttribute("sizes"))
                    || Measure(image, layout) is not { } size
                    || previous.Size == size && (size.Fit == ImageSourceFit.Width || previous.Ratio == Srcset.AttributeRatio(image)))
                {
                    continue;
                }

                if (_lazy.TryGetValue(image, out var deferred) && HtmlImageElements.IsActive(deferred.Request))
                {
                    HtmlImageElements.RequestUpdate(image);
                }
                else if (HtmlImageElements.ReactToEnvironmentChange(image, _environment) is ImageUpdate.Fetch fetch)
                {
                    // HTML §4.8.4.3. An automatic size change sets "maybe omit
                    // events". Same-URL updates only change the natural size.
                    if (HtmlImageElements.CurrentImage(image) is { } current
                        && HtmlImageElements.CurrentSrc(image) == fetch.Request.CurrentUrl)
                    {
                        HtmlImageElements.Finish(fetch.Request, current with { Density = fetch.Density });
                        Interlocked.Increment(ref _owner._version);
                    }
                    else
                    {
                        Start(fetch);
                    }
                }
            }
        }
    }
}
