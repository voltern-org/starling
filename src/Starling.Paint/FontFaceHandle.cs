// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontFace;
using Starling.Css.FontLoading;

namespace Starling.Paint;

internal sealed class FontFaceHandle : IFontFaceCandidate
{
    private readonly Lazy<FontSource?> _source;
    private readonly Lazy<byte[]>? _cmap;
    private readonly UnicodeRangeSet? _range;

    private FontFaceHandle(FontFaceTraits traits, UnicodeRangeSet? range, Func<FontSource> load, Lazy<byte[]>? cmap)
    {
        Traits = traits;
        _range = range;
        _cmap = cmap;
        _source = new Lazy<FontSource?>(() =>
        {
            try
            {
                return load();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return null;
            }
        });
    }

    public FontFaceTraits Traits { get; }
    public FontSource? Source => _source.Value;

    public static FontFaceHandle FromBytes(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, byte[] bytes) =>
        new(traits, unicodeRange, () => FontSource.Decode(bytes), null);

    public static FontFaceHandle FromSource(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, FontSource source) =>
        new(traits, unicodeRange, () => source, null);

    public static FontFaceHandle FromFile(SfntFaces.Description description, string path, int? collectionIndex)
    {
        var cmap = new Lazy<byte[]>(() =>
        {
            try
            {
                using var file = File.OpenRead(path);
                file.Position = description.Cmap.Offset;
                var bytes = new byte[description.Cmap.Length];
                file.ReadExactly(bytes);
                return bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        });
        return new FontFaceHandle(description.Traits, null, () =>
        {
            if (collectionIndex is not { } index)
            {
                return FontSource.Decode(File.ReadAllBytes(path));
            }

            using var file = File.OpenRead(path);
            return FontSource.Decode(SfntFaces.ExtractCollectionFace(file, index) ?? throw new InvalidDataException());
        }, cmap);
    }

    public bool Covers(int codePoint) => _range is null || _range.Contains(codePoint);

    public bool HasGlyph(int codePoint) => Covers(codePoint)
        && (_source.IsValueCreated || _cmap is null || FontCmapCoverage.MayContain(_cmap.Value, codePoint))
        && Source is { } source && source.HasGlyph(codePoint);
}
