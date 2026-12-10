// SPDX-License-Identifier: Apache-2.0

namespace Starling.RegExp;

/// <summary>AST → flat Pike-VM instruction array via Thompson NFA construction.</summary>
public sealed class RegexCompiler
{
    private readonly List<RegexInst> _code = new();
    private readonly List<RegexCharClass> _klasses = new();
    private readonly List<RegexProgram> _subs = new();
    private readonly RegexFlags _flags;
    // Modifier groups change these two for their body.
    private bool _ignoreCase;
    private bool _multiline;
    private readonly bool _captureGroups;
    private readonly int _captureCount;
    private readonly IReadOnlyDictionary<string, int> _namedCaptures;
    private readonly IReadOnlyList<string?> _groupNames;
    private readonly bool _reversed;
    private int _loopCount;
    private readonly List<RegexRepeat> _repeats = new();
    private bool _resetsLoopCaptures;

    public RegexCompiler(RegexFlags flags, int captureCount, IReadOnlyDictionary<string, int> named, IReadOnlyList<string?> groupNames,
        bool captureGroups = true, bool reversed = false)
    {
        _groupNames = groupNames;
        _flags = flags;
        _ignoreCase = (flags & RegexFlags.IgnoreCase) != 0;
        _multiline = (flags & RegexFlags.Multiline) != 0;
        _captureGroups = captureGroups;
        _captureCount = captureCount;
        _namedCaptures = named;
        _reversed = reversed;
    }

    public RegexProgram Compile(RegexNode root)
    {
        // Capture group 0 = entire match. We emit SaveStart(0)/SaveEnd(0) around the root.
        Emit(RegexOp.SaveStart, 0, 0);
        Walk(root);
        Emit(RegexOp.SaveEnd, 0, 0);
        Emit(RegexOp.Match, 0, 0);
        return new RegexProgram(_code, _klasses, _subs, _captureCount, _namedCaptures, _reversed, _loopCount, _repeats)
        {
            ResetsLoopCaptures = _resetsLoopCaptures,
            GroupNames = _groupNames,
        };
    }

    /// <summary>A reversed sub-program that matches <paramref name="root"/>
    /// right to left and succeeds only where it reaches the position in its
    /// loop slot 0, which the caller sets to the start of the span.</summary>
    private RegexProgram CompileSpan(RegexNode root)
    {
        var start = _loopCount++;
        Emit(RegexOp.SaveStart, 0, 0);
        Walk(root);
        Emit(RegexOp.AssertMark, start, 0);
        Emit(RegexOp.SaveEnd, 0, 0);
        Emit(RegexOp.Match, 0, 0);
        return new RegexProgram(_code, _klasses, _subs, _captureCount, _namedCaptures, _reversed, _loopCount, _repeats)
        {
            ResetsLoopCaptures = _resetsLoopCaptures,
            GroupNames = _groupNames,
        };
    }

    private int Emit(RegexOp op, int a, int b)
    {
        var pc = _code.Count;
        _code.Add(new RegexInst(op, a, b));
        return pc;
    }

    private void Patch(int pc, RegexOp op, int a, int b)
    {
        _code[pc] = new RegexInst(op, a, b);
    }

    private int Here => _code.Count;

    private int AddKlass(RegexCharClass k)
    {
        _klasses.Add(k);
        return _klasses.Count - 1;
    }

    private int AddSub(RegexProgram p)
    {
        _subs.Add(p);
        return _subs.Count - 1;
    }

    private void Walk(RegexNode node)
    {
        switch (node)
        {
            case EmptyNode:
                return;
            case LiteralNode lit:
                if (_ignoreCase)
                {
                    Emit(RegexOp.CharIgnoreCase, lit.CodePoint,
                        RegexCanonicalize.Canonicalize(lit.CodePoint, (_flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0));
                }
                else
                {
                    Emit(RegexOp.Char, lit.CodePoint, 0);
                }

                return;
            case AnyNode an:
                Emit(an.DotAll ? RegexOp.Any : RegexOp.AnyExceptNewline, 0, 0);
                return;
            case CharClassNode klass:
                Emit(RegexOp.CharClass, AddKlass(klass.Klass), 0);
                return;
            case AnchorNode anchor:
                // Arg1 = 1: ^ and $ also match at line terminators; \b and \B
                // use the u/v + i word characters (§22.2.2.9.3).
                Emit(anchor.Kind switch
                {
                    AnchorKind.StartOfInput => RegexOp.AssertStart,
                    AnchorKind.EndOfInput => RegexOp.AssertEnd,
                    AnchorKind.WordBoundary => RegexOp.AssertWordBoundary,
                    _ => RegexOp.AssertNonWordBoundary,
                }, anchor.Kind is AnchorKind.StartOfInput or AnchorKind.EndOfInput
                    ? (_multiline ? 1 : 0)
                    : (_ignoreCase && (_flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0 ? 1 : 0), 0);
                return;
            case ModifierNode mod:
                {
                    var (ignoreCase, multiline) = (_ignoreCase, _multiline);
                    _ignoreCase = Apply(mod, RegexFlags.IgnoreCase, _ignoreCase);
                    _multiline = Apply(mod, RegexFlags.Multiline, _multiline);
                    Walk(mod.Child);
                    (_ignoreCase, _multiline) = (ignoreCase, multiline);
                    return;
                }
            case SequenceNode seq:
                // A lookbehind sub-program consumes right-to-left, so its
                // concatenation compiles in reverse source order.
                if (_reversed)
                {
                    for (var i = seq.Items.Count - 1; i >= 0; i--)
                    {
                        Walk(seq.Items[i]);
                    }
                }
                else
                {
                    foreach (var i in seq.Items)
                    {
                        Walk(i);
                    }
                }

                return;
            case AlternationNode alt:
                WalkAlternation(alt);
                return;
            case QuantifierNode q:
                WalkQuantifier(q);
                return;
            case GroupNode g:
                {
                    if (g.CaptureIndex is int idx && _captureGroups)
                    {
                        // Right-to-left matching reaches the group's right edge
                        // first, so the save ops swap.
                        Emit(_reversed ? RegexOp.SaveEnd : RegexOp.SaveStart, idx, 0);
                        Walk(g.Child);
                        Emit(_reversed ? RegexOp.SaveStart : RegexOp.SaveEnd, idx, 0);
                    }
                    else
                    {
                        Walk(g.Child);
                    }
                    return;
                }
            // Backref Arg2: bit 1 = by name (see NamedBackrefNode), bit 2 = ignore case.
            case BackrefNode bref:
                Emit(RegexOp.Backref, bref.Group, _ignoreCase ? 2 : 0);
                return;
            case NamedBackrefNode nbref:
                if (!_namedCaptures.TryGetValue(nbref.Name, out var ni))
                {
                    throw new RegexSyntaxException($"Invalid named backreference: {nbref.Name}");
                }

                // Arg2 = 1: match whichever group of that name participated;
                // duplicate names live in separate alternatives.
                Emit(RegexOp.Backref, ni, 1 | (_ignoreCase ? 2 : 0));
                return;
            case LookaroundNode la:
                {
                    // The sub-program shares the outer capture numbering; a
                    // successful positive assertion propagates its captures
                    // back out (the VM copies the sub slots, minus group 0).
                    var subFlags = _flags & ~(RegexFlags.IgnoreCase | RegexFlags.Multiline);
                    subFlags |= (_ignoreCase ? RegexFlags.IgnoreCase : 0) | (_multiline ? RegexFlags.Multiline : 0);
                    var subCompiler = new RegexCompiler(subFlags, _captureCount, _namedCaptures, _groupNames,
                        captureGroups: _captureGroups, reversed: la.Behind);
                    var subProg = subCompiler.Compile(la.Child);
                    _resetsLoopCaptures |= subProg.ResetsLoopCaptures;
                    var subIdx = AddSub(subProg);
                    int arg2 = (la.Negative ? 1 : 0) | (la.Behind ? 2 : 0);
                    Emit(RegexOp.Lookaround, subIdx, arg2);
                    return;
                }
            case SpanCheckNode sc:
                {
                    var mark = _loopCount++;
                    Emit(RegexOp.MarkPos, mark, 0);
                    Walk(sc.Main);
                    var subFlags = _flags & ~(RegexFlags.IgnoreCase | RegexFlags.Multiline);
                    subFlags |= (_ignoreCase ? RegexFlags.IgnoreCase : 0) | (_multiline ? RegexFlags.Multiline : 0);
                    // Other runs back from the end of Main to its start; in a
                    // reversed program Main ran leftward, so Other runs forward.
                    var subCompiler = new RegexCompiler(subFlags, _captureCount, _namedCaptures, _groupNames,
                        captureGroups: _captureGroups, reversed: !_reversed);
                    var subIdx = AddSub(subCompiler.CompileSpan(sc.Other));
                    Emit(RegexOp.Lookaround, subIdx, (sc.Negative ? 1 : 0) | (_reversed ? 0 : 2) | 4 | (mark << 3));
                    return;
                }
        }
    }

    private static bool Apply(ModifierNode mod, RegexFlags flag, bool current) =>
        (mod.Add & flag) != 0 || (current && (mod.Remove & flag) == 0);

    private void WalkAlternation(AlternationNode alt)
    {
        // For N alternatives, emit a chain of Splits.
        // Pattern (Russ Cox): split L1, L2; L1: code(a); jmp End; L2: code(b); End:
        var ends = new List<int>();
        for (var i = 0; i < alt.Alternatives.Count; i++)
        {
            var isLast = i == alt.Alternatives.Count - 1;
            int splitPc = -1;
            if (!isLast)
            {
                splitPc = Emit(RegexOp.Split, 0, 0); // patched
            }
            var branchStart = Here;
            Walk(alt.Alternatives[i]);
            if (!isLast)
            {
                ends.Add(Emit(RegexOp.Jmp, 0, 0));
                var nextStart = Here;
                Patch(splitPc, RegexOp.Split, branchStart, nextStart);
            }
        }
        foreach (var jpc in ends)
        {
            Patch(jpc, RegexOp.Jmp, Here, 0);
        }
    }

    private void WalkQuantifier(QuantifierNode q)
    {
        // §22.2.2.3.1 RepeatMatcher: every entry into the Atom clears the
        // captures positioned inside it, so a group that doesn't participate
        // in the final iteration reads back undefined.
        var hasReset = TryGetCaptureRange(q.Child, out var minGroup, out var maxGroup) && _captureGroups;
        if (hasReset && ((q.Max != 1 && (HasConditionalCapture(q.Child) || HasBackrefInto(q.Child, minGroup, maxGroup)))
            || CanMatchEmpty(q.Child)))
        {
            _resetsLoopCaptures = true;
        }

        // Copies of the body keep the pattern on the linear-time Pike path,
        // but nested counts multiply their size; past the budget the
        // quantifier compiles as one counted loop. Optional copies of a body
        // that can match empty also need the loop's empty-iteration check.
        if (!Unrolls(q, EstimateSize(q.Child)))
        {
            WalkCountedQuantifier(q, hasReset, minGroup, maxGroup);
            return;
        }

        // Compile minimum repetitions in series.
        for (var i = 0; i < q.Min; i++)
        {
            if (hasReset)
            {
                Emit(RegexOp.ResetCaptures, minGroup, maxGroup);
            }

            Walk(q.Child);
        }

        var max = q.Max;
        if (max == -1)
        {
            // {min,} — kleene star tail.
            // L: split body, end  (or end, body for lazy)
            // body: ...; jmp L
            // end:
            // A body that can match empty carries RepeatMatcher's progress
            // guard: an iteration that consumed nothing fails its path
            // (backtracking then tries the body's other alternatives).
            var guarded = CanMatchEmpty(q.Child);
            var loopId = guarded ? _loopCount++ : -1;
            var loopStart = Emit(RegexOp.Split, 0, 0);
            var bodyStart = Here;
            if (guarded)
            {
                Emit(RegexOp.MarkPos, loopId, 0);
            }

            if (hasReset)
            {
                Emit(RegexOp.ResetCaptures, minGroup, maxGroup);
            }

            Walk(q.Child);
            if (guarded)
            {
                Emit(RegexOp.ProgressJmp, loopId, loopStart);
            }
            else
            {
                Emit(RegexOp.Jmp, loopStart, 0);
            }

            var end = Here;
            if (q.Greedy)
            {
                Patch(loopStart, RegexOp.Split, bodyStart, end);
            }
            else
            {
                Patch(loopStart, RegexOp.Split, end, bodyStart);
            }
        }
        else
        {
            // {min,max}: max - min optional copies.
            var remaining = max - q.Min;
            var splitPcs = new List<int>();
            var bodyStarts = new List<int>();
            for (var i = 0; i < remaining; i++)
            {
                splitPcs.Add(Emit(RegexOp.Split, 0, 0));
                bodyStarts.Add(Here);
                if (hasReset)
                {
                    Emit(RegexOp.ResetCaptures, minGroup, maxGroup);
                }

                Walk(q.Child);
            }

            var end = Here;
            for (var i = 0; i < remaining; i++)
            {
                if (q.Greedy)
                {
                    Patch(splitPcs[i], RegexOp.Split, bodyStarts[i], end);
                }
                else
                {
                    Patch(splitPcs[i], RegexOp.Split, end, bodyStarts[i]);
                }
            }
        }
    }

    private const int UnrollBudget = 1000;

    /// <summary>True when the quantifier compiles as copies of its body of
    /// <paramref name="childSize"/> instructions rather than a counted loop.</summary>
    private static bool Unrolls(QuantifierNode q, long childSize)
    {
        if (q.Max > q.Min && CanMatchEmpty(q.Child))
        {
            return false;
        }

        long copies = q.Max == -1 ? (long)q.Min + 1 : q.Max;
        return copies * (childSize + 3) <= UnrollBudget;
    }

    /// <summary>Upper bound of the instructions <see cref="Walk"/> emits for
    /// the subtree.</summary>
    private static long EstimateSize(RegexNode node)
    {
        switch (node)
        {
            case EmptyNode:
                return 0;
            case SequenceNode seq:
                {
                    long size = 0;
                    foreach (var item in seq.Items)
                    {
                        size += EstimateSize(item);
                    }

                    return size;
                }
            case AlternationNode alt:
                {
                    long size = 0;
                    foreach (var a in alt.Alternatives)
                    {
                        size += EstimateSize(a) + 2;
                    }

                    return size;
                }
            case GroupNode g:
                return EstimateSize(g.Child) + 2;
            case ModifierNode m:
                return EstimateSize(m.Child);
            case QuantifierNode q:
                {
                    var child = EstimateSize(q.Child);
                    var body = child + 3;
                    return Unrolls(q, child) ? (q.Max == -1 ? (long)q.Min + 1 : q.Max) * body : body + 3;
                }
            default:
                return 1;
        }
    }

    /// <summary>§22.2.2.3.1 RepeatMatcher with a counter slot:
    /// <c>RepeatInit; L: RepeatBranch exit; [MarkPos] [ResetCaptures] body;
    /// RepeatNext L; exit:</c>. The backtracking matcher restores the counter
    /// with the other slots, so each path counts its own iterations.</summary>
    private void WalkCountedQuantifier(QuantifierNode q, bool hasReset, int minGroup, int maxGroup)
    {
        var countSlot = _loopCount++;
        var markSlot = CanMatchEmpty(q.Child) ? _loopCount++ : -1;
        var repeat = _repeats.Count;
        _repeats.Add(new RegexRepeat(countSlot, markSlot, q.Min, q.Max, q.Greedy));
        Emit(RegexOp.RepeatInit, repeat, 0);
        var branchPc = Emit(RegexOp.RepeatBranch, repeat, 0);
        if (markSlot >= 0)
        {
            Emit(RegexOp.MarkPos, markSlot, 0);
        }

        if (hasReset)
        {
            Emit(RegexOp.ResetCaptures, minGroup, maxGroup);
        }

        Walk(q.Child);
        Emit(RegexOp.RepeatNext, repeat, branchPc);
        Patch(branchPc, RegexOp.RepeatBranch, repeat, Here);
    }

    /// <summary>Conservative nullability: can this subtree match the empty
    /// string?</summary>
    private static bool CanMatchEmpty(RegexNode node) => node switch
    {
        EmptyNode => true,
        AnchorNode => true,
        LookaroundNode => true,
        SpanCheckNode sc => CanMatchEmpty(sc.Main),
        BackrefNode => true,
        NamedBackrefNode => true,
        QuantifierNode q => q.Min == 0 || CanMatchEmpty(q.Child),
        GroupNode g => CanMatchEmpty(g.Child),
        ModifierNode m => CanMatchEmpty(m.Child),
        SequenceNode seq => AllCanMatchEmpty(seq.Items),
        AlternationNode alt => AnyCanMatchEmpty(alt.Alternatives),
        _ => false,
    };

    private static bool AllCanMatchEmpty(IReadOnlyList<RegexNode> items)
    {
        foreach (var i in items)
        {
            if (!CanMatchEmpty(i))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AnyCanMatchEmpty(IReadOnlyList<RegexNode> alts)
    {
        foreach (var a in alts)
        {
            if (CanMatchEmpty(a))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the subtree holds a backreference to a group in
    /// <paramref name="min"/>..<paramref name="max"/>.</summary>
    private bool HasBackrefInto(RegexNode node, int min, int max) => node switch
    {
        BackrefNode b => b.Group >= min && b.Group <= max,
        NamedBackrefNode nb => HasNamedGroupIn(nb.Name, min, max),
        GroupNode g => HasBackrefInto(g.Child, min, max),
        ModifierNode m => HasBackrefInto(m.Child, min, max),
        SequenceNode seq => seq.Items.Any(i => HasBackrefInto(i, min, max)),
        AlternationNode alt => alt.Alternatives.Any(a => HasBackrefInto(a, min, max)),
        QuantifierNode q => HasBackrefInto(q.Child, min, max),
        LookaroundNode la => HasBackrefInto(la.Child, min, max),
        _ => false,
    };

    private bool HasNamedGroupIn(string name, int min, int max)
    {
        for (var g = min; g <= max && g < _groupNames.Count; g++)
        {
            if (_groupNames[g] == name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when a capture inside the subtree can stay unset while
    /// the subtree matches: it sits in an alternative, an optional
    /// quantifier or a lookaround.</summary>
    private static bool HasConditionalCapture(RegexNode node) => node switch
    {
        GroupNode g => HasConditionalCapture(g.Child),
        ModifierNode m => HasConditionalCapture(m.Child),
        SequenceNode seq => seq.Items.Any(HasConditionalCapture),
        AlternationNode or LookaroundNode => TryGetCaptureRange(node, out _, out _),
        QuantifierNode q => q.Min == 0 ? TryGetCaptureRange(q.Child, out _, out _) : HasConditionalCapture(q.Child),
        _ => false,
    };

    /// <summary>Finds the (contiguous, source-ordered) capture index range
    /// inside a subtree. False when the subtree captures nothing.</summary>
    private static bool TryGetCaptureRange(RegexNode node, out int min, out int max)
    {
        min = int.MaxValue;
        max = int.MinValue;
        ScanCaptures(node, ref min, ref max);
        return max >= 0;
    }

    private static void ScanCaptures(RegexNode node, ref int min, ref int max)
    {
        switch (node)
        {
            case GroupNode g:
                if (g.CaptureIndex is int idx)
                {
                    if (idx < min) { min = idx; }
                    if (idx > max) { max = idx; }
                }

                ScanCaptures(g.Child, ref min, ref max);
                return;
            case SequenceNode seq:
                foreach (var i in seq.Items)
                {
                    ScanCaptures(i, ref min, ref max);
                }

                return;
            case AlternationNode alt:
                foreach (var a in alt.Alternatives)
                {
                    ScanCaptures(a, ref min, ref max);
                }

                return;
            case QuantifierNode q:
                ScanCaptures(q.Child, ref min, ref max);
                return;
            case ModifierNode m:
                ScanCaptures(m.Child, ref min, ref max);
                return;
            case LookaroundNode la:
                ScanCaptures(la.Child, ref min, ref max);
                return;
        }
    }
}
