// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Media;

/// <summary>
/// The media content types the engine decodes. HTML <c>canPlayType</c>, Media Capabilities and Encrypted Media
/// Extensions read this one table.
/// </summary>
public static class MediaFormats
{
    // Each container MIME type maps to the RFC 6381 codecs strings it decodes. WAVE codec strings are
    // the WAVE format tags of RFC 2361: 1 is integer PCM and 3 is IEEE float. MPEG audio uses "mp3", the codecs
    // string browsers accept for audio/mpeg.
    private static readonly Dictionary<string, string[]> Decodable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/wav"] = ["1", "3"],
        ["audio/wave"] = ["1", "3"],
        ["audio/x-wav"] = ["1", "3"],
        ["audio/vnd.wave"] = ["1", "3"],
        ["audio/mpeg"] = ["mp3"],
        ["audio/mp3"] = ["mp3"],

        // AVI with Motion JPEG video. No RFC 6381 codecs string names Motion JPEG, so any codecs parameter fails.
        ["video/avi"] = [],
        ["video/msvideo"] = [],
        ["video/x-msvideo"] = [],
    };

    /// <summary>
    /// WHATWG HTML <c>canPlayType</c>: "probably" when every codec in the <c>codecs</c> parameter decodes,
    /// "maybe" for a decodable container without a <c>codecs</c> parameter, and the empty string otherwise.
    /// </summary>
    public static string CanPlayType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var semicolon = type.IndexOf(';');
        var essence = (semicolon < 0 ? type : type[..semicolon]).Trim();
        if (!Decodable.TryGetValue(essence, out var codecs))
        {
            return "";
        }

        if (semicolon < 0 || CodecsParameter(type.AsSpan(semicolon + 1)) is not { } list)
        {
            return "maybe";
        }

        foreach (var codec in list.Split(',', StringSplitOptions.TrimEntries))
        {
            if (Array.IndexOf(codecs, codec) < 0)
            {
                return "";
            }
        }

        return "probably";
    }

    // The value of the codecs parameter, unquoted, or null when it is absent.
    private static string? CodecsParameter(ReadOnlySpan<char> parameters)
    {
        foreach (var range in parameters.Split(';'))
        {
            var parameter = parameters[range].Trim();
            var equals = parameter.IndexOf('=');
            if (equals < 0 || !parameter[..equals].Trim().Equals("codecs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = parameter[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            return value.ToString();
        }

        return null;
    }
}
