// SPDX-License-Identifier: Apache-2.0
using SixLabors.Fonts;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Layout.Text;

namespace Starling.Paint;

/// <summary>
/// One font face the matcher can pick, with the traits it is matched by and
/// the code points it may draw. The face is loaded into a SixLabors family
/// of its own on first use, so faces that share a family and a
/// Regular/Bold/Italic style in their <c>name</c> tables stay distinct.
/// </summary>
internal sealed class FontFaceHandle : IFontFaceCandidate
{
    private readonly Lazy<LoadedFamily?> _family;

    private FontFaceHandle(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, Func<FontFamily?> load, FontFaceSettings settings = default)
    {
        Traits = traits;
        UnicodeRange = unicodeRange;
        Defaults = settings == default ? null : new FontFaceDefaults(settings);
        _family = new Lazy<LoadedFamily?>(() => Load(load), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public FontFaceTraits Traits { get; }

    internal FontFaceDefaults? Defaults { get; }

    /// <summary>The code points the face may draw; null covers all.</summary>
    public UnicodeRangeSet? UnicodeRange { get; }

    /// <summary>A face held as decoded font bytes.</summary>
    public static FontFaceHandle FromBytes(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, byte[] bytes) =>
        new(traits, unicodeRange, () =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new FontCollection().Add(stream);
        });

    /// <summary>A family whose font data the registry already decoded.</summary>
    public static FontFaceHandle FromFamily(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, FontFamily family, FontFaceSettings settings = default) =>
        new(traits, unicodeRange, () => family, settings);

    /// <summary>A single-face font file.</summary>
    public static FontFaceHandle FromFile(FontFaceTraits traits, UnicodeRangeSet? unicodeRange, string path, FontFaceSettings settings = default) =>
        new(traits, unicodeRange, () => new FontCollection().Add(path), settings);

    /// <summary>Face <paramref name="index"/> of a font collection file.</summary>
    public static FontFaceHandle FromCollectionFile(FontFaceTraits traits, string path, int index) =>
        new(traits, unicodeRange: null, () =>
        {
            using var file = File.OpenRead(path);
            if (SfntFaces.ExtractCollectionFace(file, index) is not { } face)
            {
                return null;
            }

            using var stream = new MemoryStream(face, writable: false);
            return new FontCollection().Add(stream);
        });

    /// <summary>True when <paramref name="codePoint"/> is in the face's
    /// <c>unicode-range</c>.</summary>
    public bool Covers(int codePoint) => UnicodeRange is not { } range || range.Contains(codePoint);

    /// <summary>The face's family and the Regular/Bold/Italic style its own
    /// tables give, or false when the face cannot be read.</summary>
    public bool TryGetFamily(out FontFamily family, out FontStyle ownStyle)
    {
        if (_family.Value is { } loaded)
        {
            family = loaded.Family;
            ownStyle = loaded.Style;
            return true;
        }

        family = default;
        ownStyle = FontStyle.Regular;
        return false;
    }

    private sealed record LoadedFamily(FontFamily Family, FontStyle Style);

    private static LoadedFamily? Load(Func<FontFamily?> load)
    {
        try
        {
            if (load() is not { } family)
            {
                return null;
            }

            var styles = family.GetAvailableStyles().Span;
            return styles.Length > 0 && LoadableFontFaces.CanLoad(family, styles[0]) ? new LoadedFamily(family, styles[0]) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
