// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Starling.Engine;
using Starling.Net.Http.Cookies;

namespace Starling.Samples.AvaloniaBrowser;

internal sealed class BrowserWindow : Window
{
    private static readonly KeyModifiers s_command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly BrowserTabs<Tab> _tabs;
    private readonly CookieJar _cookies = new();
    private readonly Border _content = new();
    private readonly List<Task> _closingTabs = [];

    public BrowserWindow(string? startUrl)
    {
        Width = 1024;
        Height = 768 + 102;
        MinWidth = 360;
        MinHeight = 240;
        Background = Palette.Bg;
        FontFamily = Palette.Sans;

        var add = BrowserTab.ChromeButton(new Icon("M3 8h10M8 3v10", 16, 1.5), "New tab");
        add.Click += (_, _) => NewTab();
        var scroll = new ScrollViewer
        {
            Content = _strip,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            Margin = new Thickness(16, 8, 16, 2),
            ColumnSpacing = 4,
            Children = { scroll, add },
        };
        Grid.SetColumn(add, 1);
        row.SizeChanged += (_, e) => scroll.MaxWidth = Math.Max(0, e.NewSize.Width - 38);
        DockPanel.SetDock(row, Dock.Top);
        Content = new DockPanel { Children = { row, _content } };

        _tabs = new BrowserTabs<Tab>(CreateTab);
        ShowActive();
        if (!string.IsNullOrWhiteSpace(startUrl))
        {
            _tabs.Active.Page.Navigate(startUrl.Trim());
        }
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            _tabs.Active.Page.FocusContent();
            if (BrowserHost.StartsMcp)
            {
                _tabs.Active.Page.StartMcp();
            }
        };
        Closing += OnClosing;
    }

    private Tab CreateTab()
    {
        var tab = new Tab(new BrowserTab(new BrowserHost(_cookies, OpenTarget)));
        tab.SelectButton.Click += (_, _) =>
        {
            _tabs.Select(tab);
            ShowActive();
        };
        tab.CloseButton.Click += (_, _) => CloseTab(tab);
        tab.Page.TitleChanged += title =>
        {
            tab.Label.Text = title.Length == 0 ? "New tab" : title;
            ToolTip.SetTip(tab.SelectButton, tab.Label.Text);
            if (tab == _tabs.Active)
            {
                Title = tab.Label.Text;
            }
        };
        _strip.Children.Add(tab);
        return tab;
    }

    private void OpenTarget(TabNavigation request)
    {
        if (request.Background)
        {
            _tabs.OpenBackground().Page.Navigate(request);
            return;
        }

        _tabs.Open(request.Name);
        ShowActive();
        _tabs.Active.Page.Navigate(request);
    }

    private void NewTab()
    {
        _tabs.Open(null);
        ShowActive();
    }

    private void ShowActive()
    {
        var active = _tabs.Active;
        foreach (Tab tab in _strip.Children)
        {
            tab.Background = tab == active ? Palette.AccentBg : Palette.Surface;
            tab.Label.Foreground = tab == active ? Palette.AccentChipText : Palette.Text2;
        }
        Title = active.Label.Text;
        _content.Child = active.Page;
        active.Page.FocusContent();
        Dispatcher.UIThread.Post(() => active.BringIntoView(), DispatcherPriority.Loaded);
    }

    private async void CloseTab(Tab tab)
    {
        if (_tabs.HasSingleTab)
        {
            Close();
            return;
        }
        _strip.Children.Remove(tab);
        var closing = _tabs.CloseAsync(tab).AsTask();
        _closingTabs.Add(closing);
        ShowActive();
        await closing;
        _closingTabs.Remove(closing);
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // Keep the UI dispatcher alive until all session pumps have returned.
        e.Cancel = true;
        if (!IsEnabled)
        {
            return;
        }
        IsEnabled = false;
        _closingTabs.Add(_tabs.DisposeAsync().AsTask());
        await Task.WhenAll(_closingTabs);
        Closing -= OnClosing;
        Dispatcher.UIThread.Post(Close);
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        switch (e.Key, e.KeyModifiers)
        {
            case (Key.T, var modifiers) when modifiers == s_command:
                NewTab();
                break;
            case (Key.W, var modifiers) when modifiers == s_command:
                CloseTab(_tabs.Active);
                break;
            case (Key.Tab, KeyModifiers.Control):
            case (Key.Tab, KeyModifiers.Control | KeyModifiers.Shift):
                _tabs.Cycle(e.KeyModifiers == KeyModifiers.Control ? 1 : -1);
                ShowActive();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private sealed class Tab : Border, IAsyncDisposable
    {
        public BrowserTab Page { get; }
        public TextBlock Label { get; } = new() { Text = "New tab", FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        public Button CloseButton { get; } = BrowserTab.ChromeButton(Icons.Close, "Close tab");
        public Button SelectButton { get; }

        public Tab(BrowserTab page)
        {
            Page = page;
            Background = Palette.Surface;
            Label.Foreground = Palette.Text2;
            CornerRadius = new CornerRadius(8);
            SelectButton = new Button
            {
                Classes = { "chrome" },
                Width = 154,
                Padding = new Thickness(12, 0, 4, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Label,
            };
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { SelectButton, CloseButton } };
        }

        public ValueTask DisposeAsync() => Page.DisposeAsync();
    }
}
