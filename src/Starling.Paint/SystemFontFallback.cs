// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Globalization;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;
using SixLabors.Fonts.Unicode;

namespace Starling.Paint;

/// <summary>
/// Per-code-point fallback to an installed font. If no native matcher is
/// available, or its chosen face is unreadable, search the installed families.
/// </summary>
internal sealed class SystemFontFallback : IFontFallbackResolver
{
    private static readonly Tag[] s_bitmapTables = [Tag.Parse("sbix"), Tag.Parse("CBDT")];
    private static readonly Tag[] s_colorTables = [Tag.Parse("COLR"), Tag.Parse("SVG ")];

    private readonly IFontFallbackResolver? _system;
    private readonly IReadOnlyList<FontFamily> _installed;
    private readonly ConcurrentDictionary<(int CodePoint, FontStyle Style), FontFamily?> _resolved = new();

    // Families that resolved an earlier code point are tried before the full
    // list, so a run of one script stays in one face and skips the search.
    private readonly Lock _hitsLock = new();
    private FontFamily[] _hits = [];

    public SystemFontFallback(IFontFallbackResolver? system, IReadOnlyList<FontFamily> installed)
    {
        _system = system;
        _installed = installed;
    }

    public bool TryResolve(
        CodePoint codePoint,
        FontFamily requestedFamily,
        FontStyle style,
        CultureInfo? culture,
        out FontFamily family)
    {
        var resolved = _resolved.GetOrAdd(
            (codePoint.Value, style),
            static (_, state) => state.Self.Search(state.CodePoint, state.Requested, state.Style, state.Culture),
            (Self: this, CodePoint: codePoint, Requested: requestedFamily, Style: style, Culture: culture));

        if (resolved is { } found)
        {
            family = found;
            return true;
        }

        family = default;
        return false;
    }

    private FontFamily? Search(CodePoint codePoint, FontFamily requested, FontStyle style, CultureInfo? culture)
    {
        if (_system is not null)
        {
            if (!_system.TryResolve(codePoint, requested, style, culture, out var matched))
            {
                return null;
            }

            switch (Check(matched, codePoint, style, screenByCmap: false))
            {
                case Coverage.Drawable:
                    return Remember(matched);
                case Coverage.BitmapOnly:
                    return null;
            }
        }

        foreach (var hit in Volatile.Read(ref _hits))
        {
            if (Check(hit, codePoint, style, screenByCmap: false) == Coverage.Drawable)
            {
                return hit;
            }
        }

        foreach (var candidate in _installed)
        {
            if (Check(candidate, codePoint, style, screenByCmap: true) == Coverage.Drawable)
            {
                return Remember(candidate);
            }
        }

        return null;
    }

    private FontFamily Remember(FontFamily family)
    {
        lock (_hitsLock)
        {
            foreach (var hit in _hits)
            {
                if (hit.Equals(family))
                {
                    return family;
                }
            }

            _hits = [.. _hits, family];
        }

        return family;
    }

    private static Coverage Check(FontFamily family, CodePoint codePoint, FontStyle requested, bool screenByCmap)
    {
        if (!TryPickStyle(family, requested, out var style) || !family.TryGetMetrics(style, out var metrics))
        {
            return Coverage.Unusable;
        }

        try
        {
            // Only the installed-family scan benefits from ruling out cold faces.
            if ((screenByCmap && !FontCmapCoverage.MayContain(metrics, codePoint.Value)) || !LoadableFontFaces.CanLoad(metrics))
            {
                return Coverage.Unusable;
            }

            var font = family.CreateFont(16f, style);
            if (!font.TryGetGlyphId(codePoint, out _))
            {
                return Coverage.Unusable;
            }

            // SixLabors.Fonts draws outlines and COLR/SVG color glyphs, not
            // embedded bitmaps, so a bitmap-only emoji face draws nothing.
            return HasAnyTable(font.FontMetrics, s_bitmapTables) && !HasAnyTable(font.FontMetrics, s_colorTables)
                ? Coverage.BitmapOnly
                : Coverage.Drawable;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Coverage.Unusable;
        }
    }

    private static bool TryPickStyle(FontFamily family, FontStyle requested, out FontStyle style)
    {
        var styles = family.GetAvailableStyles().Span;
        if (styles.Length == 0)
        {
            style = default;
            return false;
        }

        style = styles.Contains(requested) ? requested : styles[0];
        return true;
    }

    private static bool HasAnyTable(FontMetrics metrics, Tag[] tags)
    {
        foreach (var tag in tags)
        {
            if (metrics.TryGetTableData(tag, out _))
            {
                return true;
            }
        }

        return false;
    }

    private enum Coverage
    {
        Unusable,
        Drawable,
        BitmapOnly,
    }
}
