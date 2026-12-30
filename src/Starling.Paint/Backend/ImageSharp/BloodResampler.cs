// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.PixelFormats;

namespace Starling.Paint.Backend;

internal static partial class BloodResampler
{
    [LibraryImport("starling_resample", EntryPoint = "starling_triangle_f32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TriangleRow(ReadOnlySpan<float> top, nuint topLength, ReadOnlySpan<float> bottom,
        nuint bottomLength, Span<float> output, nuint outputLength, ReadOnlySpan<float> columns, nuint count, float fy);

    [LibraryImport("starling_resample", EntryPoint = "starling_gaussian_f32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GaussianRow(ReadOnlySpan<float> input, nuint inputLength, ReadOnlySpan<int> offsets,
        nuint offsetCount, ReadOnlySpan<float> weights, nuint weightCount, Span<float> output, nuint outputLength);

    public static bool Convolve(ReadOnlySpan<Vector4> input, ReadOnlySpan<int> offsets, ReadOnlySpan<float> weights, Span<Vector4> output)
    {
        var samples = MemoryMarshal.Cast<Vector4, float>(input);
        var values = MemoryMarshal.Cast<Vector4, float>(output);
        return GaussianRow(samples, (nuint)samples.Length, offsets, (nuint)offsets.Length,
            weights, (nuint)weights.Length, values, (nuint)values.Length) == 1;
    }

    public static Image<Rgba32>? TryTransform(Image<Rgba32> source, Rectangle crop, int edgePad, Matrix4x4 matrix, Size size)
    {
        // Only independent axes can share the same pair of source rows for a whole scanline.
        if (matrix != Matrix4x4.CreateScale(matrix.M11, matrix.M22, 1) * Matrix4x4.CreateTranslation(matrix.M41, matrix.M42, 0)
            || matrix.M11 <= 0 || matrix.M22 <= 0)
        {
            return null;
        }

        matrix.M41 += (matrix.M11 * 0.5f) - 0.5f;
        matrix.M42 += (matrix.M22 * 0.5f) - 0.5f;
        // Inversion can round W away from one. Keep the same divide as the projective sampler.
        if (!Matrix4x4.Invert(matrix, out var inverse)
            || !(inverse.M44 > 0 && inverse.M41 >= 0 && inverse.M42 >= 0))
        {
            return null;
        }

        var lastX = (((size.Width - 1) * inverse.M11) + inverse.M41) / inverse.M44;
        var lastY = (((size.Height - 1) * inverse.M22) + inverse.M42) / inverse.M44;
        if (!(lastX < crop.Width + 2 * edgePad - 1 && lastY < crop.Height + 2 * edgePad - 1))
        {
            return null;
        }

        var first = (int)(inverse.M41 / inverse.M44);
        var width = (int)lastX - first + 2;
        // Bound worker scratch for large reductions. Each row needs at most two taps per output pixel.
        if (width > 2L * size.Width || first >= crop.Width + edgePad || first + width <= edgePad)
        {
            return null;
        }

        var result = new Image<Rgba32>(size.Width, size.Height);
        var rows = new Rows(source, crop, edgePad, result, inverse, first, width);
        try
        {
            ParallelRowIterator.IterateRowIntervals<Rows, Vector4>(source.Configuration, result.Bounds, rows);
        }
        catch
        {
            result.Dispose();
            throw;
        }

        if (rows.Failed.Value)
        {
            result.Dispose();
            return null;
        }

        return result;
    }

    private readonly struct Rows(Image<Rgba32> source, Rectangle crop, int edgePad, Image<Rgba32> result,
        Matrix4x4 inverse, int first, int width) : IRowIntervalOperation<Vector4>
    {
        // ImageSharp copies the operation to each worker. Any failed interval invalidates the whole image.
        public StrongBox<bool> Failed { get; } = new();

        public int GetRequiredBufferLength(Rectangle bounds) => checked(bounds.Width + 2 * width + (bounds.Width + 3) / 4);

        public void Invoke(in RowInterval rows, Span<Vector4> buffer)
        {
            var row = buffer[..result.Width];
            var values = MemoryMarshal.Cast<Vector4, float>(row);
            var even = buffer.Slice(result.Width, width);
            var odd = buffer.Slice(result.Width + width, width);
            var columns = MemoryMarshal.Cast<Vector4, float>(buffer[(result.Width + 2 * width)..])[..result.Width];
            for (var x = 0; x < columns.Length; x++)
            {
                columns[x] = (((x * inverse.M11) + inverse.M41) / inverse.M44) - first;
            }

            var previous = -2;
            try
            {
                for (var y = rows.Min; y < rows.Max; y++)
                {
                    var py = ((y * inverse.M22) + inverse.M42) / inverse.M44;
                    var index = (int)py;
                    // When the source advances one row, the old lower row becomes the new upper row.
                    var upper = (index & 1) == 0 ? even : odd;
                    var lower = (index & 1) == 0 ? odd : even;
                    if (index > previous + 1)
                    {
                        Read(index, upper);
                    }
                    if (index != previous)
                    {
                        Read(index + 1, lower);
                        previous = index;
                    }

                    var top = MemoryMarshal.Cast<Vector4, float>(upper);
                    var bottom = MemoryMarshal.Cast<Vector4, float>(lower);
                    if (TriangleRow(top, (nuint)top.Length, bottom, (nuint)bottom.Length, values, (nuint)values.Length,
                        columns, (nuint)columns.Length, py - index) != 1)
                    {
                        Failed.Value = true;
                        return;
                    }

                    PixelOperations<Rgba32>.Instance.FromVector4Destructive(source.Configuration, row,
                        result.DangerousGetPixelRowMemory(y).Span, PixelConversionModifiers.Premultiply | PixelConversionModifiers.Scale);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                Failed.Value = true;
            }
        }

        private void Read(int index, Span<Vector4> row)
        {
            // Extend the edges in worker scratch instead of copying the entire image into a padded bitmap.
            var y = crop.Y + Math.Clamp(index - edgePad, 0, crop.Height - 1);
            var left = Math.Max(edgePad - first, 0);
            var end = Math.Min(crop.Width + edgePad - first, width);
            var pixels = source.DangerousGetPixelRowMemory(y).Span.Slice(crop.X + first + left - edgePad, end - left);
            PixelOperations<Rgba32>.Instance.ToVector4(source.Configuration, pixels, row[left..end], PixelConversionModifiers.Premultiply);
            row[..left].Fill(row[left]);
            row[end..].Fill(row[end - 1]);
        }
    }
}
#endif
