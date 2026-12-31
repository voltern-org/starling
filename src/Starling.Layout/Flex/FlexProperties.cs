namespace Starling.Layout.Flex;

internal readonly record struct FlexAxes(bool MainIsHorizontal, bool MainIsReversed, bool CrossIsReversed);

[Flags]
internal enum FlexLineEdge : byte
{
    None = 0,
    First = 1,
    Last = 2,
}

internal enum FlexWrap : byte
{
    NoWrap,
    Wrap,
    WrapReverse,
}

internal enum JustifyContent : byte
{
    FlexStart,
    FlexEnd,
    Center,
    SpaceBetween,
    SpaceAround,
    SpaceEvenly,
}

internal enum AlignItems : byte
{
    Stretch,
    FlexStart,
    FlexEnd,
    Center,
    // Logical start and end keep their sides under wrap-reverse.
    Start,
    End,
    SelfStart,
    SelfEnd,
    Baseline,
    LastBaseline,
}

/// <summary>
/// <c>align-content</c> — distribution of flex lines along the cross axis in
/// a multi-line container (CSS Flexbox §8.4). The initial <c>normal</c>
/// behaves as <see cref="Stretch"/> in flex containers.
/// </summary>
internal enum AlignContent : byte
{
    Stretch,
    FlexStart,
    FlexEnd,
    Center,
    // Logical start and end keep their sides under wrap-reverse.
    Start,
    End,
    SpaceBetween,
    SpaceAround,
    SpaceEvenly,
}

internal readonly record struct FlexAlignment<T>(T Value, T Overflow) where T : struct, Enum
{
    public T Resolve(double free) => free < 0 ? Overflow : Value;
}

internal readonly record struct FlexContainerProps(
    FlexAxes Axes,
    FlexWrap Wrap,
    FlexAlignment<JustifyContent> Justify,
    FlexAlignment<AlignItems> Align,
    FlexAlignment<AlignContent> ContentAlign,
    double MainGap,
    double CrossGap)
{
    public required int BalanceLines { get; init; }
    public required bool VerticalWriting { get; init; }
    public bool IsWrap => Wrap is FlexWrap.Wrap or FlexWrap.WrapReverse;
}

/// <summary>
/// Per-child flex item properties. The layout resolves the flex basis in
/// the item's main axis. <see cref="AlignSelf"/> is <c>null</c> for <c>auto</c> (take
/// the container's <c>align-items</c>), else the per-item override
/// (CSS Flexbox §8.3).
/// </summary>
internal readonly record struct FlexItemProps(
    double Grow,
    double Shrink,
    int Order,
    FlexAlignment<AlignItems>? AlignSelf);
