// SPDX-License-Identifier: Apache-2.0

using GregsEx;
using Starling.RegExp;

namespace Starling.Js.Runtime.Regex;

/// <summary>Matcher backed by the GregsEx ECMAScript profile. GregsEx numbers
/// groups left to right like JS, so spans copy across without remapping.</summary>
public sealed class GregsExRegexMatcher : IRegexMatcher
{
    private static long _parseFallbacks;
    private static long _limitFallbacks;
    private static long _otherFallbacks;

    /// <summary>Patterns the Pike VM accepted and GregsEx rejected.</summary>
    public static long ParseFallbacks => Interlocked.Read(ref _parseFallbacks);

    /// <summary>Searches that hit the GregsEx work budget and re-ran on the Pike VM.</summary>
    public static long LimitFallbacks => Interlocked.Read(ref _limitFallbacks);

    /// <summary>Searches that ended in any other non-match status and re-ran on the Pike VM.</summary>
    public static long OtherFallbacks => Interlocked.Read(ref _otherFallbacks);

    private static readonly bool Strict = Environment.GetEnvironmentVariable("STARLING_GREGSEX_STRICT") == "1";

    private readonly RegexPattern _pattern;
    private readonly CompiledRegex _pike;

    // A workspace serves one search at a time; the matcher is shared through the
    // runtime cache, so concurrent callers that lose the race create their own.
    private RegexWorkspace? _idle;

    private GregsExRegexMatcher(RegexPattern pattern, CompiledRegex pike)
    {
        _pattern = pattern;
        _pike = pike;
    }

    public string Source => _pike.Source;
    public RegexFlags Flags => _pike.Flags;
    public int CaptureCount => _pike.CaptureCount;
    public IReadOnlyDictionary<string, int> NamedCaptures => _pike.NamedCaptures;
    public IReadOnlyList<string?> GroupNames => _pike.GroupNames;

    internal static IRegexMatcher? TryCreate(CompiledRegex pike, RegexExecutionMode mode)
    {
        var profile = new EcmaScriptProfile(ToGregsEx(pike.Flags), UnicodeVersion.Unicode17_0);
        var options = new RegexCompileOptions(executionMode: mode);
        if (!RegexPattern.TryParse(pike.Source, profile, out var pattern, out _, options)
            || pattern!.GroupCount != pike.CaptureCount + 1)
        {
            Interlocked.Increment(ref _parseFallbacks);
            return Strict ? throw new InvalidOperationException($"GregsEx rejected /{pike.Source}/") : null;
        }

        return new GregsExRegexMatcher(pattern, pike);
    }

    // g and d only change host behavior, which Starling owns.
    private static EcmaScriptFlags ToGregsEx(RegexFlags flags)
    {
        var result = EcmaScriptFlags.None;
        if ((flags & RegexFlags.IgnoreCase) != 0)
        {
            result |= EcmaScriptFlags.IgnoreCase;
        }

        if ((flags & RegexFlags.Multiline) != 0)
        {
            result |= EcmaScriptFlags.Multiline;
        }

        if ((flags & RegexFlags.DotAll) != 0)
        {
            result |= EcmaScriptFlags.DotAll;
        }

        if ((flags & RegexFlags.Unicode) != 0)
        {
            result |= EcmaScriptFlags.Unicode;
        }

        if ((flags & RegexFlags.UnicodeSets) != 0)
        {
            result |= EcmaScriptFlags.UnicodeSets;
        }

        if ((flags & RegexFlags.Sticky) != 0)
        {
            result |= EcmaScriptFlags.Sticky;
        }

        return result;
    }

    public IRegexMatch? Exec(string input, int start)
    {
        var spans = new int[2 * (CaptureCount + 1)];
        return ExecSpans(input, start, spans, out _, out _) ? new GregsExRegexMatch(input, spans) : null;
    }

    public bool ExecSpans(string input, int start, int[] spanBuffer, out int matchStart, out int matchEnd)
    {
        if (start < 0)
        {
            start = 0;
        }

        if (start > input.Length)
        {
            matchStart = matchEnd = -1;
            return false;
        }

        int groupCount = CaptureCount + 1;
        var workspace = Interlocked.Exchange(ref _idle, null)
            ?? _pattern.CreateWorkspace(new RegexWorkspaceOptions(default, allowGrowth: true));
        RegexSearchStatus status;
        try
        {
            Span<RegexCapture> groups = groupCount <= 16 ? stackalloc RegexCapture[groupCount] : new RegexCapture[groupCount];
            status = workspace.FindCaptures(input, start, groups, out _);
            if (status == RegexSearchStatus.Match)
            {
                for (int i = 0; i < groupCount; i++)
                {
                    var g = groups[i];
                    spanBuffer[2 * i] = g.Participated ? g.Index : -1;
                    spanBuffer[2 * i + 1] = g.Participated ? g.Index + g.Length : -1;
                }

                matchStart = spanBuffer[0];
                matchEnd = spanBuffer[1];
                return true;
            }
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _idle, workspace, null) is not null)
            {
                workspace.Dispose();
            }
        }

        if (status == RegexSearchStatus.NoMatch)
        {
            matchStart = matchEnd = -1;
            return false;
        }

        if (Strict && status != RegexSearchStatus.LimitExceeded)
        {
            throw new InvalidOperationException($"GregsEx {status} on /{Source}/");
        }

        // A budget or capacity failure is not a JS no-match; the Pike VM gives the answer.
        Interlocked.Increment(ref status == RegexSearchStatus.LimitExceeded ? ref _limitFallbacks : ref _otherFallbacks);
        return new StarlingRegexMatcher(_pike).ExecSpans(input, start, spanBuffer, out matchStart, out matchEnd);
    }

    public string? TryReplaceLiteral(string input, string literalReplacement, bool global) => null;
}

/// <summary>A match read from a span buffer of (start, end) pairs.</summary>
public sealed class GregsExRegexMatch : IRegexMatch
{
    private readonly int[] _spans;

    public GregsExRegexMatch(string input, int[] spans)
    {
        Input = input;
        _spans = spans;
    }

    public int Start => _spans[0];
    public int End => _spans[1];
    public string Input { get; }

    public string? Group(int i) => GroupSpan(i) is { } s ? Input[s.Start..s.End] : null;

    public (int Start, int End)? GroupSpan(int i)
        => 2 * i + 1 < _spans.Length && _spans[2 * i] >= 0 ? (_spans[2 * i], _spans[2 * i + 1]) : null;
}
