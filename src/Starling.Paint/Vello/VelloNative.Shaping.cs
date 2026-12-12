// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Starling.Paint.Vello;

internal static partial class VelloNative
{
    internal readonly record struct ShapeFace(nuint Family, float Size, float Spacing, nuint AxisCount);
    internal readonly record struct ShapeAxis(uint Tag, float Value);
    internal readonly record struct ShapeSpan(int Start, int Face);
    internal readonly record struct ShapeGlyph(int Cluster, int Face, uint GlyphId, float Advance, float X, float Y);

    internal sealed class Shaper : SafeHandleZeroOrMinusOneIsInvalid
    {
        [ThreadStatic]
        private static Shaper? s_current;

        private readonly Dictionary<byte[], nuint> _families = [];
        private long _bytes;

        private Shaper() : base(true) => SetHandle(ShaperNew());

        internal static Shaper ForRun()
        {
            // Recycle only between runs: every face in one call needs a live registration.
            if (s_current is { _families.Count: >= 128 } or { _bytes: >= 64 * 1024 * 1024 })
            {
                s_current.Dispose();
                s_current = null;
            }

            return s_current ??= new Shaper();
        }

        internal nuint Register(byte[] data)
        {
            if (_families.TryGetValue(data, out var family))
            {
                return family;
            }

            var index = ShaperRegister(this, data, (nuint)data.Length);
            if (index < 0)
            {
                throw new InvalidDataException("Parley could not register the font.");
            }

            _families.Add(data, (nuint)index);
            _bytes += data.Length;
            return (nuint)index;
        }

        protected override bool ReleaseHandle()
        {
            ShaperFree(handle);
            return true;
        }
    }

    [LibraryImport("starling_vello", EntryPoint = "starling_shaper_new")]
    private static partial nint ShaperNew();

    [LibraryImport("starling_vello", EntryPoint = "starling_shaper_free")]
    private static partial void ShaperFree(nint shaper);

    [LibraryImport("starling_vello", EntryPoint = "starling_shaper_register")]
    private static partial nint ShaperRegister(Shaper shaper, ReadOnlySpan<byte> data, nuint length);

    // The shaper owns the result until the next call on this thread.
    [LibraryImport("starling_vello", EntryPoint = "starling_shape", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint Shape(Shaper shaper, string text, nuint length,
        ReadOnlySpan<ShapeFace> faces, nuint faceCount, ReadOnlySpan<ShapeAxis> axes, nuint axisCount,
        ReadOnlySpan<ShapeSpan> spans, nuint spanCount, byte disableKerning, int direction, out nuint count);
}
