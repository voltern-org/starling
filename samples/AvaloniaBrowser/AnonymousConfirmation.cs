// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Starling.Samples.AvaloniaBrowser;

/// <summary>Asks before the MCP server serves anonymous clients. Place it over the window below the toolbar.</summary>
internal sealed class AnonymousConfirmation : Border
{
    private static readonly string[] s_scope =
    [
        "Drive the page",
        "Read form values, including passwords",
        "Act on signed-in sites",
    ];

    private readonly Button _cancel = new() { Content = "Cancel", Classes = { "text", "primary" }, Padding = new Thickness(16, 0) };
    private TaskCompletionSource<bool>? _answer;

    public AnonymousConfirmation()
    {
        IsVisible = false;
        // The scrim takes the pointer, so the page and the panel under it get none.
        Background = Palette.Scrim;

        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Icons.Make(Icons.Warning, Palette.Err),
                new TextBlock
                {
                    Text = "Allow anonymous MCP clients?",
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Palette.Text,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

        var scope = new StackPanel { Spacing = 4 };
        foreach (var item in s_scope)
        {
            scope.Children.Add(Text(item, Palette.Text));
        }
        var rows = new Grid { ColumnSpacing = 16, RowSpacing = 8, ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        Add(rows, Text("Clients", Palette.Caption), 0, 0);
        Add(rows, Text("Any process on this machine", Palette.Text), 0, 1);
        Add(rows, Text("Scope", Palette.Caption), 1, 0);
        Add(rows, scope, 1, 1);

        var allow = new Button { Content = "Allow anonymous", Classes = { "text", "danger" }, Padding = new Thickness(14, 0) };
        allow.Click += (_, _) => Answer(true);
        _cancel.Click += (_, _) => Answer(false);

        // The dialog hangs from the toolbar, so its edge runs down the sides and along the bottom only.
        Child = new Border
        {
            Width = 440,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Palette.Surface,
            BorderBrush = Palette.DialogEdge,
            BorderThickness = new Thickness(1, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            BoxShadow = BoxShadows.Parse("0 18 40 0 #80000000"),
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    heading,
                    rows,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 2, 0, 0),
                        Children = { allow, _cancel },
                    },
                },
            },
        };
    }

    /// <summary>Shows the question, or returns the open one. The task is true when the user allows anonymous
    /// clients.</summary>
    public Task<bool> AskAsync()
    {
        if (_answer is null)
        {
            _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IsVisible = true;
            // Cancel is the default, so Enter does not widen access.
            _cancel.Focus();
        }
        return _answer.Task;
    }

    private void Answer(bool allowed)
    {
        IsVisible = false;
        var answer = _answer;
        _answer = null;
        answer?.SetResult(allowed);
    }

    private static void Add(Grid grid, Control child, int row, int column)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    private static TextBlock Text(string text, IBrush color) => new() { Text = text, FontSize = 13, Foreground = color };
}
