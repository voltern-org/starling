// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>A square chrome button with hover and press fills and a dimmed disabled state.</summary>
internal sealed class IconButton : Border
{
    private readonly Microsoft.Maui.Controls.Shapes.Path _icon;
    private bool _hovered;
    private bool _on;

    public event EventHandler? Clicked;

    public IconButton(string icon, string name)
    {
        _icon = Icons.Make(icon, Theme.Text2);
        Content = _icon;
        WidthRequest = 34;
        HeightRequest = 34;
        StrokeThickness = 0;
        StrokeShape = new RoundRectangle { CornerRadius = 9 };
        BackgroundColor = Colors.Transparent;
        SemanticProperties.SetDescription(this, name);

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            if (IsEnabled)
            {
                Clicked?.Invoke(this, EventArgs.Empty);
            }
        };
        GestureRecognizers.Add(tap);

        var pointer = new PointerGestureRecognizer();
        pointer.PointerEntered += (_, _) => { _hovered = true; Paint(); };
        pointer.PointerExited += (_, _) => { _hovered = false; Paint(); };
        pointer.PointerPressed += (_, _) => BackgroundColor = IsEnabled ? Theme.Press : Colors.Transparent;
        pointer.PointerReleased += (_, _) => Paint();
        GestureRecognizers.Add(pointer);

        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsEnabled))
            {
                Opacity = IsEnabled ? 1 : 0.35;
                Paint();
            }
        };
    }

    /// <summary>A toggle that is on draws in the accent color.</summary>
    public bool IsOn
    {
        get => _on;
        set
        {
            _on = value;
            _icon.Stroke = value ? Theme.Accent : Theme.Text2;
            Paint();
        }
    }

    public void SetIcon(string icon, string name)
    {
        _icon.Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString(icon)!;
        SemanticProperties.SetDescription(this, name);
    }

    private void Paint()
        => BackgroundColor = _on ? Theme.AccentBg : IsEnabled && _hovered ? Theme.Hover : Colors.Transparent;
}
