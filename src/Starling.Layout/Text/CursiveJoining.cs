// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Text;

internal readonly record struct CursiveJoining(int Value)
{
    public bool IsCursive => (Value & 64) != 0;
    public bool ConnectsTo(CursiveJoining next) => (Value & 16) != 0 && (next.Value & 1) != 0;

    public static CursiveJoining Of(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !text.ContainsAnyExceptInRange((char)0, (char)0x02ff))
        {
            return default;
        }
        var changes = JoiningData.Changes;
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.JoiningEdges(text, changes) is { } edges)
        {
            return new(edges);
        }
#endif
        var first = -1;
        var last = 0;
        var cursive = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var index = changes.BinarySearch((rune.Value << 3) | 7);
            var kind = changes[index < 0 ? ~index - 1 : index] & 7;
            if (kind == 4)
            {
                continue;
            }
            if (first < 0)
            {
                first = kind;
            }
            last = kind;
            cursive |= kind != 0 && rune.Value != 0x200d;
        }

        return first < 0 ? default : new(first | (last << 3) | (cursive ? 64 : 0));
    }
}
