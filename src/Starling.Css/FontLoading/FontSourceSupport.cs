// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontFace;

namespace Starling.Css.FontLoading;

/// <summary>Which <c>url()</c> sources Starling can load. A source in another
/// format or needing another technology is skipped without a request.</summary>
public static class FontSourceSupport
{
    private const FontSourceTechnologies SupportedTechnologies =
        FontSourceTechnologies.Variations
        | FontSourceTechnologies.FeaturesOpenType
        | FontSourceTechnologies.ColorColrV0
        | FontSourceTechnologies.ColorColrV1
        | FontSourceTechnologies.ColorSvg;

    /// <summary>A coarse filter on what the author declared. The font data
    /// is still validated, so a misleading <c>format()</c> falls through to
    /// the next source.</summary>
    public static bool IsSupported(UrlFontSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var formatSupported = source.Format
            is FontSourceFormat.Unset
            or FontSourceFormat.TrueType
            or FontSourceFormat.OpenType
            or FontSourceFormat.Woff
            or FontSourceFormat.Woff2;
        return formatSupported && (source.Technologies & ~SupportedTechnologies) == 0;
    }
}
