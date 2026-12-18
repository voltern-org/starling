// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using Starling.Common.Image;
using Starling.Url;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    // Fetch has already supplied the complete body. The budget affects whether an animation decodes as a still.
    private readonly record struct DecodeKey(Origin Origin, string Digest, long Budget);
    private static readonly Lock DecodeGate = new();
    private static readonly Dictionary<DecodeKey, DecodedImage> Stills = [];
    private static readonly Queue<DecodeKey> InsertionOrder = [];
    private const int StillCapacity = 16 * 1024 * 1024;
    private static long _stillBytes;

    private ImageSource DecodePublicImage(ImageBody body)
    {
        var key = new DecodeKey(Origin.Of(body.ResponseUrl), Convert.ToHexString(SHA256.HashData(body.Bytes)), Pixels.CapacityBytes);
        lock (DecodeGate)
        {
            if (Stills.TryGetValue(key, out var cached))
            {
                return cached.Retain();
            }
        }

        var decoded = Decode(body.Bytes, Pixels);
        if (decoded is DecodedImage still && still.ByteSize <= StillCapacity)
        {
            lock (DecodeGate)
            {
                if (Stills.ContainsKey(key))
                {
                    return decoded;
                }

                while (_stillBytes + still.ByteSize > StillCapacity || Stills.Count >= 128)
                {
                    Stills.Remove(InsertionOrder.Dequeue(), out var oldest);
                    _stillBytes -= oldest!.ByteSize;
                    oldest.Dispose();
                }

                InsertionOrder.Enqueue(key);
                Stills.Add(key, still.Retain());
                _stillBytes += still.ByteSize;
            }
        }

        return decoded;
    }
}
