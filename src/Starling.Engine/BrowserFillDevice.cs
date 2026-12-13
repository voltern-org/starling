// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

/// <summary>Clipped device pixels, top left origin, straight RGBA8. The first command clears the entire target.</summary>
public readonly record struct BrowserFill
{
    internal BrowserFill(Rect destination, CssColor color, BrowserSource? source, Rect uv)
    {
        X = (int)destination.X;
        Y = (int)destination.Y;
        Width = (int)destination.Width;
        Height = (int)destination.Height;
        Source = source;
        U0 = (float)uv.X;
        V0 = (float)uv.Y;
        U1 = (float)uv.Right;
        V1 = (float)uv.Bottom;
        R = color.R;
        G = color.G;
        B = color.B;
        A = color.A;
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public byte R { get; }
    public byte G { get; }
    public byte B { get; }
    public byte A { get; }
    /// <summary>Null for a solid fill. Otherwise multiply the normalized source region by the fill color.</summary>
    public BrowserSource? Source { get; }
    public float U0 { get; }
    public float V0 { get; }
    public float U1 { get; }
    public float V1 { get; }
}

internal sealed class BrowserFillDevice(bool transparent) : IRenderDevice<ReadOnlyMemory<BrowserFill>>
{
    private static readonly CssColor s_white = new(255, 255, 255);
    private readonly GlyphMaskSource _glyphs = new();

    public ValueTask<IFrameLease<ReadOnlyMemory<BrowserFill>>> SubmitAsync(RenderPlan plan,
        IFrameLease<ReadOnlyMemory<BrowserFill>>? previous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        plan.Preflight(static pass => pass.Item is null or FillRect or DrawImage or DrawText);
        var extent = plan.Extent;
        var commands = new List<BrowserFill>(plan.Passes.Count)
        {
            new(new Rect(0, 0, extent.Width, extent.Height), transparent ? CssColor.Transparent : s_white, null, default),
        };
        var images = new Dictionary<ImageVersion, BrowserSource>();
        var masks = new Dictionary<ReadOnlyMemory<float>, BrowserSource>();
        if (previous is not null)
        {
            foreach (ref readonly var command in previous.View.Span)
            {
                if (command.Source is { Version: { } version } image)
                {
                    images.TryAdd(version, image);
                }
                else if (command.Source is { } mask)
                {
                    masks.TryAdd(mask.Coverage, mask);
                }
            }
        }

        for (var i = 1; i < plan.Passes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pass = plan.Passes[i];
            var visible = commands[0];
            var region = new Rect(0, 0, visible.Width, visible.Height);
            for (var clip = pass.Clip; clip is not null; clip = clip.Parent)
            {
                if (clip.Shape is not ClipShape.RoundedBox { Radii.IsZero: true } box)
                {
                    throw new NotSupportedException("GPU browser textures require rectangular clips.");
                }

                region = Intersect(region, DeviceRect(box.Bounds, clip.Transform, plan));
            }

            switch (pass.Item)
            {
                case FillRect fill:
                    Add(DeviceRect(fill.Bounds, pass.Transform, plan), fill.Color, null, null);
                    break;
                case DrawImage image:
                    if (!images.TryGetValue(image.Source.Version, out var source))
                    {
                        source = new BrowserSource(image.Source);
                        images.Add(image.Source.Version, source);
                    }

                    Add(DeviceRect(image.Bounds, pass.Transform, plan), s_white, source, image.SourceRect);
                    break;
                case DrawText text:
                    var (x, y) = Offset(pass.Transform, plan);
                    foreach (var glyph in _glyphs.GetMasks(text, plan.WebFonts, text.X + x, text.BaselineY + y, plan.Scale))
                    {
                        if (!masks.TryGetValue(glyph.Coverage, out var mask))
                        {
                            mask = new BrowserSource(glyph);
                            masks.Add(glyph.Coverage, mask);
                        }

                        Add(new Rect(glyph.X, glyph.Y, glyph.Width, glyph.Height), text.Color, mask, null);
                    }

                    break;
            }

            void Add(Rect bounds, CssColor color, BrowserSource? texture, Rect? crop)
            {
                var dest = Intersect(region, bounds);
                if (dest.Width <= 0 || dest.Height <= 0 || color.A == 0)
                {
                    return;
                }

                Rect uv = default;
                if (texture is not null)
                {
                    var src = crop ?? new Rect(0, 0, texture.Width, texture.Height);
                    var du = src.Width / texture.Width / bounds.Width;
                    var dv = src.Height / texture.Height / bounds.Height;
                    uv = new Rect(src.X / texture.Width + (dest.X - bounds.X) * du,
                        src.Y / texture.Height + (dest.Y - bounds.Y) * dv, dest.Width * du, dest.Height * dv);
                }

                commands.Add(new BrowserFill(dest, color, texture, uv));
            }
        }

        var descriptor = new ImageDescriptor(ImageVersion.Create(), extent, plan.Scale);
        return ValueTask.FromResult<IFrameLease<ReadOnlyMemory<BrowserFill>>>(FrameLease<ReadOnlyMemory<BrowserFill>>.Create(
            commands.ToArray(), descriptor, static () => { },
            static _ => throw new NotSupportedException("Draw commands have no bitmap storage.")));
    }

    private static Rect Intersect(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Min(a.Right, b.Right) - x, Math.Min(a.Bottom, b.Bottom) - y);
    }

    private static (double X, double Y) Offset(Matrix2D matrix, RenderPlan plan)
    {
        if (matrix is not { A: 1, B: 0, C: 0, D: 1 })
        {
            throw new NotSupportedException("GPU browser textures support translations only.");
        }

        return (matrix.E - plan.Viewport.X, matrix.F - plan.Viewport.Y);
    }

    private static Rect DeviceRect(Rect bounds, Matrix2D matrix, RenderPlan plan)
    {
        var (x, y) = Offset(matrix, plan);
        var rect = new Rect((bounds.X + x) * plan.Scale, (bounds.Y + y) * plan.Scale,
            bounds.Width * plan.Scale, bounds.Height * plan.Scale);
        if (!double.IsInteger(rect.X) || !double.IsInteger(rect.Y) || !double.IsInteger(rect.Right) || !double.IsInteger(rect.Bottom))
        {
            throw new NotSupportedException("GPU browser textures require integer pixel edges.");
        }

        return rect;
    }
}
