using Starling.RegExp;

namespace Starling.Js.Runtime.Regex;

/// <summary>The regex backends a build can select between.</summary>
internal enum RegexBackendKind
{
    /// <summary>The Pike VM (<c>Starling.RegExp.CompiledRegex</c>). The source
    /// of truth for JS semantics; opt in with <c>STARLING_REGEX_ENGINE=starling</c>.</summary>
    Starling,

    /// <summary><c>System.Text.RegularExpressions</c> for the translatable
    /// subset, falling back to the Pike VM per pattern. The default — it is
    /// dramatically faster on real regex workloads and the per-pattern fallback
    /// keeps every JS-specific feature (u/v flags, property escapes, dotAll,
    /// non-ASCII ignoreCase) on the Pike VM, so semantics are preserved.</summary>
    DotNet,

    /// <summary>GregsEx ECMAScript profile, interpreted, in a typed session that
    /// grows its backtrack frames on demand. Pike VM fallback per pattern and per failed search.</summary>
    GregsEx,

    /// <summary>GregsEx interpreted in a generic workspace that reserves 4,096 frames up front.</summary>
    GregsExWorkspace,

    /// <summary>GregsEx with automatic acceleration and, on a JIT runtime, compiled kernels.</summary>
    GregsExAuto,
}

/// <summary>
/// Reads <c>STARLING_REGEX_ENGINE</c> once and dispenses the matching regex
/// backend. Mirrors <c>PaintBackendSelector</c>: lazy, and a typo is rejected loudly rather than
/// silently falling back, so a bad value in an Aspire manifest or CI matrix
/// surfaces immediately. Default is <c>"dotnet"</c> (System.Text with a Pike-VM
/// fallback); set <c>STARLING_REGEX_ENGINE=starling</c> to force the pure Pike VM.
/// </summary>
/// <remarks>
/// Unlike the JS-engine seam, this selector lives in <c>Starling.Js</c> next to
/// the compile sites because the .NET arm needs nothing beyond
/// <c>System.Text.RegularExpressions</c> and the Pike VM (already referenced).
/// </remarks>
public static class RegexBackendSelector
{
    private const string EnvVar = "STARLING_REGEX_ENGINE";

    private static readonly Lazy<RegexBackendKind> _selected = new(ReadEnv);

    internal static RegexBackendKind Selected => _selected.Value;

    private static RegexBackendKind ReadEnv() => Parse(Environment.GetEnvironmentVariable(EnvVar));

    internal static RegexBackendKind Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return RegexBackendKind.DotNet;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "starling" => RegexBackendKind.Starling,
            "dotnet" => RegexBackendKind.DotNet,
            "gregsex" => RegexBackendKind.GregsEx,
            "gregsex-workspace" => RegexBackendKind.GregsExWorkspace,
            "gregsex-auto" => RegexBackendKind.GregsExAuto,
            _ => throw new InvalidOperationException(
                $"{EnvVar}='{raw}' is not a recognised regex engine. Allowed values: 'starling', 'dotnet', 'gregsex', 'gregsex-workspace', 'gregsex-auto'."),
        };
    }

    /// <summary>Compile a JS pattern with the process-selected backend. Throws
    /// the same <see cref="RegexSyntaxException"/> the Pike VM would on an
    /// invalid pattern, regardless of backend.</summary>
    public static IRegexMatcher Compile(string pattern, RegexFlags flags)
        => Compile(pattern, flags, Selected);

    /// <summary>Compile with an explicit backend. Exposed so parity tests can
    /// drive both backends in one process without touching the env var (which
    /// the selector reads only once via <see cref="Lazy{T}"/>).</summary>
    internal static IRegexMatcher Compile(string pattern, RegexFlags flags, RegexBackendKind kind)
    {
        // The Pike VM form is always compiled first: it is the source of truth
        // for CaptureCount, NamedCaptures, AND the JS SyntaxError early errors.
        // A throw here must surface identically for every backend.
        var pikeForm = CompiledRegex.Compile(pattern, flags);

        return kind switch
        {
            RegexBackendKind.Starling => new StarlingRegexMatcher(pikeForm),
            RegexBackendKind.DotNet => DotNetRegexMatcher.TryCreate(pikeForm)
                ?? (IRegexMatcher)new StarlingRegexMatcher(pikeForm),
            RegexBackendKind.GregsEx => GregsExRegexMatcher.TryCreate(pikeForm, GregsEx.RegexExecutionMode.Interpreted, typed: true)
                ?? new StarlingRegexMatcher(pikeForm),
            RegexBackendKind.GregsExWorkspace => GregsExRegexMatcher.TryCreate(pikeForm, GregsEx.RegexExecutionMode.Interpreted, typed: false)
                ?? new StarlingRegexMatcher(pikeForm),
            RegexBackendKind.GregsExAuto => GregsExRegexMatcher.TryCreate(pikeForm, GregsEx.RegexExecutionMode.Auto, typed: false)
                ?? new StarlingRegexMatcher(pikeForm),
            _ => throw new InvalidOperationException($"Unhandled regex engine: {kind}."),
        };
    }
}
