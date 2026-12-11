using Starling.RegExp;

namespace Starling.Js.Runtime.Regex;

/// <summary>
/// The default backend: a thin 1:1 wrapper over the Pike VM's
/// <see cref="CompiledRegex"/>. Forwarding only — zero behavior change. This is
/// also the per-pattern fallback target for the .NET backend.
/// </summary>
public sealed class StarlingRegexMatcher : IRegexMatcher
{
    private readonly CompiledRegex _compiled;

    public StarlingRegexMatcher(CompiledRegex compiled)
    {
        _compiled = compiled;
    }

    /// <summary>The wrapped Pike VM form (the source of truth for capture
    /// metadata and JS early errors).</summary>
    internal CompiledRegex Compiled => _compiled;

    public string Source => _compiled.Source;
    public RegexFlags Flags => _compiled.Flags;
    public int CaptureCount => _compiled.CaptureCount;
    public IReadOnlyDictionary<string, int> NamedCaptures => _compiled.NamedCaptures;
    public IReadOnlyList<string?> GroupNames => _compiled.GroupNames;

    public IRegexMatch? Exec(string input, int start)
    {
        var m = _compiled.Exec(input, start);
        return m is null ? null : new StarlingRegexMatch(m);
    }

    public bool ExecSpans(string input, int start, int[] spanBuffer, out int matchStart, out int matchEnd)
    {
        int slots = (_compiled.CaptureCount + 1) * 2;
        if (!_compiled.ExecSpans(input, start, spanBuffer.AsSpan(0, slots)))
        {
            matchStart = -1;
            matchEnd = -1;
            return false;
        }

        // The wire format marks a non-participating group as (-1, -1).
        for (int si = 0; si < slots; si += 2)
        {
            if (spanBuffer[si] < 0 || spanBuffer[si + 1] < 0)
            {
                spanBuffer[si] = -1;
                spanBuffer[si + 1] = -1;
            }
        }

        matchStart = spanBuffer[0];
        matchEnd = spanBuffer[1];
        return true;
    }

    public void ExecAll(string input, int start, bool fullUnicode, List<int> bounds) =>
        _compiled.ExecAll(input, start, fullUnicode, bounds);

    // The Pike VM has no single-pass replace; the caller's per-match scan over
    // ExecSpans is already allocation-light for this backend (int captures, no
    // per-match .NET Match object).
    public string? TryReplaceLiteral(string input, string literalReplacement, bool global) => null;
}

/// <summary>1:1 wrapper over a Pike VM <see cref="RegexMatch"/>.</summary>
public sealed class StarlingRegexMatch : IRegexMatch
{
    private readonly RegexMatch _match;

    public StarlingRegexMatch(RegexMatch match)
    {
        _match = match;
    }

    public int Start => _match.Start;
    public int End => _match.End;
    public string Input => _match.Input;
    public string? Group(int i) => _match.Group(i);
    public (int Start, int End)? GroupSpan(int i) => _match.GroupSpan(i);
}
