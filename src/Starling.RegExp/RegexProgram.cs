// SPDX-License-Identifier: Apache-2.0

namespace Starling.RegExp;

/// <summary>Compiled regex bytecode: instruction array + side tables for
/// character classes and lookaround sub-programs.</summary>
public sealed class RegexProgram
{
    public IReadOnlyList<RegexInst> Code { get; }
    public IReadOnlyList<RegexCharClass> Klasses { get; }
    public IReadOnlyList<RegexProgram> Subs { get; }
    public int CaptureCount { get; }
    public IReadOnlyDictionary<string, int> NamedCaptures { get; }

    /// <summary>True for a lookbehind sub-program: instructions consume the
    /// input right-to-left starting at the assertion position.</summary>
    public bool Reversed { get; }

    /// <summary>Number of loop slots after the capture slots: a position mark
    /// for each guarded (possibly-empty-body) loop and a counter for each
    /// counted loop.</summary>
    public int LoopCount { get; }

    /// <summary>True when a loop iteration can leave a capture of an earlier
    /// iteration undefined (§22.2.2.3.1 step 4), or a possibly-empty loop body
    /// holds a capture. Backtracking engines that keep the last value of each
    /// group, such as System.Text.RegularExpressions, disagree on these.</summary>
    public required bool ResetsLoopCaptures { get; init; }

    /// <summary>Group name of each capture index; null for index 0 and for
    /// unnamed groups. Duplicate named groups share a name.</summary>
    public required IReadOnlyList<string?> GroupNames { get; init; }

    /// <summary>Counted loops, indexed by the Repeat* instructions.</summary>
    public IReadOnlyList<RegexRepeat> Repeats { get; }

    public RegexProgram(
        IReadOnlyList<RegexInst> code,
        IReadOnlyList<RegexCharClass> klasses,
        IReadOnlyList<RegexProgram> subs,
        int captureCount,
        IReadOnlyDictionary<string, int> namedCaptures,
        bool reversed,
        int loopCount,
        IReadOnlyList<RegexRepeat> repeats)
    {
        Code = code;
        Klasses = klasses;
        Subs = subs;
        CaptureCount = captureCount;
        NamedCaptures = namedCaptures;
        Reversed = reversed;
        LoopCount = loopCount;
        Repeats = repeats;
        CodeArray = [.. code];
        KlassArray = [.. klasses];
        SubArray = [.. subs];
        RepeatArray = [.. repeats];
    }

    // Array copies for the matchers' inner loops.
    internal RegexInst[] CodeArray { get; }
    internal RegexCharClass[] KlassArray { get; }
    internal RegexProgram[] SubArray { get; }
    internal RegexRepeat[] RepeatArray { get; }
}
