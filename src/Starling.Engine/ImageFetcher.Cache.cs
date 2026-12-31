// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    // All changes to the lookup tables and usage order share this lock.
    // Fetches can probe _fetched concurrently before checking policy.
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<ImageSource, LinkedListNode<CacheEntry>> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _byUrl = new(StringComparer.Ordinal);
    private readonly HashSet<string> _requestedCssUrls = new(StringComparer.Ordinal);

    // The absolute URLs of the CSS images a Content Security Policy blocked.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _blockedCssImages = new(StringComparer.Ordinal);

    // The request key of each element's last request, when a Content Security Policy blocked it.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, string> _blockedElementRequests = [];
    private readonly LinkedList<CacheEntry> _usage = [];
    private readonly HashSet<AnimatedImage> _animations = [];

    public int AnimationVersion { get; private set; }

    public bool HasAnimatedImages
    {
        get
        {
            lock (_cacheLock)
            {
                return _animations.Count != 0;
            }
        }
    }

    private bool AdvanceImages(double nowMs)
    {
        var changed = false;
        var svgChanged = false;
        lock (_cacheLock)
        {
            foreach (var animation in _animations)
            {
                var entry = _entries[animation].Value;
                var usage = UsageOf(entry);
                if (usage == ImageUsage.Unused)
                {
                    _animations.Remove(animation);
                    continue;
                }

                if (animation.Advance(nowMs))
                {
                    changed = true;
                    svgChanged |= usage == ImageUsage.InlineSvg;
                }

                if (animation.Finished)
                {
                    _animations.Remove(animation);
                }
            }
        }

        // The inline SVG scene captures its image frames before display list construction.
        if (svgChanged)
        {
            Interlocked.Increment(ref _version);
        }

        if (changed)
        {
            AnimationVersion++;
        }

        return changed;
    }

    // An image that layout or paint resolved for CSS since the last sweep counts as in use.
    private long _cssEpoch;

    private sealed class CacheEntry(string key, ImageSource image, PixelLease lease)
    {
        public string Key { get; } = key;
        public ImageSource Image { get; } = image;
        public PixelLease Lease { get; } = lease;
        public long LastCssEpoch = -1;
        public List<string>? Aliases;
        public List<WeakReference<Element>>? Claimants;

        // An image a one-shot render placed on an element. It lives as long as the page.
        public bool Pinned;

        // Decoded but not yet handed to the element or style that asked for it.
        public bool Fresh = true;
    }

    private bool Admit(string key, FetchedImage fetched, bool indexUrl, bool cacheResponse = true)
    {
        // A vector image is charged for its raster at the default size, the
        // same pixels an uncropped ImageBitmap of it shares. Getting the lease
        // can call Reclaim, so do this outside the lock.
        var image = fetched.Image;
        var pixels = image is VectorImage vector ? vector.PixelsAtConcreteSize(300, 150) : image;
        if (Pixels.TryLease(pixels, image.ByteSize) is not { } lease)
        {
            return false;
        }

        lock (_cacheLock)
        {
            if (_disposed)
            {
                lease.Release();
                return false;
            }

            var node = _usage.AddLast(new CacheEntry(key, image, lease));
            _entries.Add(image, node);
            if (image is AnimatedImage animated)
            {
                _animations.Add(animated);
            }

            if (cacheResponse)
            {
                _fetched[key] = fetched;
            }
            if (indexUrl)
            {
                _byUrl[key] = node;
            }
        }

        return true;
    }

    private void Touch(LinkedListNode<CacheEntry> node, bool fromCss)
    {
        if (node.Value.Image is AnimatedImage { Finished: false } animation)
        {
            _animations.Add(animation);
        }

        if (node != _usage.Last)
        {
            _usage.Remove(node);
            _usage.AddLast(node);
        }

        if (fromCss)
        {
            node.Value.LastCssEpoch = _cssEpoch;
            node.Value.Fresh = false;
        }
    }

    private void Claim(ImageSource image, Element element)
    {
        lock (_cacheLock)
        {
            if (!_entries.TryGetValue(image, out var node))
            {
                return;
            }

            Touch(node, fromCss: false);
            node.Value.Fresh = false;
            var claimants = node.Value.Claimants ??= [];
            for (var i = claimants.Count - 1; i >= 0; i--)
            {
                if (!claimants[i].TryGetTarget(out var target))
                {
                    claimants.RemoveAt(i);
                }
                else if (ReferenceEquals(target, element))
                {
                    return;
                }
            }

            claimants.Add(new WeakReference<Element>(element));
        }
    }

    private void Settle(string raw, ImageSource image, bool fromCss)
    {
        lock (_cacheLock)
        {
            if (!_entries.TryGetValue(image, out var node))
            {
                _requestedCssUrls.Remove(raw);
                return;
            }

            var entry = node.Value;
            if (raw != entry.Key && (!_byUrl.TryGetValue(raw, out var current) || current != node))
            {
                (entry.Aliases ??= []).Add(raw);
                _byUrl[raw] = node;
            }

            entry.Fresh = false;
            if (fromCss)
            {
                Touch(node, fromCss: true);
            }
        }
    }

    private void Pin(ImageSource image)
    {
        lock (_cacheLock)
        {
            if (_entries.TryGetValue(image, out var node))
            {
                node.Value.Pinned = true;
                node.Value.Fresh = false;
            }
        }
    }

    private enum ImageUsage { Unused, InUse, InlineSvg }

    private ImageUsage UsageOf(CacheEntry entry)
    {
        var inUse = entry.Pinned || entry.Fresh || entry.LastCssEpoch == _cssEpoch;
        if (entry.Claimants is { } claimants)
        {
            foreach (var claimant in claimants)
            {
                if (claimant.TryGetTarget(out var element)
                    && ReferenceEquals(HtmlEmbeddedImages.Current(element) ?? HtmlImageElements.CurrentImage(element)?.Image, entry.Image))
                {
                    if (element is Dom.Svg.SvgImageElement { IsConnected: true })
                    {
                        return ImageUsage.InlineSvg;
                    }

                    inUse = true;
                }
            }
        }

        return inUse ? ImageUsage.InUse : ImageUsage.Unused;
    }

    // Drop the least recently used entries until the request fits. Other
    // holders may keep the same pixels charged after we release our lease.
    private void Reclaim(long needed)
    {
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return;
            }

            var node = _usage.First;
            while (node is not null && Pixels.UsedBytes > Pixels.CapacityBytes - needed)
            {
                var next = node.Next;
                if (UsageOf(node.Value) == ImageUsage.Unused)
                {
                    Release(node);
                }

                node = next;
            }

            _cssEpoch++;
        }
    }

    private void Release(LinkedListNode<CacheEntry> node)
    {
        var entry = node.Value;
        _usage.Remove(node);
        _entries.Remove(entry.Image);
        if (entry.Image is AnimatedImage animated)
        {
            _animations.Remove(animated);
        }

        entry.Lease.Release();

        // A parallel decode may have replaced a URL since this entry arrived.
        if (_fetched.TryGetValue(entry.Key, out var fetched) && ReferenceEquals(fetched.Image, entry.Image))
        {
            _fetched.TryRemove(entry.Key, out _);
        }

        RemoveUrl(entry.Key, node);
        if (entry.Aliases is { } aliases)
        {
            foreach (var raw in aliases)
            {
                RemoveUrl(raw, node);
            }
        }
    }

    private void RemoveUrl(string url, LinkedListNode<CacheEntry> node)
    {
        if (_byUrl.TryGetValue(url, out var current) && current == node)
        {
            _byUrl.Remove(url);
            _requestedCssUrls.Remove(url);
        }
    }

    private void DisposeCache()
    {
        lock (_cacheLock)
        {
            foreach (var entry in _usage)
            {
                (entry.Image as IDisposable)?.Dispose();
                entry.Lease.Release();
            }

            _usage.Clear();
            _animations.Clear();
            _entries.Clear();
            _byUrl.Clear();
            _fetched.Clear();
            _requestedCssUrls.Clear();
            _blockedCssImages.Clear();
        }
    }
}
