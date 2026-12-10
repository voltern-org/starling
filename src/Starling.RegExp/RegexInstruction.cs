// SPDX-License-Identifier: Apache-2.0

namespace Starling.RegExp;

/// <summary>Pike-VM opcodes per Russ Cox's "RE: VM approach" paper.</summary>
public enum RegexOp
{
    Char,        // consume code unit equal to Arg1 (case sensitivity handled by compiler)
    CharIgnoreCase, // consume a code unit equal to Arg1 or whose Canonicalize value is Arg2
    CharClass,   // consume code unit matched by char-class at Klasses[Arg1]
    Any,         // consume any code unit
    AnyExceptNewline, // consume any code unit that isn't a line terminator
    Jmp,         // unconditional jump to Arg1
    Split,       // fork: try Arg1 first, then Arg2 (greedy ordering); swap for lazy
    Match,       // accept
    SaveStart,   // record capture[Arg1].start = sp
    SaveEnd,     // record capture[Arg1].end = sp
    AssertStart, // ^; Arg1 = 1 also matches after a line terminator (multiline)
    AssertEnd,   // $; Arg1 = 1 also matches before a line terminator (multiline)
    AssertWordBoundary,    // \b; Arg1 = 1 counts U+017F and U+212A as word characters (u/v with i)
    AssertNonWordBoundary, // \B; Arg1 as for AssertWordBoundary
    Backref,     // match the captured text of group Arg1; Arg2 bit 1: use the participating group of the same name, bit 2: ignore case
    Lookaround,  // begin lookaround; Arg1=sub-program index in Subs; Arg2=negative?(1:0)|behind?(2:0)|span?(4:0)|markSlot<<3; a span sub gets the outer mark in its loop slot 0
    ResetCaptures, // clear capture slots for groups Arg1..Arg2 (RepeatMatcher per-iteration reset)
    MarkPos,     // record current input position in loop slot Arg1
    ProgressJmp, // jump to Arg2 unless the position equals loop slot Arg1 (empty iteration ⇒ fail path)
    RepeatInit,  // set the counter of counted loop Repeats[Arg1] to 0
    RepeatBranch, // counted loop Repeats[Arg1]: enter the body at pc+1 or leave to Arg2, by count, Min, Max and greediness
    RepeatNext,  // counted loop Repeats[Arg1]: fail an empty iteration past Min, else count it and jump to Arg2
    AssertMark,  // fail unless the position equals loop slot Arg1
}

/// <summary>A counted loop <c>{Min,Max}</c>. <paramref name="CountSlot"/> and
/// <paramref name="MarkSlot"/> index the loop slots after the capture slots;
/// <paramref name="MarkSlot"/> is -1 when the body cannot match empty.
/// <paramref name="Max"/> is -1 for an unbounded loop.</summary>
public readonly record struct RegexRepeat(int CountSlot, int MarkSlot, int Min, int Max, bool Greedy);

/// <summary>Flat instruction with up to two integer operands.</summary>
public readonly record struct RegexInst(RegexOp Op, int Arg1, int Arg2);
