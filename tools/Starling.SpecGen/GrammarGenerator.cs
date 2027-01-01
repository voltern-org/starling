// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Starling.Css.Properties;

namespace Starling.SpecGen;

/// <summary>Writes <c>PropertyGrammars.g.cs</c>: the value grammar of every
/// property the registry parses, and of every type those grammars reach.</summary>
public static partial class GrammarGenerator
{
    // When specifications disagree, the one Chrome and Firefox follow.
    private static readonly Dictionary<string, string> PreferredSpec = new(StringComparer.Ordinal)
    {
        ["align-content"] = "css-align",
        ["align-items"] = "css-align",
        ["align-self"] = "css-align",
        ["justify-content"] = "css-align",
        ["box-shadow"] = "css-backgrounds",
        ["fill"] = "SVG",
        ["stroke"] = "SVG",
        ["stroke-width"] = "SVG",
        ["pointer-events"] = "SVG",
        ["inline-size"] = "css-logical",
        ["image-rendering"] = "css-images",
        ["text-decoration"] = "css-text-decor-4",
        ["text-shadow"] = "css-text-decor-4",
        ["text-underline-position"] = "css-text-decor-4",
        ["white-space"] = "css-text-4",
        ["letter-spacing"] = "css-text-4",
        ["word-spacing"] = "css-text-4",
        ["text-justify"] = "css-text-3",
        ["font-size-adjust"] = "css-fonts-5",
        ["animation-duration"] = "css-animations-2",
        ["background-clip"] = "css-backgrounds-4",
        ["text-overflow"] = "css-overflow",
        ["text-decoration-line"] = "css-text-decor-4",
    };

    // Newer levels whose definitions the engine implements in full.
    private static readonly HashSet<string> PreferredLevels = new(StringComparer.Ordinal)
    {
        "css-images-4",
    };

    // Values from newer specifications that the engine implements, and
    // Chrome and Firefox accept.
    private static readonly Dictionary<string, string> Extensions = new(StringComparer.Ordinal)
    {
        // CSS Sizing 4 §3 and Compatibility §6: stretch, fit-content and the
        // -webkit-fill-available alias of stretch.
        ["width"] = SizeExtensions,
        ["height"] = SizeExtensions,
        ["min-width"] = SizeExtensions,
        ["min-height"] = SizeExtensions,
        ["max-width"] = SizeExtensions,
        ["max-height"] = SizeExtensions,
        // Compatibility §5.1: the legacy flexible box display values.
        ["display"] = "-webkit-box | -webkit-inline-box",
        // CSS Anchor Positioning §4.2 extends only self-alignment.
        ["align-self"] = "<overflow-position>? anchor-center",
        ["justify-self"] = "<overflow-position>? anchor-center",
        ["text-align"] = "-webkit-left | -webkit-right | -webkit-center",
        // CSS Text 3 §6.4 specifies a legacy alias for inter-character.
        ["text-justify"] = "distribute",
        ["ruby-overhang"] = "none",
        // CSS UI 4 §3.4. Inset uses the outline thickness as the offset.
        ["outline-offset"] = "inset",
        // Browsers accept path() in addition to SVG 2 §9.3.2's string syntax.
        ["d"] = "path( <string> )",
    };

    private const string SizeExtensions = "stretch | stretch(<length-percentage [0,∞]>) | fit-content | -webkit-fill-available";

    // Specifications whose definitions extend a property with features the
    // engine does not implement; their grammars must not report support.
    private static readonly HashSet<string> IgnoredSpecs = new(StringComparer.Ordinal)
    {
        "css-borders",
    };

    // Grammars the snapshot lacks, or that Chrome and Firefox narrow.
    private static readonly Dictionary<string, string> Missing = new(StringComparer.Ordinal)
    {
        // CSS Masking 1 Appendix A also accepts the CSS2 space-separated form.
        ["clip"] = "auto | rect( [ auto | <length> ]#{4} | [ auto | <length> ]{4} )",
        ["text-transform"] = "none | [ capitalize | uppercase | lowercase ] || full-width || full-size-kana | math-auto",
        ["text-group-align"] = "none | start | end | left | right | center",
        ["size"] = "<'width'>{1,2}",
        ["min-size"] = "<'min-width'>{1,2}",
        ["max-size"] = "<'max-width'>{1,2}",
        // CSS Text 4 §6.3 limits are non-negative in the current grammar.
        ["hyphenate-limit-chars"] = "[ auto | <integer [0,∞]> ]{1,3}",
        ["hyphenate-limit-lines"] = "no-limit | <integer [0,∞]>",
        // CSS Text 4 §8.5. The size cascades independently of text-spacing.
        ["text-autospace-size"] = "<number [0,∞]>",
        ["view-transition-name"] = "none | auto | match-element | <custom-ident>",
        ["text-spacing"] = "none | auto | <spacing-trim> || [ normal | <autospace> ]",
        // CSS Text Decoration 4 and CSSWG resolutions #8403 and #1198.
        ["text-shadow"] = "none | [ <color>? && [ <length>{2} [ <length [0,∞]> <length [0,∞]>? ]? ] && inset? ]#",
        ["text-decoration-inset"] = "<length-percentage>{1,2} | auto",
        ["text-emphasis-position"] = "auto | [ over | under ] && [ right | left ]?",
        // CSS Inline 3 §6.3: a single keyword assigns both edges when valid.
        ["text-box-edge"] = "auto | [ text | ideographic | ideographic-ink | cap | ex ] [ text | ideographic | ideographic-ink | alphabetic ]? | [ text | ideographic | ideographic-ink | alphabetic ]",
        // CSS Grid 3 renamed flow-tolerance and added explicit lane controls.
        ["fit-tolerance"] = "normal | <length-percentage [0,∞]> | infinite",
        ["grid-lanes"] = "<string> || <'grid-template-columns'> || <'grid-lanes-direction'>",
        ["grid-lanes-direction"] = "normal | [ row | column ] [ fill-reverse || track-reverse ]?",
        ["grid-lanes-pack"] = "normal | dense",
        // CSS Fonts 4 §2.4: font-stretch is the legacy name of font-width.
        ["font-stretch"] = "<'font-width'>",
        ["font-width"] = "normal | <percentage [0,∞]> | ultra-condensed | extra-condensed | condensed | semi-condensed | semi-expanded | expanded | extra-expanded | ultra-expanded",
        // CSS Fonts 4 §2.8.5 also allows oblique-only in the shorthand.
        ["font-synthesis"] = "none | [ weight || [ style | oblique-only ] || small-caps || position ]",
        // CSS Fonts 5 §4.7: the size-adjust descriptor, accepted as a property.
        ["size-adjust"] = "<percentage [0,∞]>",
        // Compatibility §5.4: -webkit-box-orient.
        ["box-orient"] = "horizontal | vertical | inline-axis | block-axis",
        // SVG 2 §13.2.2: stop-color.
        ["stop-color"] = "<color>",
        // SVG 2 §13.2.2: stop-opacity.
        ["stop-opacity"] = "<'opacity'>",
        // CSS Gaps 1 §4: the legacy grid gap names alias row-gap and column-gap.
        ["grid-gap"] = "<'row-gap'> <'column-gap'>?",
        ["grid-row-gap"] = "<'row-gap'>",
        ["grid-column-gap"] = "<'column-gap'>",
        // CSS Overflow 3 §3.2: a negative length is invalid.
        ["overflow-clip-margin"] = "<visual-box> || <length [0,∞]>",
        // CSS Scroll Snap 1 §4.1.1: pair snaps both axes to one area.
        ["scroll-snap-type"] = "none | [ x | y | block | inline | both | pair ] [ mandatory | proximity ]?",
        // CSS Box 4 §3.3: the snapshot keeps the withdrawn inline keywords.
        ["margin-trim"] = "none | block | [ block-start || block-end ]",
        // CSS 2.1 §10.8.1, which Chrome and Firefox follow in place of the
        // CSS Inline 3 longhands.
        ["vertical-align"] = "baseline | sub | super | text-top | text-bottom | middle | top | bottom | <length-percentage>",
        // CSS 2.1 §9.9.1, without the CSS 2 `inherit` alternative.
        ["z-index"] = "auto | <integer>",
        // CSS Cascade 5 §3.2: all takes only the CSS-wide keywords.
        ["all"] = "initial | inherit | unset | revert | revert-layer | revert-rule",
        // Compatibility §5.3: -webkit-mask is the mask shorthand.
        ["-webkit-mask"] = "<mask-layer>#",
    };

    // Type definitions missing or incomplete in the snapshot.
    private static readonly Dictionary<string, string> MissingTypes = new(StringComparer.Ordinal)
    {
        ["image"] = "<url> | <image()> | <image-set()> | <cross-fade()> | <element()> | <gradient> | <light-dark()>",
        ["light-dark()"] = "light-dark( [ <image> | none ] , [ <image> | none ] )",
        ["palette-identifier"] = "<dashed-ident>",
        ["palette-mix()"] = "palette-mix( [ <color-interpolation-method> , ]? [ [ normal | light | dark | <palette-identifier> | <palette-mix()> ] && <percentage [0,100]>? ]# )",
        // CSS Animations 2 §4.9. Each component takes a single layer.
        ["single-animation"] = "[ auto | <time [0s,∞]> ] || <easing-function> || <time> || <single-animation-iteration-count> || <single-animation-direction> || <single-animation-fill-mode> || <single-animation-play-state> || [ none | <keyframes-name> ] || <single-animation-timeline>",
        // CSS Grid 3 extends the inside and legacy display types.
        ["display-inside"] = "flow | flow-root | table | flex | grid | grid-lanes | ruby",
        ["display-legacy"] = "inline-block | inline-table | inline-flex | inline-grid | inline-grid-lanes",
        // CSS Transitions 2 §2.6 adds the behavior of discrete transitions.
        ["single-transition"] = "[ none | <single-transition-property> ] || <time> || <easing-function> || <time> || <transition-behavior-value>",
        // CSS Grid 3 §3.1.1 permits intrinsic track sizes inside auto-repeat.
        ["auto-repeat"] = "repeat( [ auto-fill | auto-fit ] , [ <line-names>? <track-size> ]+ <line-names>? )",
        // CSS Box Alignment 3 §4.1 keeps the flex-* names as legacy aliases.
        ["content-position"] = "center | start | end | flex-start | flex-end | flow-start | flow-end",
        ["self-position"] = "center | start | end | self-start | self-end | flex-start | flex-end | flow-start | flow-end",
        // CSS Counter Styles 3 §3: any <custom-ident> but none.
        ["counter-style-name"] = "<custom-ident>",
        // CSS Lists 3 §4.1: any <custom-ident> but none.
        ["counter-name"] = "<custom-ident>",
        // CSS UI 4 §3.2: <line-style> without hidden.
        ["outline-line-style"] = "none | dotted | dashed | solid | double | groove | ridge | inset | outset",
        // CSS Fonts 4 §4.3, defined in prose.
        ["font-src-list"] = "[ <url> [ format( <font-format> ) ]? [ tech( <font-tech># ) ]? | local( <family-name> ) ]#",
        // CSS Fonts 4 §2.1.
        ["family-name"] = "<string> | <custom-ident>+",
        // CSS Paged Media 3 §7.1, defined in a table.
        ["page-size"] = "a5 | a4 | a3 | b5 | b4 | jis-b5 | jis-b4 | letter | legal | ledger",
        // Scroll-driven Animations 1 §4.1.
        ["timeline-range-name"] = "cover | contain | entry | exit | entry-crossing | exit-crossing",
    };

    // The at-rules whose descriptors the CSSOM validates.
    private static readonly string[] DescriptorRules = ["@font-face", "@font-palette-values", "@page"];

    // Descriptor grammars that replace or add to webref's. CSS Fonts 4 §4.4:
    // font-stretch is a legacy alias of font-width.
    private static readonly Dictionary<string, string> DescriptorOverrides = new(StringComparer.Ordinal)
    {
        ["@font-face font-stretch"] = "auto | <'font-width'>{1,2}",
        ["@font-face font-width"] = "auto | <'font-width'>{1,2}",
    };

    // Matched by the engine's own parsers, so their definitions are not emitted.
    private static readonly HashSet<string> NativeTypes = new(StringComparer.Ordinal)
    {
        "number", "integer", "length", "percentage", "angle", "time", "frequency", "resolution", "flex",
        "length-percentage", "angle-percentage", "time-percentage", "frequency-percentage", "dimension", "zero",
        "ident", "custom-ident", "dashed-ident", "string", "url", "declaration-value", "any-value",
        "hex-color", "color", "transform-function", "basic-shape", "unicode-range-token",
    };

    // Types and functions the engine does not implement. Grammars that reach
    // them do not match there.
    private static readonly HashSet<string> Unsupported = new(StringComparer.Ordinal)
    {
        "anchor()", "anchor-size()", "calc-size()", "image-1D", "element()", "running()", "fade()",
        "contrast-color()", "device-cmyk()", "snap-block()", "snap-inline()",
        "content()", "string()", "leader()", "target-counter()", "target-counters()", "target-text()",
        "paint()", "attr()", "env()", "var()", "url-set",
    };

    public static int Run(string cssDir, string output)
    {
        var specs = WebrefLoader.LoadAll(cssDir);
        var properties = Collect(specs, s => s.Doc.Properties?.Where(p => p.Value is not null).Select(p => (p.Name, p.Value!)));
        var types = Collect(specs, s => NestedValues(s.Doc).Where(v => v.Value is not null && v.Value.Trim() != v.Name).Select(v => (Normalize(v.Name), v.Value!)));
        foreach (var (name, value) in MissingTypes)
        {
            types[name] = [("Starling", value)];
        }

        var chosenProperties = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var pending = new Queue<string>(PropertyRegistry.SupportedNames.Where(n => !n.StartsWith("-webkit-", StringComparison.Ordinal) || Missing.ContainsKey(n)));
        while (pending.TryDequeue(out var name))
        {
            if (chosenProperties.ContainsKey(name))
            {
                continue;
            }

            var grammar = Missing.GetValueOrDefault(name) ?? Choose(name, properties.GetValueOrDefault(name));
            if (grammar is null)
            {
                return Fail($"no grammar for property {name}");
            }

            if (Extensions.TryGetValue(name, out var extension))
            {
                grammar = $"{grammar} | {extension}";
            }

            chosenProperties[name] = grammar;
            foreach (Match m in PropertyReference().Matches(grammar))
            {
                pending.Enqueue(m.Groups[1].Value);
            }
        }

        var descriptors = Collect(specs, s => s.Doc.AtRules?
            .Where(r => DescriptorRules.Contains(r.Name))
            .SelectMany(r => (r.Descriptors ?? []).Where(d => d.Value is not null).Select(d => ($"{r.Name} {d.Name}", d.Value!))));
        var chosenDescriptors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, definitions) in descriptors)
        {
            chosenDescriptors[key] = Choose(key, definitions)!;
        }

        foreach (var (key, grammar) in DescriptorOverrides)
        {
            chosenDescriptors[key] = grammar;
        }

        foreach (var grammar in chosenDescriptors.Values)
        {
            foreach (Match m in PropertyReference().Matches(grammar))
            {
                if (!chosenProperties.ContainsKey(m.Groups[1].Value))
                {
                    return Fail($"a descriptor refers to property {m.Groups[1].Value}, which the registry does not parse");
                }
            }
        }

        var chosenTypes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var typeQueue = new Queue<string>(chosenProperties.Values.Concat(chosenDescriptors.Values).SelectMany(TypeReferences));
        while (typeQueue.TryDequeue(out var type))
        {
            if (chosenTypes.ContainsKey(type) || NativeTypes.Contains(type) || Unsupported.Contains(type))
            {
                continue;
            }

            var grammar = Choose(type, types.GetValueOrDefault(type));
            if (grammar is null)
            {
                Console.Error.WriteLine($"warning: no definition for <{type}>; grammars that use it never match");
                continue;
            }

            chosenTypes[type] = grammar;
            foreach (var reference in TypeReferences(grammar))
            {
                typeQueue.Enqueue(reference);
            }

            foreach (Match m in PropertyReference().Matches(grammar))
            {
                if (!chosenProperties.ContainsKey(m.Groups[1].Value))
                {
                    return Fail($"<{type}> refers to property {m.Groups[1].Value}, which the registry does not parse");
                }
            }
        }

        File.WriteAllText(output, Emit(chosenProperties, chosenDescriptors, chosenTypes));
        Console.WriteLine($"wrote {chosenProperties.Count} properties, {chosenDescriptors.Count} descriptors and {chosenTypes.Count} types to {output}");
        return 0;
    }

    private static Dictionary<string, List<(string Spec, string Value)>> Collect(
        IReadOnlyList<(string SpecId, WebrefCss Doc)> specs,
        Func<(string SpecId, WebrefCss Doc), IEnumerable<(string Name, string Value)>?> select)
    {
        var result = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            if (IgnoredSpecs.Contains(spec.SpecId))
            {
                continue;
            }

            foreach (var (name, value) in select(spec) ?? [])
            {
                if (!result.TryGetValue(name, out var list))
                {
                    list = [];
                    result[name] = list;
                }

                list.Add((spec.SpecId, value));
            }
        }

        return result;
    }

    // The preferred specification, else the current level (no level suffix),
    // else the lowest level. CSS 2 only when nothing newer defines it.
    private static string? Choose(string name, List<(string Spec, string Value)>? definitions)
    {
        if (definitions is null || definitions.Count == 0)
        {
            return null;
        }

        if (PreferredSpec.TryGetValue(name, out var preferred))
        {
            foreach (var (spec, value) in definitions)
            {
                if (spec == preferred)
                {
                    return value;
                }
            }
        }

        foreach (var (spec, value) in definitions)
        {
            if (PreferredLevels.Contains(spec))
            {
                return value;
            }
        }

        var modern = definitions.Where(d => d.Spec != "CSS").ToList();
        if (modern.Count == 0)
        {
            return StripInherit(definitions[0].Value);
        }

        var current = modern.Where(d => !LevelSuffix().IsMatch(d.Spec)).ToList();
        if (current.Count > 0)
        {
            return current[0].Value;
        }

        return modern.OrderBy(d => d.Spec, StringComparer.Ordinal).First().Value;
    }

    private static string StripInherit(string value)
    {
        const string suffix = " | inherit";
        return value.EndsWith(suffix, StringComparison.Ordinal) ? value[..^suffix.Length] : value;
    }

    private static IEnumerable<WebrefValueType> NestedValues(WebrefCss doc)
    {
        var roots = (doc.Values ?? [])
            .Concat((doc.Properties ?? []).SelectMany(p => p.Values ?? []))
            .Concat((doc.AtRules ?? []).SelectMany(r => r.Descriptors ?? []).SelectMany(d => d.Values ?? []));
        var stack = new Stack<WebrefValueType>(roots.Reverse());
        while (stack.TryPop(out var value))
        {
            yield return value;
            foreach (var child in (value.Values ?? []).Reverse())
            {
                stack.Push(child);
            }
        }
    }

    private static string Normalize(string name) => name.StartsWith('<') ? name[1..^1] : name;

    private static IEnumerable<string> TypeReferences(string grammar)
    {
        foreach (Match m in TypeReference().Matches(grammar))
        {
            yield return m.Groups[1].Value.Trim();
        }
    }

    private static string Emit(
        SortedDictionary<string, string> properties,
        SortedDictionary<string, string> descriptors,
        SortedDictionary<string, string> types)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// SPDX-License-Identifier: Apache-2.0");
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("// Written by `dotnet run --project tools/Starling.SpecGen -- grammars` from testdata/webref/css.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("using System.Collections.Frozen;");
        sb.AppendLine();
        sb.AppendLine("namespace Starling.Css.Properties;");
        sb.AppendLine();
        sb.AppendLine("internal static class PropertyGrammars");
        sb.AppendLine("{");
        EmitTable(sb, "Properties", properties);
        sb.AppendLine();
        sb.AppendLine("    // Keyed by the at-rule name, a space and the descriptor name.");
        EmitTable(sb, "Descriptors", descriptors);
        sb.AppendLine();
        EmitTable(sb, "Types", types);
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitTable(StringBuilder sb, string name, SortedDictionary<string, string> entries)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"    public static FrozenDictionary<string, string> {name} {{ get; }} = new Dictionary<string, string>(StringComparer.Ordinal)");
        sb.AppendLine("    {");
        foreach (var (key, value) in entries)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"        [{Literal(key)}] = {Literal(value)},");
        }

        sb.AppendLine("    }.ToFrozenDictionary(StringComparer.Ordinal);");
    }

    private static string Literal(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }

    [GeneratedRegex(@"<'([a-z-]+)'>")]
    private static partial Regex PropertyReference();

    [GeneratedRegex(@"<([a-zA-Z0-9-]+(?:\(\))?)(?:\s*\[[^\]]*\])?>")]
    private static partial Regex TypeReference();

    [GeneratedRegex(@"-\d+$")]
    private static partial Regex LevelSuffix();
}
