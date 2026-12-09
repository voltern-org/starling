// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>A 40×24 on/off switch. A tap raises <see cref="Toggled"/> and leaves <see cref="IsOn"/> to the
/// owner, which sets it once the change it starts has taken effect.</summary>
internal sealed class ToggleSwitch : Border
{
    private readonly BoxView _knob = new()
    {
        WidthRequest = 18,
        HeightRequest = 18,
        CornerRadius = 9,
        Color = Theme.Knob,
        HorizontalOptions = LayoutOptions.Start,
        VerticalOptions = LayoutOptions.Center,
        InputTransparent = true,
    };
    private readonly string _name;
    private bool _on;

    public event EventHandler? Toggled;

    /// <summary>Makes a switch that is off. Assistive technology reads <paramref name="name"/> and the
    /// state.</summary>
    public ToggleSwitch(string name)
    {
        _name = name;
        Content = _knob;
        WidthRequest = 40;
        HeightRequest = 24;
        Padding = 3;
        StrokeThickness = 0;
        StrokeShape = new RoundRectangle { CornerRadius = 12 };

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            if (IsEnabled)
            {
                Toggled?.Invoke(this, EventArgs.Empty);
            }
        };
        GestureRecognizers.Add(tap);
        Paint();
    }

    public bool IsOn
    {
        get => _on;
        set
        {
            _on = value;
            Paint();
        }
    }

    private void Paint()
    {
        BackgroundColor = _on ? Theme.SwitchOn : Theme.SwitchOff;
        _knob.TranslationX = _on ? 16 : 0;
        SemanticProperties.SetDescription(this, _on ? $"{_name} on" : $"{_name} off");
    }
}
