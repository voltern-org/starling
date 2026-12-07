// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;

namespace Starling.Layout.Table;

internal readonly record struct TableBorderSegment(Rect Bounds, bool Vertical, Box.Box Owner, PropertyId Style, PropertyId Color)
{
    public Rect? Clip { get; init; }
}
