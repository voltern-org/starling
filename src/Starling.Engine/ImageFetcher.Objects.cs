// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Paint;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    internal ImageSource? DecodeEmbeddedImage(Element element, StarlingUrl url, ReadOnlyMemory<byte> bytes)
    {
        if (_disposed || bytes.Length > _limits.MaxResponseBytes)
        {
            return null;
        }
        try
        {
            var image = RasterImageDecoder.DecodeForDisplay(bytes, Pixels.CapacityBytes);
            // An object-src response must not populate the img-src URL cache.
            var fetched = new FetchedImage(image, CorsSameOrigin: false, url);
            if (!Admit(url.ToString(), fetched, indexUrl: false, cacheResponse: false))
            {
                (image as IDisposable)?.Dispose();
                ImageFetcherLog.DecodedBudgetExceeded(_log, url.ToString(), Pixels.CapacityBytes);
                return null;
            }
            Claim(image, element);
            Interlocked.Increment(ref _version);
            return image;
        }
        catch (Exception ex) when (ex is IOException or ImageDecodeException)
        {
            ImageFetcherLog.ImageDecodeFailed(_log, ex, url.ToString());
            return null;
        }
    }
}
