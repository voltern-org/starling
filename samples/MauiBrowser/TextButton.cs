// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>A button with a text label, an optional leading icon and a hover fill.</summary>
internal sealed class TextButton : Border
{
    private readonly Label _label;
    private readonly Microsoft.Maui.Controls.Shapes.Path? _icon;
    private Color _fill = Colors.Transparent;
    private bool _hovered;

    public event EventHandler? Clicked;

    /// <summary>Makes a button with no fill and no outline until <see cref="SetColors"/>. A null
    /// <paramref name="icon"/> draws no icon.</summary>
    public TextButton(string text, Icon? icon, double fontSize)
    {
        _label = new Label
        {
            Text = text,
            FontFamily = Theme.Sans,
            FontSize = fontSize,
            TextColor = Theme.Text,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            InputTransparent = true,
        };
        if (icon is null)
        {
            Content = _label;
        }
        else
        {
            _icon = Icons.Make(icon, Theme.Text);
            var row = new HorizontalStackLayout
            {
                Spacing = 8,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                InputTransparent = true,
            };
            row.Add(_icon);
            row.Add(_label);
            Content = row;
        }

        StrokeThickness = 1;
        Stroke = Colors.Transparent;
        StrokeShape = new RoundRectangle { CornerRadius = 8 };
        BackgroundColor = _fill;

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
        pointer.PointerEntered += (_, _) =>
        {
            _hovered = true;
            Paint();
        };
        pointer.PointerExited += (_, _) =>
        {
            _hovered = false;
            Paint();
        };
        GestureRecognizers.Add(pointer);
    }

    public string Text
    {
        get => _label.Text;
        set => _label.Text = value;
    }

    public FontAttributes FontAttributes
    {
        get => _label.FontAttributes;
        set => _label.FontAttributes = value;
    }

    /// <summary>Sets the fill, the 1 px outline and the color of the text and icon.</summary>
    public void SetColors(Color fill, Color outline, Color text)
    {
        _fill = fill;
        Stroke = outline;
        _label.TextColor = text;
        if (_icon is not null)
        {
            _icon.Stroke = text;
        }

        Paint();
    }

    private void Paint()
    {
        if (!_hovered || !IsEnabled)
        {
            BackgroundColor = _fill;
            return;
        }

        BackgroundColor = _fill.Alpha == 0 ? Theme.Hover : _fill.AddLuminosity(0.04f);
    }
}
