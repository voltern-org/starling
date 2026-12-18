// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Dom;

/// <summary>The type HTML "prepare the script element" gives a <c>script</c> element.</summary>
public enum ScriptElementKind
{
    /// <summary>The element is a data block or of a type Starling does not run. It never executes.</summary>
    None = 0,
    Classic,
    Module,
    ImportMap,
}

/// <summary>HTML §4.12.1.1 "prepare the script element": the attribute rules that decide whether and how a
/// <c>script</c> element runs.</summary>
public static class ScriptElementType
{
    private const string AsciiWhitespace = " \t\n\f\r";

    // MIME Sniffing "JavaScript MIME type essence match".
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> JavaScriptEssences = new[]
    {
        "application/ecmascript", "application/javascript", "application/x-ecmascript", "application/x-javascript",
        "text/ecmascript", "text/javascript", "text/javascript1.0", "text/javascript1.1", "text/javascript1.2",
        "text/javascript1.3", "text/javascript1.4", "text/javascript1.5", "text/jscript", "text/livescript",
        "text/x-ecmascript", "text/x-javascript",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Null for inline scripts. SVG 2 gives href precedence over xlink:href.</summary>
    public static string? SourceAttribute(Element script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return script.Namespace == Svg.SvgElement.SvgNamespace
            ? script.GetAttributeNS(null, "href") ?? script.GetAttributeNS(Svg.SvgAnimatedString.XLinkNamespace, "href")
            : script.GetAttributeNS(null, "src");
    }

    /// <summary>The element's type from its <c>type</c> and <c>language</c> attributes (steps 10 to 15).</summary>
    public static ScriptElementKind KindOf(Element script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (script is not { LocalName: "script", Namespace: Element.HtmlNamespace or Svg.SvgElement.SvgNamespace })
        {
            return ScriptElementKind.None;
        }

        var type = script.GetAttribute("type");
        if (type is null)
        {
            var language = script.GetAttribute("language");
            if (string.IsNullOrEmpty(language))
            {
                return ScriptElementKind.Classic;
            }

            // The type string is "text/" followed by the language, unstripped.
            return IsTextJavaScript(language) ? ScriptElementKind.Classic : ScriptElementKind.None;
        }

        if (type.Length == 0)
        {
            return ScriptElementKind.Classic;
        }

        var typeString = type.AsSpan().Trim(AsciiWhitespace.AsSpan());
        if (JavaScriptEssences.Contains(typeString))
        {
            return ScriptElementKind.Classic;
        }

        if (typeString.Equals("module", StringComparison.OrdinalIgnoreCase))
        {
            return ScriptElementKind.Module;
        }

        return typeString.Equals("importmap", StringComparison.OrdinalIgnoreCase)
            ? ScriptElementKind.ImportMap
            : ScriptElementKind.None;
    }

    /// <summary>True when a prepared script of <paramref name="kind"/> stops after it is marked started: a classic
    /// script with <c>nomodule</c> (step 21), or one whose <c>event</c> and <c>for</c> attributes name anything
    /// but the window's <c>onload</c> (step 24).</summary>
    public static bool StopsAfterStart(Element script, ScriptElementKind kind)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (kind != ScriptElementKind.Classic)
        {
            return false;
        }

        if (script.HasAttribute("nomodule"))
        {
            return true;
        }

        if (script.GetAttribute("event") is not { } eventValue || script.GetAttribute("for") is not { } forValue)
        {
            return false;
        }

        if (!forValue.AsSpan().Trim(AsciiWhitespace.AsSpan()).Equals("window", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var trimmedEvent = eventValue.AsSpan().Trim(AsciiWhitespace.AsSpan());
        return !trimmedEvent.Equals("onload", StringComparison.OrdinalIgnoreCase)
            && !trimmedEvent.Equals("onload()", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextJavaScript(ReadOnlySpan<char> language)
    {
        Span<char> typeString = stackalloc char[64];
        if (language.Length > typeString.Length - 5)
        {
            return false;
        }

        "text/".CopyTo(typeString);
        language.CopyTo(typeString[5..]);
        return JavaScriptEssences.Contains(typeString[..(5 + language.Length)]);
    }
}
