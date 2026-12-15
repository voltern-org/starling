// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Media;

/// <summary>WebVTT <c>DirectionSetting</c>: the cue's writing direction.</summary>
public enum DirectionSetting
{
    Unknown = 0,
    Horizontal,
    Rl,
    Lr,
}

/// <summary>WebVTT <c>LineAlignSetting</c>.</summary>
public enum LineAlignSetting
{
    Unknown = 0,
    Start,
    Center,
    End,
}

/// <summary>WebVTT <c>PositionAlignSetting</c>.</summary>
public enum PositionAlignSetting
{
    Unknown = 0,
    LineLeft,
    Center,
    LineRight,
    Auto,
}

/// <summary>WebVTT <c>AlignSetting</c>.</summary>
public enum AlignSetting
{
    Unknown = 0,
    Start,
    Center,
    End,
    Left,
    Right,
}

/// <summary>WebVTT <c>ScrollSetting</c>.</summary>
public enum ScrollSetting
{
    Unknown = 0,
    None,
    Up,
}

/// <summary>WebVTT §7.1 <c>VTTCue</c>: a WebVTT cue made by script or by the WebVTT parser.</summary>
public sealed class VttCue(double startTime, double endTime, string text) : TextTrackCue(startTime, endTime)
{
    private double? _position;
    private double _size = 100;

    public VttRegion? Region { get; set; }

    public DirectionSetting Vertical { get; set; } = DirectionSetting.Horizontal;

    public bool SnapToLines { get; set; } = true;

    /// <summary>The cue line, or null for <c>auto</c>.</summary>
    public double? Line { get; set; }

    public LineAlignSetting LineAlign { get; set; } = LineAlignSetting.Start;

    /// <summary>The cue position as a percentage, or null for <c>auto</c>. Throws <c>IndexSizeError</c> outside
    /// 0 to 100.</summary>
    public double? Position
    {
        get => _position;
        set => _position = value is { } percent ? Percentage(percent, "position") : null;
    }

    public PositionAlignSetting PositionAlign { get; set; } = PositionAlignSetting.Auto;

    /// <summary>The cue size as a percentage. Throws <c>IndexSizeError</c> outside 0 to 100.</summary>
    public double Size
    {
        get => _size;
        set => _size = Percentage(value, "size");
    }

    public AlignSetting Align { get; set; } = AlignSetting.Center;

    public string Text { get; set; } = text;

    internal static double Percentage(double value, string member)
        => value is >= 0 and <= 100
            ? value
            : throw DomException.Create("IndexSizeError", $"The '{member}' value {value} is outside the range [0, 100].");
}

/// <summary>WebVTT §7.2 <c>VTTRegion</c>: a WebVTT region. Percentages throw <c>IndexSizeError</c> outside 0 to
/// 100.</summary>
public sealed class VttRegion
{
    private double _width = 100;
    private double _regionAnchorX;
    private double _regionAnchorY = 100;
    private double _viewportAnchorX;
    private double _viewportAnchorY = 100;

    public string RegionId { get; set; } = "";

    public double Width
    {
        get => _width;
        set => _width = VttCue.Percentage(value, "width");
    }

    /// <summary>A WebVTT <c>unsigned long</c>, stored as its 32 bits.</summary>
    public int Lines { get; set; } = 3;

    public double RegionAnchorX
    {
        get => _regionAnchorX;
        set => _regionAnchorX = VttCue.Percentage(value, "regionAnchorX");
    }

    public double RegionAnchorY
    {
        get => _regionAnchorY;
        set => _regionAnchorY = VttCue.Percentage(value, "regionAnchorY");
    }

    public double ViewportAnchorX
    {
        get => _viewportAnchorX;
        set => _viewportAnchorX = VttCue.Percentage(value, "viewportAnchorX");
    }

    public double ViewportAnchorY
    {
        get => _viewportAnchorY;
        set => _viewportAnchorY = VttCue.Percentage(value, "viewportAnchorY");
    }

    public ScrollSetting Scroll { get; set; } = ScrollSetting.None;
}
