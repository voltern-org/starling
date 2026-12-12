// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Runtime.CompilerServices;

namespace Starling.RegExp;

/// <summary>
/// Regex matcher with two engines. A Pike VM (Russ Cox, "Regular Expression
/// Matching: the Virtual Machine Approach") runs a pattern without
/// backreferences, lookaround or loop slots in time linear in the input. A
/// backtracking matcher runs the rest.
/// </summary>
public sealed class RegexPikeVm
{
    private readonly RegexProgram _prog;
    private readonly RegexFlags _flags;
    private readonly RegexInst[] _code;
    private readonly bool _unicode;
    private readonly bool _needSlow;
    private readonly int _slotCount;

    // Text that every match starts with; null when no literal leads the pattern.
    private readonly string? _prefix;

    // Code units at which a match can start, when there is no prefix; null
    // when the set is unknown or large, or the pattern can match empty.
    private readonly SearchValues<char>? _startChars;

    // A non-multiline ^ comes before any consuming instruction, so only
    // index 0 can start a match.
    private readonly bool _anchoredStart;

    // Whole programs that can run without scheduling Pike threads.
    private abstract record DirectSearch;
    private readonly DirectSearch? _direct;

    // Short inputs rarely repay the cost of building a search table.
    private const int MinScanLength = 256;

    // Pike VM scratch, reused by each Exec. Callers serialize Exec calls.
    private ThreadList? _curr;
    private ThreadList? _next;
    private int[] _work = [];
    private int[] _best = [];
    private long[] _visitGen = [];
    private long _genCounter;
    private long _gen;

    // Closure walk stack: (-1 - pc) to explore a branch, or (slot, old value)
    // to restore a capture written on the way down.
    private int[] _stack = [];

    // Backtracking scratch: choice points as (pos, pc, trail mark), and the
    // trail of (slot, old value) writes that a resumed choice point undoes.
    private int[] _choices = [];
    private int _choiceCount;
    private int[] _trail = [];
    private int _trailCount;
    private int[] _slowSlots = [];
    private int[]?[] _subSlots = [];
    private int _lookDepth;

    // Instructions the backtracking matcher may still run in the current Exec. Only a bounded
    // Exec lowers it; an unbounded one never reaches zero.
    private long _stepsLeft = long.MaxValue;

    public RegexPikeVm(RegexProgram program, RegexFlags flags)
    {
        _prog = program;
        _flags = flags;
        _code = program.CodeArray;
        _unicode = (flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0;
        _needSlow = HasBackrefOrLookaround(_code) || program.LoopCount > 0 || program.RepeatArray.Length > 0;
        _slotCount = (program.CaptureCount + 1) * 2;
        (_prefix, _anchoredStart) = AnalyzeStart(_code);
        if (!_needSlow)
        {
            if (program.KlassArray.Length == 0)
            {
                _direct = LiteralSet.TryCreate(_code);
            }
            else
            {
                _direct = ClassRun.TryCreate(program, _anchoredStart);
                if (_direct is null && !_unicode && _prefix is null)
                {
                    _direct = _anchoredStart ? DelimitedRuns.TryCreate(program) : FixedSequence.TryCreate(_code);
                }
            }
        }

        if (_prefix is null && !_anchoredStart && _direct is null or LiteralSet { Alts.Length: > 1 })
        {
            _startChars = AnalyzeStartChars(program, _unicode);
        }
    }

    /// <summary>Exec with a budget of matcher steps, for patterns that untrusted input
    /// controls. The linear Pike matcher spends none of it.</summary>
    /// <exception cref="RegexStepLimitException">The backtracking matcher ran
    /// <paramref name="maxSteps"/> instructions without a result.</exception>
    public RegexMatch? Exec(string input, int start, long maxSteps)
    {
        _stepsLeft = maxSteps;
        try
        {
            return Exec(input, start);
        }
        finally
        {
            _stepsLeft = long.MaxValue;
        }
    }

    /// <summary>Run the program starting at <paramref name="start"/> against
    /// <paramref name="input"/>. Returns null if no match is found at or after
    /// the start position (or only at the exact start position when
    /// <c>sticky</c> is set).</summary>
    public RegexMatch? Exec(string input, int start) =>
        Search(input, start) is { } slots ? MakeMatch(input, slots) : null;

    /// <summary><see cref="Exec(string, int)"/> without a match object. On a
    /// match, writes the (start, end) capture pairs to the first
    /// 2 × (CaptureCount + 1) elements of <paramref name="captures"/>, with -1
    /// for a group that did not participate. On failure, leaves
    /// <paramref name="captures"/> unchanged.</summary>
    /// <exception cref="ArgumentException"><paramref name="captures"/> is shorter
    /// than 2 × (CaptureCount + 1).</exception>
    public bool ExecSpans(string input, int start, Span<int> captures)
    {
        if (captures.Length < _slotCount)
        {
            throw new ArgumentException("The buffer cannot hold every capture.", nameof(captures));
        }

        if (Search(input, start) is not { } slots)
        {
            return false;
        }

        slots.AsSpan(0, _slotCount).CopyTo(captures);
        return true;
    }

    /// <summary>See <see cref="CompiledRegex.ExecAll"/>.</summary>
    public void ExecAll(string input, int start, bool fullUnicode, List<int> bounds)
    {
        while (start <= input.Length && Search(input, start) is { } slots)
        {
            int matchStart = slots[0], matchEnd = slots[1];
            bounds.Add(matchStart);
            bounds.Add(matchEnd);
            start = matchEnd;
            if (matchStart == matchEnd)
            {
                start += fullUnicode && start + 1 < input.Length
                    && char.IsHighSurrogate(input[start]) && char.IsLowSurrogate(input[start + 1]) ? 2 : 1;
            }
        }
    }

    /// <summary>The slots of the match at or after <paramref name="start"/>,
    /// or null. The array is VM scratch that the next search overwrites.</summary>
    private int[]? Search(string input, int start)
    {
        if (start > input.Length)
        {
            return null;
        }

        bool sticky = (_flags & RegexFlags.Sticky) != 0;
        if (_anchoredStart)
        {
            if (start != 0)
            {
                return null;
            }

            sticky = true;
        }

        if (_needSlow)
        {
            return ExecBacktrack(input, start, sticky);
        }

        switch (_direct)
        {
            case LiteralSet set:
                return ExecLiteralSet(input, start, sticky, set);
            case ClassRun run:
                return ExecClassRun(input, start, sticky, run);
            case DelimitedRuns runs:
                return ExecDelimitedRuns(input, runs);
            case FixedSequence sequence:
                return ExecFixedSequence(input, start, sticky, sequence);
        }

        // Most matches start where the search does. An attempt anchored there
        // runs no threads for later starts; when it fails, one seeded pass
        // covers the rest of the input.
        if (CanStartAt(input, start))
        {
            var slots = ExecPike(input, start, sticky: true);
            if (slots is not null || sticky)
            {
                return slots;
            }
        }
        else if (sticky)
        {
            return null;
        }

        if (start >= input.Length)
        {
            return null;
        }

        return ExecPike(input, AdvanceInputIndex(input, start), sticky: false);
    }

    /// <summary>The literal that leads every match, and whether a
    /// non-multiline ^ anchors the pattern. Captures that open or close
    /// before the first consuming instruction do not change either.</summary>
    private static (string? Prefix, bool Anchored) AnalyzeStart(RegexInst[] code)
    {
        var pc = 0;
        while (pc < code.Length && code[pc].Op is RegexOp.SaveStart or RegexOp.SaveEnd)
        {
            pc++;
        }

        if (pc < code.Length && code[pc].Op == RegexOp.AssertStart && code[pc].Arg1 == 0)
        {
            return (null, true);
        }

        // A BMP non-surrogate Char matches exactly the code unit it names, in
        // u/v mode too, so an ordinal search finds every candidate start.
        var first = pc;
        while (pc < code.Length && code[pc].Op == RegexOp.Char
            && code[pc].Arg1 <= 0xFFFF && !char.IsSurrogate((char)code[pc].Arg1))
        {
            pc++;
        }

        if (pc == first)
        {
            return (null, false);
        }

        return (string.Create(pc - first, (code, first), static (dest, s) =>
        {
            for (var i = 0; i < dest.Length; i++)
            {
                dest[i] = (char)s.code[s.first + i].Arg1;
            }
        }), false);
    }

    /// <summary>The code units at which a match can start: the first code unit of every
    /// consuming instruction reachable from the start without consuming input. Assertions and
    /// lookarounds consume nothing, so skipping them only widens the set. Returns null for a
    /// class, a wildcard, a backreference, a loop instruction, an empty match or a large set.</summary>
    private static SearchValues<char>? AnalyzeStartChars(RegexProgram program, bool unicode)
    {
        const int MaxChars = 64;
        var code = program.CodeArray;
        var seen = new bool[code.Length];
        var chars = new HashSet<char>();
        var pending = new Stack<int>();
        pending.Push(0);
        while (pending.Count > 0)
        {
            var pc = pending.Pop();
            if (pc >= code.Length || seen[pc])
            {
                continue;
            }

            seen[pc] = true;
            var ins = code[pc];
            switch (ins.Op)
            {
                case RegexOp.Jmp:
                    pending.Push(ins.Arg1);
                    break;
                case RegexOp.Split:
                    pending.Push(ins.Arg1);
                    pending.Push(ins.Arg2);
                    break;
                case RegexOp.SaveStart or RegexOp.SaveEnd or RegexOp.ResetCaptures
                    or RegexOp.AssertStart or RegexOp.AssertEnd
                    or RegexOp.AssertWordBoundary or RegexOp.AssertNonWordBoundary
                    or RegexOp.Lookaround:
                    pending.Push(pc + 1);
                    break;
                case RegexOp.Char:
                    AddFirstUnit(chars, ins.Arg1);
                    break;
                case RegexOp.CharIgnoreCase:
                    AddFirstUnit(chars, ins.Arg1);
                    foreach (var cp in RegexCanonicalize.Equivalents(ins.Arg1, unicode))
                    {
                        AddFirstUnit(chars, cp);
                    }

                    break;
                default:
                    // Match (an empty match), classes, wildcards, backreferences and loops.
                    return null;
            }

            if (chars.Count > MaxChars)
            {
                return null;
            }
        }

        // Under u/v a search must not start inside a surrogate pair. A candidate that is
        // not a low surrogate cannot be the second half of a pair.
        if (chars.Count == 0 || (unicode && chars.Any(char.IsLowSurrogate)))
        {
            return null;
        }

        return SearchValues.Create([.. chars]);
    }

    private static void AddFirstUnit(HashSet<char> chars, int cp) =>
        chars.Add(cp <= 0xFFFF ? (char)cp : char.ConvertFromUtf32(cp)[0]);

    /// <summary>False when no match can start at <paramref name="pos"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanStartAt(ReadOnlySpan<char> input, int pos)
    {
        if (_prefix is not null)
        {
            return input[pos..].StartsWith(_prefix.AsSpan());
        }

        return _startChars is null || (pos < input.Length && _startChars.Contains(input[pos]));
    }

    /// <summary>The first index at or after <paramref name="pos"/> where a match can
    /// start, or -1.</summary>
    private int NextCandidate(ReadOnlySpan<char> input, int pos)
    {
        int skip;
        if (_prefix is not null)
        {
            skip = input[pos..].IndexOf(_prefix.AsSpan());
        }
        else if (_startChars is not null)
        {
            skip = input[pos..].IndexOfAny(_startChars);
        }
        else
        {
            return pos;
        }

        return skip < 0 ? -1 : pos + skip;
    }

    private int AdvanceInputIndex(string input, int index)
    {
        if (!_unicode
            || index + 1 >= input.Length
            || !char.IsHighSurrogate(input[index])
            || !char.IsLowSurrogate(input[index + 1]))
        {
            return index + 1;
        }

        return index + 2;
    }

    private int CodePointAt(ReadOnlySpan<char> input, int pos, out int charLen)
    {
        if ((uint)pos >= (uint)input.Length)
        {
            charLen = 0;
            return -1;
        }

        int cp = input[pos];
        charLen = 1;
        if (_unicode
            && char.IsHighSurrogate((char)cp)
            && pos + 1 < input.Length
            && char.IsLowSurrogate(input[pos + 1]))
        {
            cp = char.ConvertToUtf32((char)cp, input[pos + 1]);
            charLen = 2;
        }

        return cp;
    }

    /// <summary>Code point at pos (dir=1) or ending at pos (dir=-1), pairing
    /// surrogates under u/v. Returns -1 at the input edge.</summary>
    private int CodePointDirectional(ReadOnlySpan<char> input, int pos, int dir, out int charLen)
    {
        if (dir > 0)
        {
            return CodePointAt(input, pos, out charLen);
        }

        if (pos <= 0)
        {
            charLen = 0;
            return -1;
        }

        int cp = input[pos - 1];
        charLen = 1;
        if (_unicode
            && char.IsLowSurrogate(input[pos - 1])
            && pos - 2 >= 0
            && char.IsHighSurrogate(input[pos - 2]))
        {
            cp = char.ConvertToUtf32(input[pos - 2], input[pos - 1]);
            charLen = 2;
        }

        return cp;
    }

    private static bool IsGreedyClassRun(RegexInst[] code, int head) =>
        code[head].Op == RegexOp.CharClass
        && code[head + 1] == new RegexInst(RegexOp.Split, head + 2, head + 4)
        && code[head + 2].Op == RegexOp.CharClass
        && code[head + 3] == new RegexInst(RegexOp.Jmp, head + 1, 0);

    // H T* and ^H T*$, where H and T each consume one code point. With no
    // suffix to satisfy, the first head and longest tail always win. Only an
    // anchored start permits an end check without rescanning a failed tail.
    private sealed record ClassRun(RegexCharClass Head, RegexCharClass Tail, bool RequireEnd) : DirectSearch
    {
        public SearchValues<char>? TailScan { get; set; }

        public static ClassRun? TryCreate(RegexProgram program, bool anchored)
        {
            var code = program.CodeArray;
            var head = anchored ? 2 : 1;
            if (program.CaptureCount != 0 || code.Length != (anchored ? 9 : 7)
                || code[0] is not { Op: RegexOp.SaveStart, Arg1: 0 }
                || !IsGreedyClassRun(code, head)
                || (anchored && code[^3] is not { Op: RegexOp.AssertEnd, Arg1: 0 })
                || code[^2] is not { Op: RegexOp.SaveEnd, Arg1: 0 }
                || code[^1].Op != RegexOp.Match)
            {
                return null;
            }

            return new(program.KlassArray[code[head].Arg1], program.KlassArray[code[head + 2].Arg1], anchored);
        }
    }

    private int[]? ExecClassRun(ReadOnlySpan<char> input, int start, bool sticky, ClassRun run)
    {
        while (start < input.Length)
        {
            int cp = CodePointAt(input, start, out int width);
            if (!run.Head.Contains(cp, _unicode))
            {
                if (sticky)
                {
                    return null;
                }

                start += width;
                continue;
            }

            int end = start + width;
            if (input.Length - end >= MinScanLength && (run.TailScan ??= run.Tail.CreateAsciiSearch()) is { } scan)
            {
                int stop = input[end..].IndexOfAnyExcept(scan);
                end = stop < 0 ? input.Length : end + stop;
            }
            else
            {
                while (end < input.Length && run.Tail.Contains(CodePointAt(input, end, out width), _unicode))
                {
                    end += width;
                }
            }

            if (run.RequireEnd && end != input.Length)
            {
                return null;
            }

            return WholeMatch(start, end);
        }

        return null;
    }

    private int[] WholeMatch(int start, int end)
    {
        if (_work.Length == 0)
        {
            _work = new int[2];
        }

        _work[0] = start;
        _work[1] = end;
        return _work;
    }

    // ^A+:B+...$ with single-code-unit separators. Each run must stop at
    // its separator, except that the final separator may also be in the run.
    private sealed record DelimitedRuns(RegexCharClass[] Classes, char[] Separators) : DirectSearch
    {
        public static DelimitedRuns? TryCreate(RegexProgram program)
        {
            var code = program.CodeArray;
            if (program.CaptureCount != 0 || code.Length < 14 || (code.Length - 4) % 5 != 0
                || code[0] is not { Op: RegexOp.SaveStart, Arg1: 0 }
                || code[^3] is not { Op: RegexOp.AssertEnd, Arg1: 0 }
                || code[^2] is not { Op: RegexOp.SaveEnd, Arg1: 0 }
                || code[^1].Op != RegexOp.Match)
            {
                return null;
            }

            int count = (code.Length - 4) / 5;
            var classes = new RegexCharClass[count];
            var separators = new char[count - 1];
            for (int i = 0; i < count; i++)
            {
                int head = 2 + 5 * i;
                if (!IsGreedyClassRun(code, head)
                    || program.KlassArray[code[head].Arg1] != program.KlassArray[code[head + 2].Arg1])
                {
                    return null;
                }

                classes[i] = program.KlassArray[code[head].Arg1];
                if (i < separators.Length)
                {
                    var separator = code[head + 4];
                    if (separator.Op != RegexOp.Char || (i < count - 2 && classes[i].Contains(separator.Arg1, false)))
                    {
                        return null;
                    }

                    separators[i] = (char)separator.Arg1;
                }
            }

            return new(classes, separators);
        }
    }

    private int[]? ExecDelimitedRuns(ReadOnlySpan<char> input, DelimitedRuns runs)
    {
        int pos = 0;
        for (int i = 0; ; i++)
        {
            var klass = runs.Classes[i];
            int start = pos;
            while (pos < input.Length && klass.Contains(input[pos], false))
            {
                pos++;
            }

            if (pos == start)
            {
                return null;
            }

            if (i == runs.Separators.Length)
            {
                return pos == input.Length ? WholeMatch(0, pos) : null;
            }

            char separator = runs.Separators[i];
            if (pos == input.Length || input[pos] != separator)
            {
                // Leave at least one character on each side. If the last run
                // fails here, an earlier split would include the same failure.
                int limit = Math.Min(pos, input.Length - 1);
                if (i != runs.Separators.Length - 1 || limit <= start + 1)
                {
                    return null;
                }

                int split = input[(start + 1)..limit].LastIndexOf(separator);
                if (split < 0)
                {
                    return null;
                }

                pos = start + 1 + split;
            }

            pos++;
        }
    }

    // Outside u/v, every Char and CharClass consumes one code unit. A literal
    // at a known offset identifies candidate starts even after leading classes.
    private sealed record FixedSequence(int Width, int Offset, char Literal) : DirectSearch
    {
        public static FixedSequence? TryCreate(RegexInst[] code)
        {
            // Bound the work at each candidate when the literal is common.
            if (code.Length > 64 || code[^1].Op != RegexOp.Match)
            {
                return null;
            }

            int width = 0, offset = -1;
            char literal = default;
            foreach (var ins in code.AsSpan(..^1))
            {
                switch (ins.Op)
                {
                    case RegexOp.SaveStart or RegexOp.SaveEnd:
                        continue;
                    case RegexOp.Char when offset < 0:
                        offset = width;
                        literal = (char)ins.Arg1;
                        break;
                    case RegexOp.Char or RegexOp.CharClass:
                        break;
                    default:
                        return null;
                }

                width++;
            }

            return offset >= 0 ? new(width, offset, literal) : null;
        }
    }

    private int[]? ExecFixedSequence(ReadOnlySpan<char> input, int start, bool sticky, FixedSequence sequence)
    {
        if (_work.Length == 0)
        {
            // Every participating group is written on every successful path.
            // Groups omitted by {0} have no save instructions.
            _work = new int[_slotCount];
            Array.Fill(_work, -1);
        }

        int last = input.Length - sequence.Width;
        for (int candidate = start; candidate <= last; candidate++)
        {
            if (!sticky)
            {
                int skip = input.Slice(candidate + sequence.Offset, last - candidate + 1).IndexOf(sequence.Literal);
                if (skip < 0)
                {
                    return null;
                }

                candidate += skip;
            }

            int pos = candidate;
            foreach (var ins in _code)
            {
                switch (ins.Op)
                {
                    case RegexOp.SaveStart:
                        _work[ins.Arg1 * 2] = pos;
                        continue;
                    case RegexOp.SaveEnd:
                        _work[ins.Arg1 * 2 + 1] = pos;
                        continue;
                    case RegexOp.Char when input[pos] == ins.Arg1:
                    case RegexOp.CharClass when _prog.KlassArray[ins.Arg1].Contains(input[pos], unicode: false):
                        pos++;
                        continue;
                    case RegexOp.Match:
                        return _work;
                }

                break;
            }

            if (sticky)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>A loop-free program whose paths to Match each run zero-width steps, one
    /// literal and more zero-width steps. <see cref="Alts"/> keeps the paths' priority
    /// order, and every path runs the <see cref="Lead"/> steps first.</summary>
    private sealed record LiteralSet(int[] Lead, LiteralSet.Alt[] Alts) : DirectSearch
    {
        // Bounds the paths, their length and the Split nesting, so analysis stays
        // small and the per-candidate work stays below MaxPaths * MaxPaths steps.
        private const int MaxPaths = 64;

        private SearchValues<string>? _scan;

        /// <summary>A search for the next start of any literal, built on the first search
        /// of at least <see cref="MinScanLength"/> code units.</summary>
        public SearchValues<string>? ScanFor(int length)
        {
            if (length < MinScanLength)
            {
                return null;
            }

            return _scan ??= SearchValues.Create(Alts.Select(a => a.Literal).ToArray(), StringComparison.Ordinal);
        }

        public readonly record struct Alt(int[] Pre, string Literal, int[] Post);

        public static LiteralSet? TryCreate(RegexInst[] code)
        {
            // Reject most patterns, such as any with a class or a loop, without allocating.
            for (var pc = 0; pc < code.Length; pc++)
            {
                if (!IsAllowed(code[pc], pc))
                {
                    return null;
                }
            }

            var paths = new List<int[]>();
            if (!Walk(code, 0, 0, [], paths))
            {
                return null;
            }

            var first = paths[0];
            int lead = 0;
            while (lead < first.Length && IsZeroWidth(code[first[lead]].Op) && AllPathsShare(paths, lead))
            {
                lead++;
            }

            var alts = new Alt[paths.Count];
            for (int i = 0; i < alts.Length; i++)
            {
                var p = paths[i];
                int j = lead;
                while (IsZeroWidth(code[p[j]].Op))
                {
                    j++;
                }

                int literalStart = j;
                while (code[p[j]].Op == RegexOp.Char)
                {
                    j++;
                }

                int postStart = j;
                while (IsZeroWidth(code[p[j]].Op))
                {
                    j++;
                }

                // Each path holds exactly one literal, so j stops at its Match.
                if (postStart == literalStart || j != p.Length - 1)
                {
                    return null;
                }

                var literal = string.Create(postStart - literalStart, (code, p, literalStart), static (dest, s) =>
                {
                    for (var k = 0; k < dest.Length; k++)
                    {
                        dest[k] = (char)s.code[s.p[s.literalStart + k]].Arg1;
                    }
                });
                alts[i] = new Alt(p[lead..literalStart], literal, p[postStart..j]);
            }

            return new LiteralSet(first[..lead], alts);
        }

        /// <summary>Appends each path from <paramref name="pc"/> to Match in priority
        /// order. Every instruction has passed <see cref="IsAllowed"/>. False for too
        /// many paths, a path too long or Splits nested too deep.</summary>
        private static bool Walk(RegexInst[] code, int pc, int depth, List<int> current, List<int[]> paths)
        {
            var mark = current.Count;
            try
            {
                while (pc < code.Length && current.Count <= MaxPaths && depth <= MaxPaths)
                {
                    var ins = code[pc];
                    switch (ins.Op)
                    {
                        case RegexOp.Jmp:
                            pc = ins.Arg1;
                            continue;
                        case RegexOp.Split:
                            if (!Walk(code, ins.Arg1, depth + 1, current, paths))
                            {
                                return false;
                            }

                            pc = ins.Arg2;
                            continue;
                        case RegexOp.Match:
                            current.Add(pc);
                            paths.Add([.. current]);
                            return paths.Count <= MaxPaths;
                        default:
                            current.Add(pc);
                            pc++;
                            continue;
                    }
                }

                return false;
            }
            finally
            {
                current.RemoveRange(mark, current.Count - mark);
            }
        }

        private static bool AllPathsShare(List<int[]> paths, int index)
        {
            foreach (var p in paths)
            {
                if (index >= p.Length || p[index] != paths[0][index])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAllowed(RegexInst ins, int pc) => ins.Op switch
        {
            RegexOp.Jmp => ins.Arg1 > pc,
            RegexOp.Split => ins.Arg1 > pc && ins.Arg2 > pc,
            RegexOp.Char => ins.Arg1 <= 0xFFFF && !char.IsSurrogate((char)ins.Arg1),
            RegexOp.Match => true,
            _ => IsZeroWidth(ins.Op),
        };

        public static bool IsZeroWidth(RegexOp op) => op is RegexOp.SaveStart or RegexOp.SaveEnd
            or RegexOp.ResetCaptures or RegexOp.AssertStart or RegexOp.AssertEnd
            or RegexOp.AssertWordBoundary or RegexOp.AssertNonWordBoundary;
    }

    // Leading assertions don't change the literal's offset. A single path
    // overwrites every participating capture, even after an assertion failed.
    private int[]? ExecSingleLiteral(ReadOnlySpan<char> input, int start, bool sticky, LiteralSet set)
    {
        var alt = set.Alts[0];
        var literal = alt.Literal.AsSpan();
        if (sticky)
        {
            if (!input[start..].StartsWith(literal))
            {
                return null;
            }
        }
        else if (input.Length - start >= MinScanLength)
        {
            // A single-character scan skips a sparse prefix cheaply.
            int skip = input[start..].IndexOf(literal[0]);
            if (skip < 0)
            {
                return null;
            }

            start += skip;
        }

        while (true)
        {
            if (!sticky)
            {
                int skip = input[start..].IndexOf(literal);
                if (skip < 0)
                {
                    return null;
                }

                start += skip;
            }

            if (RunZeroWidth(input, start, set.Lead, _work)
                && RunZeroWidth(input, start + literal.Length, alt.Post, _work))
            {
                return _work;
            }

            if (sticky)
            {
                return null;
            }

            start++;
        }
    }

    /// <summary>Tries each literal path in priority order at each candidate start.
    /// Without loops, the first path that reaches Match at the leftmost start is the
    /// thread the Pike VM would accept.</summary>
    private int[]? ExecLiteralSet(string input, int start, bool sticky, LiteralSet set)
    {
        var span = input.AsSpan();
        bool single = set.Alts.Length == 1;
        if (_work.Length != _slotCount)
        {
            _work = new int[_slotCount];
            if (!single)
            {
                _best = new int[_slotCount];
            }
            else if (_slotCount > 2)
            {
                // A group inside {0} has slots but no capture instructions.
                Array.Fill(_work, -1);
            }
        }

        if (single)
        {
            return ExecSingleLiteral(span, start, sticky, set);
        }

        var scan = sticky ? null : set.ScanFor(span.Length - start);
        for (int candidate = start; ; candidate = AdvanceInputIndex(input, candidate))
        {
            if (!sticky)
            {
                if (scan is not null)
                {
                    int skip = span[candidate..].IndexOfAny(scan);
                    candidate = skip < 0 ? -1 : candidate + skip;
                }
                else
                {
                    candidate = NextCandidate(span, candidate);
                }

                if (candidate < 0)
                {
                    return null;
                }
            }

            if (MatchLiteralsAt(span, candidate, set))
            {
                return _work;
            }

            if (sticky || candidate >= span.Length)
            {
                return null;
            }
        }
    }

    private bool MatchLiteralsAt(ReadOnlySpan<char> span, int candidate, LiteralSet set)
    {
        var work = _work;
        work.AsSpan().Fill(-1);
        if (!RunZeroWidth(span, candidate, set.Lead, work))
        {
            return false;
        }

        var rest = span[candidate..];
        foreach (var alt in set.Alts)
        {
            if (!rest.StartsWith(alt.Literal))
            {
                continue;
            }

            if (alt.Pre.Length == 0 && alt.Post.Length == 0)
            {
                return true;
            }

            // A path that fails after writing a capture must not leave it for the next path.
            work.AsSpan().CopyTo(_best);
            if (RunZeroWidth(span, candidate, alt.Pre, work)
                && RunZeroWidth(span, candidate + alt.Literal.Length, alt.Post, work))
            {
                return true;
            }

            _best.AsSpan().CopyTo(work);
        }

        return false;
    }

    /// <summary>Runs capture writes and assertions at <paramref name="pos"/>; false when
    /// an assertion fails.</summary>
    private bool RunZeroWidth(ReadOnlySpan<char> span, int pos, int[] pcs, int[] work)
    {
        foreach (var pc in pcs)
        {
            var ins = _code[pc];
            bool ok = true;
            switch (ins.Op)
            {
                case RegexOp.SaveStart:
                    work[ins.Arg1 * 2] = pos;
                    break;
                case RegexOp.SaveEnd:
                    work[ins.Arg1 * 2 + 1] = pos;
                    break;
                case RegexOp.ResetCaptures:
                    work.AsSpan(ins.Arg1 * 2, (ins.Arg2 - ins.Arg1 + 1) * 2).Fill(-1);
                    break;
                case RegexOp.AssertStart:
                    ok = pos == 0 || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(span[pos - 1]));
                    break;
                case RegexOp.AssertEnd:
                    ok = pos == span.Length || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(span[pos]));
                    break;
                case RegexOp.AssertWordBoundary:
                    ok = IsWordBoundary(span, pos, ins.Arg1 != 0);
                    break;
                default:
                    ok = !IsWordBoundary(span, pos, ins.Arg1 != 0);
                    break;
            }

            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasBackrefOrLookaround(RegexInst[] code)
    {
        foreach (var i in code)
        {
            if (i.Op is RegexOp.Backref or RegexOp.Lookaround)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CharIgnoreCase: <paramref name="cp"/> equals Arg1 or
    /// canonicalizes to Arg2, the canonical value of Arg1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesIgnoreCase(int cp, RegexInst ins) =>
        cp == ins.Arg1 || (cp >= 0 && RegexCanonicalize.Canonicalize(cp, _unicode) == ins.Arg2);

    private bool CaseFoldEquals(int a, int b) =>
        a == b || RegexCanonicalize.Canonicalize(a, _unicode) == RegexCanonicalize.Canonicalize(b, _unicode);

    // ------------------------------------------------------------------
    //                    Pike VM (linear time)
    // ------------------------------------------------------------------

    /// <summary>The threads at one input position, in priority order. Each pc
    /// appears at most once, so the program size bounds the count.</summary>
    private sealed class ThreadList(int capacity, int slotCount)
    {
        public readonly int[] Pc = new int[capacity];
        public readonly int[] Caps = new int[capacity * slotCount];
        public int Count;
    }

    private long NextGen() => ++_genCounter;

    /// <summary>One pass over the input. A non-sticky search seeds a thread
    /// at each position with the lowest priority, so a thread from an
    /// earlier start always outranks one from a later start, and the first
    /// thread to reach Match cuts every thread below it.</summary>
    private int[]? ExecPike(string input, int start, bool sticky)
    {
        var code = _code;
        int slotCount = _slotCount;
        if (_curr is null)
        {
            _curr = new ThreadList(code.Length, slotCount);
            _next = new ThreadList(code.Length, slotCount);
            _work = new int[slotCount];
            _best = new int[slotCount];
            _visitGen = new long[code.Length];
        }

        var curr = _curr;
        var next = _next!;
        curr.Count = 0;
        next.Count = 0;
        var span = input.AsSpan();
        bool filtered = _prefix is not null || _startChars is not null;
        var klasses = _prog.KlassArray;
        bool found = false;
        bool seeding = true;
        int pos = start;
        long genCurr = NextGen();
        while (true)
        {
            if (seeding)
            {
                if (curr.Count == 0 && filtered && !sticky)
                {
                    var candidate = NextCandidate(span, pos);
                    if (candidate < 0)
                    {
                        break;
                    }

                    // Visit marks of the old position would hide pcs of the new seed.
                    if (candidate != pos)
                    {
                        pos = candidate;
                        genCurr = NextGen();
                    }
                }

                if (!filtered || CanStartAt(span, pos))
                {
                    Array.Fill(_work, -1);
                    _gen = genCurr;
                    AddThread(curr, span, pos, 0);
                }

                if (sticky)
                {
                    seeding = false;
                }
            }

            if (curr.Count == 0)
            {
                if (!seeding || pos >= span.Length)
                {
                    break;
                }

                pos = AdvanceInputIndex(input, pos);
                genCurr = NextGen();
                continue;
            }

            int cp = CodePointAt(span, pos, out var charLen);
            long genNext = NextGen();
            _gen = genNext;
            for (var t = 0; t < curr.Count; t++)
            {
                var pc = curr.Pc[t];
                var ins = code[pc];
                bool step;
                switch (ins.Op)
                {
                    case RegexOp.Match:
                        Array.Copy(curr.Caps, t * slotCount, _best, 0, slotCount);
                        found = true;
                        seeding = false;
                        goto AfterCurr;
                    case RegexOp.Char:
                        step = cp == ins.Arg1;
                        break;
                    case RegexOp.CharIgnoreCase:
                        step = MatchesIgnoreCase(cp, ins);
                        break;
                    case RegexOp.CharClass:
                        step = cp >= 0 && klasses[ins.Arg1].Contains(cp, _unicode);
                        break;
                    case RegexOp.Any:
                        step = cp >= 0;
                        break;
                    case RegexOp.AnyExceptNewline:
                        step = cp >= 0 && !RegexCharClass.IsLineTerminator(cp);
                        break;
                    default:
                        step = false;
                        break;
                }

                if (step)
                {
                    curr.Caps.AsSpan(t * slotCount, slotCount).CopyTo(_work);
                    AddThread(next, span, pos + charLen, pc + 1);
                }
            }

        AfterCurr:
            if (pos >= span.Length)
            {
                break;
            }

            pos += charLen;
            (curr, next) = (next, curr);
            next.Count = 0;
            genCurr = genNext;
        }

        return found ? _best : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushStack(ref int sp, int a, int b)
    {
        if (sp + 2 > _stack.Length)
        {
            Array.Resize(ref _stack, Math.Max(32, _stack.Length * 2));
        }

        _stack[sp] = a;
        _stack[sp + 1] = b;
        sp += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Save(ref int sp, int slot, int value)
    {
        PushStack(ref sp, slot, _work[slot]);
        _work[slot] = value;
    }

    /// <summary>Follows the epsilon closure from <paramref name="pc"/> with
    /// the captures in <c>_work</c>, depth first in priority order, and adds
    /// each consuming or Match instruction it reaches to
    /// <paramref name="list"/>. A Split parks its lower-priority branch on
    /// <c>_stack</c> instead of recursing, so long chains of empty
    /// alternatives cannot overflow the native stack. Capture writes are
    /// undone on the way back, so a parked branch resumes with the captures
    /// it had at the Split.</summary>
    private void AddThread(ThreadList list, ReadOnlySpan<char> input, int pos, int pc)
    {
        var code = _code;
        var visit = _visitGen;
        var gen = _gen;
        var work = _work;
        int sp = 0;
        while (true)
        {
            while (visit[pc] != gen)
            {
                visit[pc] = gen;
                var ins = code[pc];
                switch (ins.Op)
                {
                    case RegexOp.Jmp:
                        pc = ins.Arg1;
                        continue;
                    case RegexOp.Split:
                        PushStack(ref sp, -1 - ins.Arg2, 0);
                        pc = ins.Arg1;
                        continue;
                    case RegexOp.SaveStart:
                        Save(ref sp, ins.Arg1 * 2, pos);
                        pc++;
                        continue;
                    case RegexOp.SaveEnd:
                        Save(ref sp, ins.Arg1 * 2 + 1, pos);
                        pc++;
                        continue;
                    case RegexOp.ResetCaptures:
                        for (var g = ins.Arg1; g <= ins.Arg2; g++)
                        {
                            Save(ref sp, g * 2, -1);
                            Save(ref sp, g * 2 + 1, -1);
                        }

                        pc++;
                        continue;
                    case RegexOp.AssertStart:
                        if (pos == 0 || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(input[pos - 1])))
                        {
                            pc++;
                            continue;
                        }

                        goto Pop;
                    case RegexOp.AssertEnd:
                        if (pos == input.Length || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(input[pos])))
                        {
                            pc++;
                            continue;
                        }

                        goto Pop;
                    case RegexOp.AssertWordBoundary:
                        if (IsWordBoundary(input, pos, ins.Arg1 != 0))
                        {
                            pc++;
                            continue;
                        }

                        goto Pop;
                    case RegexOp.AssertNonWordBoundary:
                        if (!IsWordBoundary(input, pos, ins.Arg1 != 0))
                        {
                            pc++;
                            continue;
                        }

                        goto Pop;
                    default:
                        {
                            var t = list.Count++;
                            list.Pc[t] = pc;
                            work.AsSpan().CopyTo(list.Caps.AsSpan(t * work.Length));
                            goto Pop;
                        }
                }
            }

        Pop:
            while (true)
            {
                if (sp == 0)
                {
                    return;
                }

                sp -= 2;
                var a = _stack[sp];
                if (a >= 0)
                {
                    work[a] = _stack[sp + 1];
                    continue;
                }

                pc = -1 - a;
                break;
            }
        }
    }

    /// <summary>The group sharing <paramref name="group"/>'s name that has a
    /// capture, or <paramref name="group"/> when none has.</summary>
    private static int ParticipatingGroup(RegexProgram prog, int[] slots, int group)
    {
        var names = prog.GroupNames;
        if (group >= names.Count || names[group] is not { } name)
        {
            return group;
        }

        for (var g = 1; g < names.Count; g++)
        {
            if (slots[g * 2 + 1] >= 0 && names[g] == name)
            {
                return g;
            }
        }

        return group;
    }

    /// <summary><paramref name="unicodeIgnoreCase"/>: under u/v with i, U+017F
    /// and U+212A canonicalize to word characters (§22.2.2.9.3).</summary>
    private static bool IsWordBoundary(ReadOnlySpan<char> s, int pos, bool unicodeIgnoreCase)
    {
        bool before = pos > 0 && IsWordChar(s[pos - 1], unicodeIgnoreCase);
        bool after = pos < s.Length && IsWordChar(s[pos], unicodeIgnoreCase);
        return before != after;
    }

    private static bool IsWordChar(char c, bool unicodeIgnoreCase) =>
        RegexCharClass.IsWordChar(c) || (unicodeIgnoreCase && c is '\u017F' or '\u212A');

    /// <summary>Copies the capture slots (not the loop slots after them) into
    /// a new match.</summary>
    private RegexMatch MakeMatch(string input, int[] slots)
    {
        var captures = new int[_slotCount];
        Array.Copy(slots, captures, _slotCount);
        return new RegexMatch(input, captures[0], captures[1], captures);
    }

    // ------------------------------------------------------------------
    //          Backtracking matcher (backrefs, lookaround, loop slots)
    // ------------------------------------------------------------------

    private int[]? ExecBacktrack(string input, int start, bool sticky)
    {
        int maxStart = sticky ? start : input.Length;
        var pos = start;
        while (pos <= maxStart)
        {
            if (!sticky)
            {
                pos = NextCandidate(input, pos);
                if (pos < 0)
                {
                    return null;
                }
            }

            int n = _slotCount + _prog.LoopCount;
            if (_slowSlots.Length != n)
            {
                _slowSlots = new int[n];
            }

            Array.Fill(_slowSlots, -1);
            _choiceCount = 0;
            _trailCount = 0;
            _lookDepth = 0;
            if (TryMatch(_prog, input, pos, _slowSlots))
            {
                return _slowSlots;
            }

            if (sticky)
            {
                return null;
            }

            pos = AdvanceInputIndex(input, pos);
        }

        return null;
    }

    // Engines report a deeper stack of pending choices as a RangeError, for
    // example a mandatory count of nullable iterations.
    private const int BacktrackLimit = 2_000_000;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushChoice(int pos, int pc, int choiceBase)
    {
        if (_choiceCount - choiceBase >= BacktrackLimit * 3)
        {
            throw new RegexBacktrackLimitException();
        }

        if (_choiceCount + 3 > _choices.Length)
        {
            Array.Resize(ref _choices, Math.Max(48, _choices.Length * 2));
        }

        _choices[_choiceCount] = pos;
        _choices[_choiceCount + 1] = pc;
        _choices[_choiceCount + 2] = _trailCount;
        _choiceCount += 3;
    }

    /// <summary>Writes a slot. While a choice point of this call is pending,
    /// the old value goes on the trail so that resuming the choice point
    /// restores it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(int[] slots, int index, int value, int choiceBase)
    {
        if (_choiceCount > choiceBase)
        {
            if (_trailCount + 2 > _trail.Length)
            {
                Array.Resize(ref _trail, Math.Max(32, _trail.Length * 2));
            }

            _trail[_trailCount] = index;
            _trail[_trailCount + 1] = slots[index];
            _trailCount += 2;
        }

        slots[index] = value;
    }

    private int[] RentSubSlots(int length)
    {
        if (_lookDepth >= _subSlots.Length)
        {
            Array.Resize(ref _subSlots, _lookDepth + 4);
        }

        var slots = _subSlots[_lookDepth];
        if (slots is null || slots.Length < length)
        {
            _subSlots[_lookDepth] = slots = new int[length];
        }

        return slots;
    }

    // Split parks its lower-priority branch as a choice point instead of
    // recursing, so a long backtrack does not grow the native stack.
    // Lookaround recurses for its sub-program; the depth is bounded by the
    // static lookaround nesting. The sub-program's choice points are dropped
    // when it returns, because a lookaround is atomic (§22.2.2.4).
    // On success, slots hold the captures of the match.
    private bool TryMatch(RegexProgram prog, string input, int pos, int[] slots)
    {
        var code = prog.CodeArray;
        // A reversed (lookbehind) program consumes right-to-left from pos.
        var dir = prog.Reversed ? -1 : 1;
        var loopBase = (prog.CaptureCount + 1) * 2;
        int choiceBase = _choiceCount;
        int trailBase = _trailCount;
        int pc = 0;

        while (true)
        {
            while (pc < code.Length)
            {
                if (--_stepsLeft < 0)
                {
                    throw new RegexStepLimitException();
                }

                var ins = code[pc];
                switch (ins.Op)
                {
                    case RegexOp.Match:
                        _choiceCount = choiceBase;
                        _trailCount = trailBase;
                        return true;
                    case RegexOp.Jmp:
                        pc = ins.Arg1;
                        continue;
                    case RegexOp.Split:
                        PushChoice(pos, ins.Arg2, choiceBase);
                        pc = ins.Arg1;
                        continue;
                    case RegexOp.SaveStart:
                        Write(slots, ins.Arg1 * 2, pos, choiceBase);
                        pc++;
                        continue;
                    case RegexOp.SaveEnd:
                        Write(slots, ins.Arg1 * 2 + 1, pos, choiceBase);
                        pc++;
                        continue;
                    case RegexOp.AssertStart:
                        if (pos == 0 || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(input[pos - 1])))
                        {
                            pc++;
                            continue;
                        }

                        goto Fail;
                    case RegexOp.AssertEnd:
                        if (pos == input.Length || (ins.Arg1 != 0 && RegexCharClass.IsLineTerminator(input[pos])))
                        {
                            pc++;
                            continue;
                        }

                        goto Fail;
                    case RegexOp.AssertWordBoundary:
                        if (IsWordBoundary(input, pos, ins.Arg1 != 0))
                        {
                            pc++;
                            continue;
                        }

                        goto Fail;
                    case RegexOp.AssertNonWordBoundary:
                        if (!IsWordBoundary(input, pos, ins.Arg1 != 0))
                        {
                            pc++;
                            continue;
                        }

                        goto Fail;
                    case RegexOp.Char:
                        {
                            var cp = CodePointDirectional(input, pos, dir, out var charLen);
                            if (cp == ins.Arg1)
                            {
                                pos += charLen * dir;
                                pc++;
                                continue;
                            }

                            goto Fail;
                        }
                    case RegexOp.CharIgnoreCase:
                        {
                            var cp = CodePointDirectional(input, pos, dir, out var charLen);
                            if (MatchesIgnoreCase(cp, ins))
                            {
                                pos += charLen * dir;
                                pc++;
                                continue;
                            }

                            goto Fail;
                        }
                    case RegexOp.CharClass:
                        {
                            var cp = CodePointDirectional(input, pos, dir, out var charLen);
                            if (cp >= 0 && prog.KlassArray[ins.Arg1].Contains(cp, _unicode))
                            {
                                pos += charLen * dir;
                                pc++;
                                continue;
                            }

                            goto Fail;
                        }
                    case RegexOp.Any:
                        {
                            var cp = CodePointDirectional(input, pos, dir, out var charLen);
                            if (cp >= 0)
                            {
                                pos += charLen * dir;
                                pc++;
                                continue;
                            }

                            goto Fail;
                        }
                    case RegexOp.AnyExceptNewline:
                        {
                            var cp = CodePointDirectional(input, pos, dir, out var charLen);
                            if (cp >= 0 && !RegexCharClass.IsLineTerminator(cp))
                            {
                                pos += charLen * dir;
                                pc++;
                                continue;
                            }

                            goto Fail;
                        }
                    case RegexOp.ResetCaptures:
                        for (var g = ins.Arg1; g <= ins.Arg2; g++)
                        {
                            Write(slots, g * 2, -1, choiceBase);
                            Write(slots, g * 2 + 1, -1, choiceBase);
                        }

                        pc++;
                        continue;
                    case RegexOp.MarkPos:
                        Write(slots, loopBase + ins.Arg1, pos, choiceBase);
                        pc++;
                        continue;
                    case RegexOp.AssertMark:
                        if (slots[loopBase + ins.Arg1] != pos)
                        {
                            goto Fail;
                        }

                        pc++;
                        continue;
                    case RegexOp.ProgressJmp:
                        // RepeatMatcher: an iteration that consumed nothing
                        // fails this path (backtracking explores the body's
                        // other alternatives / the loop exit).
                        if (slots[loopBase + ins.Arg1] == pos)
                        {
                            goto Fail;
                        }

                        pc = ins.Arg2;
                        continue;
                    case RegexOp.RepeatInit:
                        Write(slots, loopBase + prog.RepeatArray[ins.Arg1].CountSlot, 0, choiceBase);
                        pc++;
                        continue;
                    case RegexOp.RepeatBranch:
                        {
                            var rep = prog.RepeatArray[ins.Arg1];
                            var count = slots[loopBase + rep.CountSlot];
                            if (count < rep.Min)
                            {
                                pc++;
                                continue;
                            }

                            if (rep.Max != -1 && count >= rep.Max)
                            {
                                pc = ins.Arg2;
                                continue;
                            }

                            // Park the lower-priority choice, as Split does.
                            PushChoice(pos, rep.Greedy ? ins.Arg2 : pc + 1, choiceBase);
                            pc = rep.Greedy ? pc + 1 : ins.Arg2;
                            continue;
                        }
                    case RegexOp.RepeatNext:
                        {
                            var rep = prog.RepeatArray[ins.Arg1];
                            var countIndex = loopBase + rep.CountSlot;
                            // RepeatMatcher: once Min is met, an iteration that
                            // consumed nothing fails this path.
                            if (rep.MarkSlot >= 0 && slots[countIndex] >= rep.Min
                                && slots[loopBase + rep.MarkSlot] == pos)
                            {
                                goto Fail;
                            }

                            Write(slots, countIndex, slots[countIndex] + 1, choiceBase);
                            pc = ins.Arg2;
                            continue;
                        }
                    case RegexOp.Backref:
                        {
                            var idx = ins.Arg1;
                            if (idx > prog.CaptureCount)
                            {
                                goto Fail;
                            }

                            if ((ins.Arg2 & 1) != 0)
                            {
                                idx = ParticipatingGroup(prog, slots, idx);
                            }

                            var s = slots[idx * 2];
                            var e = slots[idx * 2 + 1];
                            if (s < 0 || e < 0)
                            {
                                // Matches empty string when not yet captured.
                                pc++;
                                continue;
                            }

                            var len = e - s;
                            // Backwards mode compares the captured text ending
                            // at pos instead of starting at it.
                            var cmpStart = dir > 0 ? pos : pos - len;
                            if (cmpStart < 0 || cmpStart + len > input.Length)
                            {
                                goto Fail;
                            }

                            if ((ins.Arg2 & 2) != 0)
                            {
                                for (var k = 0; k < len; k++)
                                {
                                    if (!CaseFoldEquals(input[s + k], input[cmpStart + k]))
                                    {
                                        goto Fail;
                                    }
                                }
                            }
                            else if (!input.AsSpan(s, len).SequenceEqual(input.AsSpan(cmpStart, len)))
                            {
                                goto Fail;
                            }

                            // Under u/v the input is code points, so the compared
                            // text must not end or start inside a surrogate pair.
                            if (len > 0 && _unicode)
                            {
                                var end = cmpStart + len;
                                if ((end < input.Length && char.IsHighSurrogate(input[end - 1]) && char.IsLowSurrogate(input[end]))
                                    || (cmpStart > 0 && char.IsLowSurrogate(input[cmpStart]) && char.IsHighSurrogate(input[cmpStart - 1])))
                                {
                                    goto Fail;
                                }
                            }

                            pos += len * dir;
                            pc++;
                            continue;
                        }
                    case RegexOp.Lookaround:
                        {
                            // The sub shares the outer capture numbering and
                            // starts from the outer capture state (backrefs to
                            // outer groups resolve). A lookbehind sub-program is
                            // compiled reversed, so it consumes right-to-left
                            // from pos — no scan over candidate start points.
                            var sub = prog.SubArray[ins.Arg1];
                            bool negative = (ins.Arg2 & 1) != 0;
                            // Same capture numbering, but the sub owns its own
                            // loop-mark tail.
                            var subSlots = RentSubSlots(loopBase + sub.LoopCount);
                            Array.Copy(slots, subSlots, loopBase);
                            Array.Fill(subSlots, -1, loopBase, subSlots.Length - loopBase);
                            if ((ins.Arg2 & 4) != 0)
                            {
                                subSlots[loopBase] = slots[loopBase + (ins.Arg2 >> 3)];
                            }

                            _lookDepth++;
                            bool matched = TryMatch(sub, input, pos, subSlots);
                            _lookDepth--;
                            if (matched == negative)
                            {
                                goto Fail;
                            }

                            if (matched)
                            {
                                // §22.2.2.4: captures made inside a successful
                                // positive assertion persist. Group 0 belongs to
                                // the outer match — skip its two slots; the
                                // sub's loop-mark tail stays behind.
                                for (var k = 2; k < loopBase; k++)
                                {
                                    if (slots[k] != subSlots[k])
                                    {
                                        Write(slots, k, subSlots[k], choiceBase);
                                    }
                                }
                            }

                            pc++;
                            continue;
                        }
                    default:
                        goto Fail;
                }
            }

            // pc ran off the end without a Match instruction — treat as failure.
        Fail:
            if (_choiceCount == choiceBase)
            {
                _trailCount = trailBase;
                return false;
            }

            _choiceCount -= 3;
            pos = _choices[_choiceCount];
            pc = _choices[_choiceCount + 1];
            var mark = _choices[_choiceCount + 2];
            while (_trailCount > mark)
            {
                _trailCount -= 2;
                slots[_trail[_trailCount]] = _trail[_trailCount + 1];
            }
        }
    }
}

/// <summary>A match run with a step budget used it up before it found a result.</summary>
public sealed class RegexStepLimitException : System.Exception
{
    public RegexStepLimitException()
        : base("The match exceeded its step budget.")
    {
    }

    public RegexStepLimitException(string message) : base(message) { }

    public RegexStepLimitException(string message, System.Exception innerException) : base(message, innerException) { }
}

/// <summary>The backtracking matcher exceeded its stack of pending choices.
/// Engines report this to scripts as a RangeError.</summary>
public sealed class RegexBacktrackLimitException : System.Exception
{
    public RegexBacktrackLimitException()
        : base("Maximum call stack size exceeded")
    {
    }

    public RegexBacktrackLimitException(string message) : base(message) { }

    public RegexBacktrackLimitException(string message, System.Exception innerException) : base(message, innerException) { }
}
