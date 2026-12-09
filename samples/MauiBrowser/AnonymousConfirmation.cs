// SPDX-License-Identifier: Apache-2.0
using Microsoft.Maui.Controls.Shapes;

namespace Starling.Samples.MauiBrowser;

/// <summary>Asks before the MCP server serves anonymous clients. Place it over the window below the toolbar.</summary>
internal sealed class AnonymousConfirmation : Grid
{
    private static readonly string[] s_scope =
    [
        "Drive the page",
        "Read form values, including passwords",
        "Act on signed-in sites",
    ];

    private TaskCompletionSource<bool>? _answer;

    public AnonymousConfirmation()
    {
        IsVisible = false;
        BackgroundColor = Theme.Scrim;
        // With a recognizer the scrim takes the pointer, so the page and the sidebar under it get none.
        GestureRecognizers.Add(new TapGestureRecognizer());

        var title = new Label
        {
            Text = "Allow anonymous MCP clients?",
            FontFamily = Theme.Sans,
            FontSize = 15,
            FontAttributes = FontAttributes.Bold,
            TextColor = Theme.Text,
            VerticalOptions = LayoutOptions.Center,
        };
        SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level2);
        var heading = new HorizontalStackLayout { Spacing = 10 };
        heading.Add(Icons.Make(Icons.Warning, Theme.Err));
        heading.Add(title);

        var scope = new VerticalStackLayout { Spacing = 4 };
        foreach (var item in s_scope)
        {
            scope.Add(Text(item, Theme.Text));
        }
        var rows = new Grid
        {
            ColumnSpacing = 16,
            RowSpacing = 8,
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
            RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto)],
        };
        rows.Add(Text("Clients", Theme.Caption), 0, 0);
        rows.Add(Text("Any process on this Mac", Theme.Text), 1, 0);
        rows.Add(Text("Scope", Theme.Caption), 0, 1);
        rows.Add(scope, 1, 1);

        var allow = new TextButton("Allow anonymous", null, 13) { HeightRequest = 32, Padding = new Thickness(14, 0) };
        allow.SetColors(Colors.Transparent, Theme.ErrOutline, Theme.ErrText);
        allow.Clicked += (_, _) => Answer(true);
        var cancel = new TextButton("Cancel", null, 13)
        {
            HeightRequest = 32,
            Padding = new Thickness(16, 0),
            FontAttributes = FontAttributes.Bold,
        };
        cancel.SetColors(Theme.Accent, Colors.Transparent, Theme.OnAccent);
        cancel.Clicked += (_, _) => Answer(false);
        var actions = new HorizontalStackLayout
        {
            Spacing = 8,
            HorizontalOptions = LayoutOptions.End,
            Margin = new Thickness(0, 2, 0, 0),
        };
        actions.Add(allow);
        actions.Add(cancel);

        var body = new VerticalStackLayout { Spacing = 14, Padding = 20 };
        body.Add(heading);
        body.Add(rows);
        body.Add(actions);

        // The dialog hangs from the toolbar, so its edge runs down the sides and along the bottom only.
        Add(new Border
        {
            Content = new Border
            {
                Content = body,
                BackgroundColor = Theme.Surface,
                StrokeThickness = 0,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(0, 0, 11, 11) },
            },
            Padding = new Thickness(1, 0, 1, 1),
            BackgroundColor = Theme.DialogEdge,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(0, 0, 12, 12) },
            WidthRequest = 440,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Start,
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.5f, Radius = 20, Offset = new Point(0, 18) },
        });
    }

    /// <summary>Shows the question, or returns the open one. The task is true when the user allows anonymous
    /// clients.</summary>
    public Task<bool> AskAsync()
    {
        if (_answer is null)
        {
            _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IsVisible = true;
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

    private static Label Text(string text, Color color) => new()
    {
        Text = text,
        FontFamily = Theme.Sans,
        FontSize = 13,
        TextColor = color,
    };
}
