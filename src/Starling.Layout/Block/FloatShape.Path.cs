// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Values;

namespace Starling.Layout.Block;

internal sealed partial class FloatShape
{
    private static FloatShape? Path(Projection projection, double margin, Rect reference, CssPathShape shape)
    {
        var edges = new List<Boundary>();
        var top = double.PositiveInfinity;
        var bottom = double.NegativeInfinity;
        var current = Vector2.Zero;
        var start = current;
        var lastControl = current;
        char previous = 'Z';
        foreach (var segment in shape.Segments)
        {
            var args = segment.Arguments;
            var offset = char.IsLower(segment.Command) ? current : Vector2.Zero;
            Vector2 Pair(int i) => offset + new Vector2((float)args[i], (float)args[i + 1]);
            var command = char.ToUpperInvariant(segment.Command);
            switch (command)
            {
                case 'M':
                    Close();
                    current = start = Pair(0);
                    break;
                case 'Z':
                    Close();
                    break;
                case 'L':
                    LineTo(Pair(0));
                    break;
                case 'H':
                    LineTo(new Vector2(offset.X + (float)args[0], current.Y));
                    break;
                case 'V':
                    LineTo(new Vector2(current.X, offset.Y + (float)args[0]));
                    break;
                case 'S':
                case 'C':
                    var c1 = command == 'C' ? Pair(0) : previous is 'C' or 'S' ? 2 * current - lastControl : current;
                    lastControl = Pair(args.Count - 4);
                    Cubic(current, c1, lastControl, Pair(args.Count - 2), 0);
                    break;
                case 'Q':
                case 'T':
                    lastControl = command == 'Q' ? Pair(0) : previous is 'Q' or 'T' ? 2 * current - lastControl : current;
                    var end = Pair(args.Count - 2);
                    Cubic(current, Vector2.Lerp(current, lastControl, 2f / 3), Vector2.Lerp(end, lastControl, 2f / 3), end, 0);
                    break;
                default:
                    return null;
            }
            previous = command;
        }
        Close();

        var boundary = edges.ToArray();
        var bounds = boundary.Length == 0 ? default : new Rect(0, top, 0, bottom - top);
        return new FloatShape(projection.Clip, margin, bounds, boundary, boundary);

        void Close()
        {
            if (current != start)
            {
                LineTo(start);
            }
        }

        void LineTo(Vector2 end)
        {
            var (x1, y1) = projection.Point(reference.X + current.X, reference.Y + current.Y);
            var (x2, y2) = projection.Point(reference.X + end.X, reference.Y + end.Y);
            edges.Add(y1 <= y2 ? new Segment(x1, y1, x2, y2) : new Segment(x2, y2, x1, y1));
            top = Math.Min(top, Math.Min(y1, y2));
            bottom = Math.Max(bottom, Math.Max(y1, y2));
            current = end;
        }

        void Cubic(Vector2 a, Vector2 b, Vector2 c, Vector2 d, int depth)
        {
            // Control points of a straight segment under the same parameterization.
            // Their separation bounds the error of replacing the cubic by its chord.
            const float toleranceSquared = 1f / (64 * 64);
            if (depth >= 10 || (Vector2.DistanceSquared(b, Vector2.Lerp(a, d, 1f / 3)) <= toleranceSquared
                && Vector2.DistanceSquared(c, Vector2.Lerp(a, d, 2f / 3)) <= toleranceSquared))
            {
                LineTo(d);
                return;
            }

            var ab = (a + b) / 2;
            var bc = (b + c) / 2;
            var cd = (c + d) / 2;
            var left = (ab + bc) / 2;
            var right = (bc + cd) / 2;
            var mid = (left + right) / 2;
            Cubic(a, ab, left, mid, depth + 1);
            Cubic(mid, right, cd, d, depth + 1);
        }
    }
}
