// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Automation;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Starling.Samples.AvaloniaBrowser;

/// <summary>
/// The URL well. At rest it shows the address in segments: faint scheme, full host, muted path. The editor sits
/// under that text, so a click focuses it.
/// </summary>
internal sealed class AddressBar : Border
{
    private readonly Border _well;
    private readonly TextBox _editor = new() { Classes = { "address" }, FontFamily = Palette.Mono, FontSize = 13 };
    private readonly TextBlock _display = new()
    {
        FontFamily = Palette.Mono,
        FontSize = 13,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
    };
    private readonly Path _lock = Icons.Make(Icons.Lock, Palette.Accent);
    private readonly Path _shield = Icons.Make(Icons.Shield, Palette.Muted);
    private string _url = "";
    private bool _hovered;

    /// <summary>Raised with the trimmed editor text when the user presses Enter.</summary>
    public event Action<string>? Submitted;

    /// <summary>Raised when the user leaves the editor with Escape.</summary>
    public event Action? Cancelled;

    public AddressBar()
    {
        AutomationProperties.SetName(_editor, "Address");
        var security = new Panel { Width = 38, Children = { _lock, _shield } };
        var text = new Panel { Margin = new Thickness(4, 0, 10, 0), Children = { _editor, _display } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("38,*") };
        row.Children.Add(security);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        _well = new Border
        {
            Height = 38,
            CornerRadius = new CornerRadius(10),
            Background = Palette.Surface,
            BorderThickness = new Thickness(1),
            Child = row,
        };
        _well.PointerEntered += (_, _) => { _hovered = true; Show(); };
        _well.PointerExited += (_, _) => { _hovered = false; Show(); };
        // A click anywhere in the well, such as on the security icon, edits the address.
        _well.PointerPressed += (_, e) =>
        {
            if (!_editor.IsFocused)
            {
                BeginEdit();
                e.Handled = true;
            }
        };

        Padding = new Thickness(3);
        CornerRadius = new CornerRadius(13);
        Child = _well;

        _editor.GotFocus += (_, _) =>
        {
            Show();
            _editor.SelectAll();
        };
        _editor.LostFocus += (_, _) =>
        {
            _editor.Text = _url;
            Show();
        };
        _editor.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        Show();
    }

    public void BeginEdit()
    {
        _editor.Focus(NavigationMethod.Pointer);
        _editor.SelectAll();
    }

    /// <summary>Shows the committed address. Leaves the editor alone while the user is typing.</summary>
    public void SetUrl(string url)
    {
        if (url == _url)
        {
            return;
        }
        _url = url;
        _display.Inlines = Segments(url);
        if (!_editor.IsFocused)
        {
            _editor.Text = url;
        }
        Show();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                if ((_editor.Text ?? "").Trim() is { Length: > 0 } text)
                {
                    Submitted?.Invoke(text);
                }
                break;
            case Key.Escape:
                e.Handled = true;
                Cancelled?.Invoke();
                break;
        }
    }

    private void Show()
    {
        var editing = _editor.IsFocused;
        // At rest the editor's text is invisible under the segmented display, so the layout never jumps.
        var resting = !editing && _url.Length > 0;
        _editor.Opacity = resting ? 0 : 1;
        _display.IsVisible = resting;
        Background = editing ? Palette.AccentBg : Brushes.Transparent;
        _well.BorderBrush = editing ? Palette.Accent : _hovered ? Palette.Strong : Palette.Hair;
        var secure = _url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        _lock.IsVisible = _url.Length > 0 && secure;
        _shield.IsVisible = _url.Length > 0 && !secure;
    }

    private static InlineCollection Segments(string url)
    {
        var inlines = new InlineCollection();
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0 || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            inlines.Add(new Run(url) { Foreground = Palette.Text });
            return inlines;
        }

        schemeEnd += 3;
        var authorityEnd = url.AsSpan(schemeEnd).IndexOfAny("/?#");
        authorityEnd = authorityEnd < 0 ? url.Length : schemeEnd + authorityEnd;
        var path = url[authorityEnd..];
        inlines.Add(new Run(url[..schemeEnd]) { Foreground = Palette.Faint });
        inlines.Add(new Run(url[schemeEnd..authorityEnd]) { Foreground = Palette.Text });
        inlines.Add(new Run(path == "/" ? "" : path) { Foreground = Palette.Muted });
        return inlines;
    }
}
