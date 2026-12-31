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

    [LibraryImport(Library, EntryPoint = "font_prepare")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial ulong Prepare(ReadOnlySpan<byte> data, nuint length, ReadOnlySpan<uint> axes, nuint axisWords, uint script, uint flags);

    [LibraryImport(Library, EntryPoint = "font_release")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Release(ulong handle);

    [LibraryImport(Library, EntryPoint = "font_shape")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ShapeText(ulong handle, ReadOnlySpan<uint> text, nuint length, Span<int> slots, nuint capacity);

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

    private const int PlanLimit = 8;
    private sealed record Plan(byte[] Data, (uint, float)[] Variations, uint Script, uint Flags, ulong Handle);

    // Fibrin moves lookup tables into a temporary face. Only idle plans can be reused or evicted.
    private static readonly List<Plan> Idle = new(PlanLimit);
    private static int s_borrowed;
    private static bool s_unloading;

    static BloodFonts()
    {
        AssemblyLoadContext.GetLoadContext(typeof(BloodFonts).Assembly)!.Unloading += static _ =>
        {
            lock (Idle)
            {
                s_unloading = true;
                foreach (var plan in Idle)
                {
                    Release(plan.Handle);
                }

                Idle.Clear();
            }
        };
    }

    internal static int Shape(Font font, uint script, uint flags, ReadOnlySpan<uint> text, Span<int> slots)
    {
        Plan? plan = null;
        ulong evicted = 0;
        lock (Idle)
        {
            while (s_borrowed == PlanLimit)
            {
                Monitor.Wait(Idle);
            }

            for (var i = Idle.Count - 1; i >= 0; i--)
            {
                var candidate = Idle[i];
                if (candidate.Data == font.Data && candidate.Script == script && candidate.Flags == flags &&
                    candidate.Variations.AsSpan().SequenceEqual(font.Variations))
                {
                    plan = candidate;
                    Idle.RemoveAt(i);
                    break;
                }
            }

            if (plan is null && s_borrowed + Idle.Count == PlanLimit)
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

            if (plan is null)
            {
                var axes = Axes(font);
                var handle = Prepare(font.Data, (nuint)font.Data.Length, axes, (nuint)axes.Length, script, flags);
                if (handle == 0)
                {
                    throw new InvalidDataException("Fibrin could not prepare the font.");
                }

                plan = new Plan(font.Data, font.Variations, script, flags, handle);
            }

            return ShapeText(plan.Handle, text, (nuint)text.Length, slots, (nuint)slots.Length);
        }
        finally
        {
            lock (Idle)
            {
                s_borrowed--;
                if (plan is not null)
                {
                    if (s_unloading)
                    {
                        Release(plan.Handle);
                    }
                    else
                    {
                        Idle.Add(plan);
                    }
                }

                Monitor.Pulse(Idle);
            }
        }
    }
}
