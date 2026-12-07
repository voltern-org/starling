// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>Absolute line and Bézier commands in a CSS shape() contour.</summary>
public sealed record CssCommandShape : CssBasicShape
{
    private CssCommandShape(CssFillRule rule, CssShapePosition start, IReadOnlyList<Command> commands)
        => (Rule, Start, Commands) = (rule, start, commands);

    public CssFillRule Rule { get; }
    private CssShapePosition Start { get; }
    private IReadOnlyList<Command> Commands { get; }

    private abstract record Command;
    private sealed record Close : Command;
    private sealed record Move(CssShapePosition End) : Command;
    private sealed record Line(CssShapePosition End) : Command;
    private sealed record Curve(CssShapePosition End, CssShapePosition First, CssShapePosition? Second) : Command;

    internal static CssCommandShape? Parse(IReadOnlyList<CssValue> groups)
    {
        if (groups.Count < 2 || groups[0] is not CssValueList header)
        {
            return null;
        }

        var terms = header.Values;
        var rule = CssFillRule.Nonzero;
        var offset = 0;
        if (terms.Count > 0 && terms[0] is CssKeyword { Name: "evenodd" or "nonzero" } fill)
        {
            rule = fill.Name == "evenodd" ? CssFillRule.EvenOdd : CssFillRule.Nonzero;
            offset++;
        }

        if (terms.Count != offset + 3 || terms[offset] is not CssKeyword { Name: "from" }
            || Position(terms, offset + 1) is not { } start)
        {
            return null;
        }

        var commands = new List<Command>(groups.Count - 1);
        for (var i = 1; i < groups.Count; i++)
        {
            var group = groups[i];
            if (group is CssKeyword { Name: "close" })
            {
                commands.Add(new Close());
                continue;
            }

            if (group is not CssValueList { Values: var args } || args.Count < 4
                || args[0] is not CssKeyword op || args[1] is not CssKeyword { Name: "to" }
                || Position(args, 2) is not { } end)
            {
                return null;
            }

            switch (op.Name)
            {
                case "move" when args.Count == 4:
                    commands.Add(new Move(end));
                    break;
                case "line" when args.Count == 4:
                    commands.Add(new Line(end));
                    break;
                case "curve" when args.Count is 7 or 10 && args[4] is CssKeyword { Name: "with" }
                    && Position(args, 5) is { } first:
                    CssShapePosition? second = null;
                    if (args.Count == 10 && (args[7] is not CssKeyword { Name: "/" } || (second = Position(args, 8)) is null))
                    {
                        return null;
                    }
                    commands.Add(new Curve(end, first, second));
                    break;
                default:
                    return null;
            }
        }

        return new CssCommandShape(rule, start, commands);
    }

    private static CssShapePosition? Position(IReadOnlyList<CssValue> args, int i)
        => CssBasicShapeParser.TryParseLengthPercentage(args[i], out var x)
            && CssBasicShapeParser.TryParseLengthPercentage(args[i + 1], out var y) ? new(x, y) : null;

    internal override CssBasicShape MapLengths(Func<CssLengthPercentage, CssLengthPercentage> map)
    {
        CssShapePosition Apply(CssShapePosition p)
        {
            var x = map(p.X);
            var y = map(p.Y);
            return ReferenceEquals(x, p.X) && ReferenceEquals(y, p.Y) ? p : new(x, y);
        }

        var start = Apply(Start);
        Command[]? mapped = null;
        for (var i = 0; i < Commands.Count; i++)
        {
            var command = Commands[i];
            var updated = command switch
            {
                Move m when Apply(m.End) is var end && end != m.End => new Move(end),
                Line l when Apply(l.End) is var end && end != l.End => new Line(end),
                Curve c => MapCurve(c),
                _ => command,
            };
            if (!ReferenceEquals(updated, command))
            {
                mapped ??= Commands.ToArray();
                mapped[i] = updated;
            }
        }
        return start == Start && mapped is null ? this : new CssCommandShape(Rule, start, mapped ?? Commands);

        Curve MapCurve(Curve c)
        {
            var end = Apply(c.End);
            var first = Apply(c.First);
            var second = c.Second is null ? null : Apply(c.Second);
            return end == c.End && first == c.First && second == c.Second ? c : new(end, first, second);
        }
    }

    public CssPathShape ResolvePath(double width, double height, Func<CssLengthPercentage, double, double> resolve)
    {
        double X(CssShapePosition p) => resolve(p.X, width);
        double Y(CssShapePosition p) => resolve(p.Y, height);
        var path = new List<CssPathSegment>(Commands.Count + 1) { new('M', [X(Start), Y(Start)]) };
        foreach (var command in Commands)
        {
            path.Add(command switch
            {
                Move m => new('M', [X(m.End), Y(m.End)]),
                Line l => new('L', [X(l.End), Y(l.End)]),
                Curve { Second: { } s } c => new('C', [X(c.First), Y(c.First), X(s), Y(s), X(c.End), Y(c.End)]),
                Curve c => new('Q', [X(c.First), Y(c.First), X(c.End), Y(c.End)]),
                Close => new('Z', []),
                _ => throw new InvalidOperationException(),
            });
        }
        return new CssPathShape(Rule, path);
    }

    public override string ToString()
    {
        var parts = Commands.Select(command => command switch
        {
            Move m => $"move to {m.End}",
            Line l => $"line to {l.End}",
            Curve c => $"curve to {c.End} with {c.First}" + (c.Second is { } s ? $" / {s}" : ""),
            _ => "close",
        });
        return $"shape({(Rule == CssFillRule.EvenOdd ? "evenodd " : "")}from {Start}, {string.Join(", ", parts)})";
    }
}
