// SPDX-License-Identifier: Apache-2.0

namespace Starling.RegExp;

/// <summary>The in-memory regex object the runtime holds — the result of
/// parsing+compiling a pattern + flags.</summary>
public sealed class CompiledRegex
{
    public string Source { get; }
    public RegexFlags Flags { get; }
    public RegexProgram Program { get; }
    public int CaptureCount => Program.CaptureCount;
    public System.Collections.Generic.IReadOnlyDictionary<string, int> NamedCaptures => Program.NamedCaptures;
    public System.Collections.Generic.IReadOnlyList<string?> GroupNames => Program.GroupNames;

    /// <summary>True when the pattern has a modifier group <c>(?ims-ims:…)</c>.</summary>
    public bool HasModifiers { get; }

    private readonly RegexPikeVm _vm;

    public CompiledRegex(string source, RegexFlags flags, RegexProgram program, bool hasModifiers)
    {
        HasModifiers = hasModifiers;
        Source = source;
        Flags = flags;
        Program = program;
        _vm = new RegexPikeVm(program, flags);
    }

    /// <summary>Safe to call from several threads: one compiled regex can serve
    /// agents on different threads, and the VM reuses its scratch buffers.</summary>
    public RegexMatch? Exec(string input, int start)
    {
        lock (_vm)
        {
            return _vm.Exec(input, start);
        }
    }

    /// <summary>Exec that writes capture pairs to <paramref name="captures"/>
    /// instead of allocating a match. See <see cref="RegexPikeVm.ExecSpans"/>.
    /// Thread safety matches <see cref="Exec(string, int)"/>.</summary>
    public bool ExecSpans(string input, int start, Span<int> captures)
    {
        lock (_vm)
        {
            return _vm.ExecSpans(input, start, captures);
        }
    }

    /// <summary>Appends the (start, end) pair of each successive match to
    /// <paramref name="bounds"/>, as a global JS scan finds them. Each search starts
    /// at the previous match end, or one code unit later after an empty match
    /// (one code point when <paramref name="fullUnicode"/> and a surrogate pair
    /// follows). The scan stops at the first failed search. It takes the lock
    /// once, not once per match. Pairs appended before an exception remain.</summary>
    public void ExecAll(string input, int start, bool fullUnicode, List<int> bounds)
    {
        lock (_vm)
        {
            _vm.ExecAll(input, start, fullUnicode, bounds);
        }
    }

    /// <summary>Exec with a budget of matcher steps. Thread safety matches <see cref="Exec(string, int)"/>.</summary>
    /// <exception cref="RegexStepLimitException">The budget ran out before a result.</exception>
    public RegexMatch? Exec(string input, int start, long maxSteps)
    {
        lock (_vm)
        {
            return _vm.Exec(input, start, maxSteps);
        }
    }

    /// <summary>Parse + compile + wrap. Throws <see cref="RegexSyntaxException"/>
    /// on invalid pattern.</summary>
    public static CompiledRegex Compile(string pattern, RegexFlags flags)
    {
        var parser = new RegexParser(pattern, flags);
        var ast = parser.Parse();
        var compiler = new RegexCompiler(flags, parser.CaptureCount, parser.NamedCaptures, parser.GroupNames);
        var program = compiler.Compile(ast);
        return new CompiledRegex(pattern, flags, program, parser.HasModifiers);
    }
}
