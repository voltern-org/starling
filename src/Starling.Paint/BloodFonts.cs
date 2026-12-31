// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Starling.Paint;

internal static partial class BloodFonts
{
    private const string Library = "starling_fonts";

    [LibraryImport(Library, EntryPoint = "font_glyph")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Lookup(ReadOnlySpan<byte> data, nuint length, int codePoint);

    [LibraryImport(Library, EntryPoint = "font_script")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static partial uint Script(int codePoint);

    [LibraryImport(Library, EntryPoint = "font_prepare_face")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial ulong Prepare(ReadOnlySpan<byte> data, nuint length);

    [LibraryImport(Library, EntryPoint = "font_release")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Release(ulong handle);

    [LibraryImport(Library, EntryPoint = "font_shape_face")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ShapeText(ulong handle, ReadOnlySpan<byte> data, nuint dataLength, ReadOnlySpan<uint> axes,
        nuint axisWords, ReadOnlySpan<uint> features, nuint featureWords, ReadOnlySpan<byte> language, nuint languageLength,
        uint script, uint flags, ReadOnlySpan<uint> text, nuint length, Span<int> slots, nuint capacity);

    [LibraryImport(Library, EntryPoint = "font_outline")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ReadOutline(ReadOnlySpan<byte> data, nuint length, ReadOnlySpan<uint> axes, nuint axisWords,
        uint glyph, Span<float> slots, nuint capacity);

    [LibraryImport(Library, EntryPoint = "font_batch")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Masks(ReadOnlySpan<byte> data, nuint length, ReadOnlySpan<uint> axes, nuint axisWords,
        float size, Span<int> slots, nuint count, Span<byte> alpha, nuint capacity);

    internal static bool Valid(byte[] data) => Lookup(data, (nuint)data.Length, 0) >= 0;

    internal static int Glyph(byte[] data, int codePoint) => Math.Max(0, Lookup(data, (nuint)data.Length, codePoint));

    // The bridge reads alternating OpenType tags and IEEE 754 values as native-endian words.
    private static ReadOnlySpan<uint> Axes(Font font) => MemoryMarshal.Cast<(uint, float), uint>(font.Variations.AsSpan());

    private static int Outline(Font font, ushort glyphId, Span<float> slots)
    {
        var axes = Axes(font);
        return ReadOutline(font.Data, (nuint)font.Data.Length, axes, (nuint)axes.Length, glyphId, slots, (nuint)slots.Length);
    }

    internal static int Raster(Font font, float size, Span<int> slots, Span<byte> alpha)
    {
        var axes = Axes(font);
        return Masks(font.Data, (nuint)font.Data.Length, axes, (nuint)axes.Length, size, slots, (nuint)slots.Length, alpha, (nuint)alpha.Length);
    }

    private const int FaceLimit = 8;
    private sealed record PreparedFace(byte[] Data, ulong Handle);

    // Fibrin borrows the same bytes for each call. Only idle faces can be reused or evicted.
    private static readonly List<PreparedFace> Idle = new(FaceLimit);
    private static int s_borrowed;
    private static bool s_unloading;

    static BloodFonts()
    {
        AssemblyLoadContext.GetLoadContext(typeof(BloodFonts).Assembly)!.Unloading += static _ =>
        {
            lock (Idle)
            {
                s_unloading = true;
                foreach (var face in Idle)
                {
                    Release(face.Handle);
                }

                Idle.Clear();
            }
        };
    }

    internal static int Shape(Font font, uint script, uint flags, ReadOnlySpan<uint> text, Span<int> slots)
    {
        PreparedFace? face = null;
        ulong evicted = 0;
        lock (Idle)
        {
            while (s_borrowed == FaceLimit)
            {
                Monitor.Wait(Idle);
            }

            for (var i = Idle.Count - 1; i >= 0; i--)
            {
                var candidate = Idle[i];
                if (candidate.Data == font.Data)
                {
                    face = candidate;
                    Idle.RemoveAt(i);
                    break;
                }
            }

            if (face is null && s_borrowed + Idle.Count == FaceLimit)
            {
                evicted = Idle[0].Handle;
                Idle.RemoveAt(0);
            }

            s_borrowed++;
        }

        try
        {
            if (evicted != 0)
            {
                Release(evicted);
            }

            if (face is null)
            {
                var handle = Prepare(font.Data, (nuint)font.Data.Length);
                if (handle == 0)
                {
                    throw new InvalidDataException("Fibrin could not prepare the font.");
                }

                face = new PreparedFace(font.Data, handle);
            }

            var axes = Axes(font);
            var features = font.FeatureSettings;
            var language = font.LanguageBytes;
            return ShapeText(face.Handle, face.Data, (nuint)face.Data.Length, axes, (nuint)axes.Length,
                features, (nuint)features.Length, language, (nuint)language.Length, script, flags,
                text, (nuint)text.Length, slots, (nuint)slots.Length);
        }
        finally
        {
            lock (Idle)
            {
                s_borrowed--;
                if (face is not null)
                {
                    if (s_unloading)
                    {
                        Release(face.Handle);
                    }
                    else
                    {
                        Idle.Add(face);
                    }
                }

                Monitor.Pulse(Idle);
            }
        }
    }
}
