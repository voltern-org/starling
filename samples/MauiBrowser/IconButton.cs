// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>A square chrome button with hover and press fills and a dimmed disabled state.</summary>
internal sealed class IconButton : Border
{
    private Microsoft.Maui.Controls.Shapes.Path _icon;
    private bool _hovered;
    private bool _on;
    private bool _expanded;

    public event EventHandler? Clicked;

    public IconButton(Icon icon, string name)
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

    /// <summary>Draws the icon in the accent color.</summary>
    public bool IsOn
    {
        get => _on;
        set
        {
            _on = value;
            _icon.Stroke = value ? Theme.Accent : Theme.Text2;
        }
    }

    /// <summary>Fills the button in the accent tint, for a button whose panel is open.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            _expanded = value;
            Paint();
        }
    }

    public void SetIcon(Icon icon, string name)
    {
        _icon = Icons.Make(icon, _on ? Theme.Accent : Theme.Text2);
        Content = _icon;
        SemanticProperties.SetDescription(this, name);
    }

    private void Paint()
        => BackgroundColor = _expanded ? Theme.AccentBg : IsEnabled && _hovered ? Theme.Hover : Colors.Transparent;
}
