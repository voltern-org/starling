// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;

namespace Starling.Paint;

internal sealed class FontFaceHandle(SfntFaces.Face source, Lazy<byte[]?> data, Lazy<byte[]>? cmap) : IFontFaceCandidate
{
    // Blood opens the font for each lookup. Share coverage across sizes.
    private readonly Lazy<ConcurrentDictionary<int, bool>> _coverage = new();
    private readonly Lazy<byte[]>? _cmap = cmap;

    public SfntFaces.Face Source { get; } = source;
    public FontFaceTraits Traits { get; private init; } = source.Traits;
    private UnicodeRangeSet? UnicodeRange { get; init; }
    public FontFaceSettings Settings { get; private init; }
    public byte[]? Data => data.Value;

    public FontFaceHandle WithDescriptors(WebFontFace descriptors) => new(Source, data, _cmap)
    {
        Traits = descriptors.Traits.Resolve(Source.Traits),
        UnicodeRange = descriptors.UnicodeRange,
        Settings = descriptors.Settings,
    };

    // A private face with one table replaced keeps glyph ids and metrics.
    internal FontFaceHandle WithData(byte[] font) => new(Source, new Lazy<byte[]?>(font), _cmap)
    {
        Traits = Traits,
        UnicodeRange = UnicodeRange,
        Settings = Settings,
    };

    public bool Covers(int codePoint) => UnicodeRange is not { } range || range.Contains(codePoint);

    public bool MayContain(int codePoint) => _cmap is null || FontCmapCoverage.MayContain(_cmap.Value, codePoint);

    public bool HasGlyph(int codePoint) => Covers(codePoint) && Data is { } bytes
        && _coverage.Value.GetOrAdd(codePoint, static (cp, font) => BloodFonts.Glyph(font, cp) > 0, bytes);
}
