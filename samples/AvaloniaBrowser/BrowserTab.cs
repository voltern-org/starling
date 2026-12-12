// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Starling.Engine;

namespace Starling.Samples.AvaloniaBrowser;

internal sealed class BrowserTab : Grid, IAsyncDisposable
{
    // Busy spells that end and restart within this window keep one bar running instead of flickering.
    private static readonly TimeSpan LoadingBarHideDelay = TimeSpan.FromMilliseconds(180);

    private readonly BrowserHost _host;
    private readonly Button _back = ChromeButton(Icons.Back, "Back");
    private readonly Button _forward = ChromeButton(Icons.Forward, "Forward");
    private readonly Button _reload = ChromeButton(Icons.Reload, "Reload");
    private readonly Button _mcp = ChromeButton(Icons.Mcp, "MCP server");
    private readonly AddressBar _address = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly PageView _page = new();
    private readonly ProgressBar _loadingBar = new()
    {
        Classes = { "loading" },
        IsIndeterminate = true,
        IsVisible = false,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly DispatcherTimer _hideLoadingBar = new() { Interval = LoadingBarHideDelay };
    private readonly TextBlock _error = new()
    {
        FontFamily = Palette.Mono,
        FontSize = 12,
        Foreground = Palette.Err,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(16, 8),
    };
    private readonly AnonymousConfirmation _confirmation = new();
    private readonly McpPanel _panel;
    private PageInput? _firstLoad;
    private ShownState _state = ShownState.NoPage;
    private bool _loading;
    private bool _busy;
    private string? _loadError;
    private string? _mcpError;

    public event Action<string>? TitleChanged;

    public BrowserTab(BrowserHost host)
    {
        _host = host;
        AttachedToVisualTree += (_, _) => _host.Send(new PageInput.Visibility(PageVisibility.Visible));
        DetachedFromVisualTree += (_, _) => _host.Send(new PageInput.Visibility(PageVisibility.Hidden));
        _panel = new McpPanel(_host, _confirmation.AskAsync);
        _back.IsEnabled = false;
        _forward.IsEnabled = false;
        _reload.IsEnabled = false;
        AutomationProperties.SetName(_loadingBar, "Loading");

        var nav = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _back, _forward, _reload },
        };
        var toolbar = new Grid
        {
            Height = 58,
            Margin = new Thickness(16, 0),
            ColumnSpacing = 14,
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        };
        Place(toolbar, nav, 0, 0);
        Place(toolbar, _address, 0, 1);
        Place(toolbar, _mcp, 0, 2);

        var errorRow = new Border { Child = _error, IsVisible = false };
        var pageArea = new Panel { Children = { _page, _loadingBar } };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Place(content, pageArea, 0, 0);
        Place(content, _panel, 0, 1);

        RowDefinitions = new RowDefinitions("Auto,Auto,*");
        Place(this, toolbar, 0, 0);
        Place(this, errorRow, 1, 0);
        Place(this, content, 2, 0);
        Place(this, _confirmation, 1, 0);
        Grid.SetRowSpan(_confirmation, 2);

        _back.Click += (_, _) => _host.Send(new PageInput.Back());
        _forward.Click += (_, _) => _host.Send(new PageInput.Forward());
        _reload.Click += (_, _) =>
        {
            if (PageLoading)
            {
                _host.Stop();
            }
            else
            {
                _host.Send(new PageInput.Reload());
            }
        };
        _address.Submitted += Navigate;
        _address.Cancelled += () => _page.Focus();
        _mcp.Click += (_, _) => SetPanelOpen(!_panel.IsVisible);
        _panel.CloseRequested += () => SetPanelOpen(false);
        _panel.ErrorChanged += message =>
        {
            _mcpError = message;
            ShowError(errorRow);
        };
        _hideLoadingBar.Tick += (_, _) =>
        {
            _hideLoadingBar.Stop();
            _loadingBar.IsVisible = false;
        };

        _page.Input += _host.Send;
        // The engine drops a navigation made before the view has its size, so the start URL waits for one.
        _page.SizeChanged += (_, e) =>
        {
            if (_firstLoad is { } load && e.NewSize.Width >= 1 && e.NewSize.Height >= 1)
            {
                _firstLoad = null;
                _host.Send(load);
            }
        };
        _host.StatusChanged += status =>
        {
            Show(status);
            ShowError(errorRow);
        };
        _host.StateChanged += Show;
        _host.Rendered += _page.Present;
        _host.CursorChanged += _page.SetCursor;
        _host.BusyChanged += busy =>
        {
            _busy = busy;
            ShowLoadControls();
        };
        _host.Copied += text => _ = _page.CopyToClipboardAsync(text);
        _host.McpChanged += status => _mcp.Content = Icons.Make(Icons.Mcp, status is McpStatus.On ? Palette.Accent : Palette.Text2);

        _mcpError = _host.McpTokenError is { } tokenError ? $"MCP server: {tokenError}" : null;
        ShowError(errorRow);
    }

    /// <summary>True while a load call runs or the shown page has not fired load.</summary>
    private bool PageLoading => _loading || _state.Loading;

    public void StartMcp() => _ = _panel.SetServerAsync(true);

    public void FocusContent()
    {
        if (_firstLoad is null && !PageLoading && _state.Url.Length == 0)
        {
            _address.BeginEdit();
        }
        else
        {
            _page.Focus();
        }
    }

    public void Navigate(string text)
    {
        var url = ToUrl(text);
        Open(url, new PageInput.Navigate(url));
    }

    public void Navigate(TabNavigation request)
    {
        var load = new PageInput.OpenTab(request);
        if (request.Background)
        {
            _address.SetUrl(request.Url);
            _host.Send(new PageInput.Visibility(PageVisibility.Hidden));
            _host.Send(load);
            return;
        }

        Open(request.Url, load);
    }

    public ValueTask DisposeAsync()
    {
        _panel.Detach();
        _hideLoadingBar.Stop();
        _page.Present(null, 1);
        return _host.DisposeAsync();
    }

    private void Open(string url, PageInput load)
    {
        _page.Focus();
        _address.SetUrl(url);
        if (_page.Bounds.Width < 1 || _page.Bounds.Height < 1)
        {
            _firstLoad = load;
        }
        else
        {
            _host.Send(load);
        }
    }

    private void SetPanelOpen(bool open)
    {
        _mcp.Classes.Set("selected", open);
        if (open)
        {
            _panel.Open();
        }
        else
        {
            _panel.Close();
        }
    }

    private void Show(LoadStatus status)
    {
        _loading = status is LoadStatus.Loading;
        _loadError = status is LoadStatus.Failed failed ? failed.Message : null;
        // A stopped first load has no page to go back to, so the typed address stays.
        if (status is LoadStatus.Idle && _state.Url.Length > 0)
        {
            _address.SetUrl(_state.Url);
        }
        ShowLoadControls();
    }

    private void Show(ShownState state)
    {
        _state = state;
        _back.IsEnabled = state.CanGoBack;
        _forward.IsEnabled = state.CanGoForward;
        ShowLoadControls();
        // During a load the bar keeps the address the user asked for.
        if (!_loading)
        {
            _address.SetUrl(state.Url);
        }
        var title = state.Title.Trim();
        TitleChanged?.Invoke(title.Length > 0 ? title : state.Url);
    }

    private void ShowLoadControls()
    {
        if (PageLoading || _busy)
        {
            _hideLoadingBar.Stop();
            _loadingBar.IsVisible = true;
        }
        else if (_loadingBar.IsVisible && !_hideLoadingBar.IsEnabled)
        {
            _hideLoadingBar.Start();
        }
        var loading = PageLoading;
        _reload.Content = Icons.Make(loading ? Icons.Stop : Icons.Reload, Palette.Text2);
        AutomationProperties.SetName(_reload, loading ? "Stop" : "Reload");
        ToolTip.SetTip(_reload, loading ? "Stop" : "Reload");
        _reload.IsEnabled = loading || _state.Url.Length > 0;
    }

    private void ShowError(Border row)
    {
        _error.Text = _mcpError ?? _loadError ?? "";
        row.IsVisible = _error.Text.Length > 0;
    }

    // Text without a scheme is taken as an https address. Absolute file paths become file URLs.
    private static string ToUrl(string text)
    {
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }
        if (Path.IsPathFullyQualified(text))
        {
            return new Uri(text).AbsoluteUri;
        }
        return "https://" + text;
    }

    private static void Place(Grid grid, Control child, int row, int column)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    public static Button ChromeButton(Icon icon, string name)
    {
        var button = new Button { Classes = { "chrome" }, Content = Icons.Make(icon, Palette.Text2), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }
}
