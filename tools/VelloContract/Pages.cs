// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Tree;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

internal static class Pages
{
    private const int Width = 192;
    private const int Height = 112;
    private const int DamageHeight = 40;

    private sealed record Fixture(string Name, string Content, Action<BitmapView> Check);

    public static async Task RunAsync(IRenderDevice<BitmapView> device, string directory, CancellationToken cancellationToken)
    {
        Fixture[] fixtures =
        [
            new("effects", """
                <div style="left:12px;background:#00f;opacity:.5;border-radius:16px"></div>
                <div style="left:100px;background:#f00;filter:invert(100%);box-shadow:4px 4px 0 #0f0"></div>
                """, view =>
                {
                    Pixel(view, 12, 48, 255, 255, 255, 0);
                    Pixel(view, 40, 72, 128, 128, 255, tolerance: 1);
                    Pixel(view, 128, 72, 0, 255, 255, 0);
                    Pixel(view, 166, 72, 255, 0, 255, 0);
                }),
            new("gallery", """
                <img style="left:12px" src="badge.svg">
                <img style="left:100px" src="swatch.png">
                """, view =>
                {
                    Pixel(view, 14, 50, 255, 255, 255, 0);
                    Pixel(view, 44, 72, 255, 128, 0, 0);
                    Pixel(view, 132, 72, 0, 96, 192, 0);
                }),
        ];

        foreach (var fixture in fixtures)
        {
            using var initial = Plan(fixture, null);
            using var first = await device.SubmitAsync(initial, null, cancellationToken);
            using var held = first.Retain();
            first.Dispose();
            Check(held.View, fixture, 192, 0, []);
            var original = held.View.Rgba.ToArray();

            // A separate exclusive base lets a device patch storage while A stays readable.
            using var previous = await device.SubmitAsync(initial, null, cancellationToken);
            if (!previous.View.Rgba.Span.SequenceEqual(original))
            {
                throw new InvalidOperationException($"{fixture.Name}: repeated replay differs.");
            }

            using var update = Plan(fixture, previous.Descriptor.Version);
            using var next = await device.SubmitAsync(update, previous, cancellationToken);
            using var full = await device.SubmitAsync(update, null, cancellationToken);
            Check(next.View, fixture, 0, 160, original);
            if (!next.View.Rgba.Span.SequenceEqual(full.View.Rgba.Span))
            {
                throw new InvalidOperationException($"{fixture.Name}: damaged replay differs from full.");
            }

            using var export = await held.ExportAsync(cancellationToken);
            if (export.Width != Width || export.Height != Height || !export.Rgba.AsSpan().SequenceEqual(original))
            {
                throw new InvalidOperationException($"{fixture.Name}: retained export changed.");
            }

            Console.WriteLine($"{fixture.Name}: pixel checks, repeat, damage vs full and retained export passed.");
            await CompareAsync(Path.Combine(directory, fixture.Name + "-A.rgba"), original, cancellationToken);
            await CompareAsync(Path.Combine(directory, fixture.Name + "-B.rgba"), next.View.Rgba, cancellationToken);
        }
    }

    private static RenderPlan Plan(Fixture fixture, ImageVersion? damageBase)
    {
        var document = HtmlParser.Parse($$"""
            <!doctype html><html><head><style>
            body { margin:0; background:white; color:black; font:20px/36px sans-serif }
            header { padding-left:8px; border-right:24px solid {{(damageBase is null ? "#c00000" : "#00a000")}} }
            div,img { position:absolute; top:48px; width:64px; height:48px }
            </style></head><body>
            <header>{{fixture.Name}} {{(damageBase is null ? "offline" : "ready")}}</header>
            {{fixture.Content}}
            </body></html>
            """);
        using var swatch = DecodedImage.FromBuffer(1, 1, [0, 96, 192, 255]);
        var images = new Images(swatch);
        var viewport = new Rect(0, 0, Width, Height);
        var root = new Painter().LayoutDocument(document, new Size(Width, Height), images: images);
        var list = new DisplayListBuilder().Build(root, viewport, images: images, canvasRect: viewport);
        return RenderPlan.Create(list, viewport, 1, null, damageBase is null ? null : new Rect(0, 0, Width, DamageHeight), damageBase);
    }

    private sealed class Images(DecodedImage swatch) : IImageResolver
    {
        public bool TryResolve(Element element, out ResolvedImage image)
        {
            ImageSource source = element.GetAttribute("src") switch
            {
                "swatch.png" => swatch,
                "badge.svg" => SvgImage.ParseText("""
                    <svg xmlns="http://www.w3.org/2000/svg" width="64" height="48">
                    <circle cx="32" cy="24" r="20" fill="#ff8000"/></svg>
                    """, null, null),
                _ => throw new InvalidOperationException("Unknown image."),
            };
            image = new ResolvedImage(source.Natural, source);
            return true;
        }

        public bool TryResolveUrl(string url, out ImageSource image) => NullImageResolver.Instance.TryResolveUrl(url, out image);
    }

    private static void Check(BitmapView view, Fixture fixture, byte red, byte green, ReadOnlySpan<byte> original)
    {
        if (view.Width != Width || view.Height != Height || view.Rgba.Length != Width * Height * 4)
        {
            throw new InvalidOperationException($"{fixture.Name}: unexpected geometry.");
        }

        Pixel(view, 180, 16, red, green, 0, 0);
        int ink = 0;
        int changed = 0;
        for (int y = 0; y < 36; y++)
        {
            for (int x = 8; x < 160; x++)
            {
                int offset = ((y * Width) + x) * 4;
                if (view.Rgba.Span[offset] < 100)
                {
                    ink++;
                }

                if (!original.IsEmpty && original[offset] != view.Rgba.Span[offset])
                {
                    changed++;
                }
            }
        }

        if (ink < 100 || (!original.IsEmpty && changed < 100))
        {
            throw new InvalidOperationException($"{fixture.Name}: insufficient text coverage ({ink} dark, {changed} changed).");
        }

        fixture.Check(view);
    }

    private static void Pixel(BitmapView view, int x, int y, byte r, byte g, byte b, int tolerance)
    {
        var pixel = view.Rgba.Span.Slice(((y * Width) + x) * 4, 4);
        if (Math.Abs(pixel[0] - r) > tolerance || Math.Abs(pixel[1] - g) > tolerance ||
            Math.Abs(pixel[2] - b) > tolerance || pixel[3] != 255)
        {
            throw new InvalidOperationException($"({x},{y}): expected {r},{g},{b},255; got {Convert.ToHexString(pixel)}.");
        }
    }

    private static async Task CompareAsync(string path, ReadOnlyMemory<byte> pixels, CancellationToken cancellationToken)
    {
#if VELLO
        await File.WriteAllBytesAsync(path, pixels, cancellationToken);
#else
        var vello = await File.ReadAllBytesAsync(path, cancellationToken);
        if (pixels.Length != vello.Length)
        {
            throw new InvalidOperationException($"{path}: different buffer sizes.");
        }

        int different = 0;
        int header = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (!pixels.Span.Slice(i, 4).SequenceEqual(vello.AsSpan(i, 4)))
            {
                different++;
                if (i < Width * DamageHeight * 4)
                {
                    header++;
                }
            }
        }

        Console.WriteLine($"{Path.GetFileName(path)}: Vello vs main differs at {different}/{pixels.Length / 4} pixels " +
            $"({header} header, {different - header} body; diagnostic, not a parity gate).");
#endif
    }
}
