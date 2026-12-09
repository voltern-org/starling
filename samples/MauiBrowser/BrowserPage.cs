// SPDX-License-Identifier: Apache-2.0
using Starling.Engine;

namespace Starling.Samples.MauiBrowser;

internal sealed class BrowserPage : ContentPage
{
    private readonly BrowserHost _host = new();
    private readonly IconButton _back = new(Icons.Back, "Back") { IsEnabled = false };
    private readonly IconButton _forward = new(Icons.Forward, "Forward") { IsEnabled = false };
    private readonly IconButton _reload = new(Icons.Reload, "Reload") { IsEnabled = false };
    private readonly IconButton _agent = new(Icons.Agent, "MCP server") { VerticalOptions = LayoutOptions.Center };
    private readonly IconButton _copyToken = new(Icons.Copy, "Copy MCP token") { VerticalOptions = LayoutOptions.Center };
    private readonly CheckBox _anonymous = new() { Color = Theme.Text2, VerticalOptions = LayoutOptions.Center };
    private readonly AddressBar _address = new();
    private readonly PageView _page = new() { BackgroundColor = Theme.Bg };
    private readonly Label _error = new()
    {
        FontFamily = Theme.Mono,
        FontSize = 12,
        TextColor = Theme.Err,
        Padding = new Thickness(16, 8),
        BackgroundColor = Theme.Bg,
        IsVisible = false,
    };
    private bool _loading;
    private bool _hasPage;
    private string? _loadError;
    private string? _mcpError;
    private bool _confirmingAnonymous;

    public BrowserPage()
    {
        BackgroundColor = Theme.Bg;

        var nav = new HorizontalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        nav.Add(_back);
        nav.Add(_forward);
        nav.Add(_reload);

        var toolbar = new Grid
        {
            HeightRequest = 58,
            Padding = new Thickness(16, 0),
            ColumnSpacing = 14,
            BackgroundColor = Theme.Bg,
            ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            ],
        };
        var mcp = new HorizontalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        mcp.Add(_anonymous);
        mcp.Add(new Label
        {
            Text = "Allow anonymous",
            FontSize = 12,
            TextColor = Theme.Text2,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        mcp.Add(_copyToken);
        mcp.Add(_agent);
        toolbar.Add(nav, 0);
        toolbar.Add(_address, 1);
        toolbar.Add(mcp, 2);
        ToolTipProperties.SetText(_agent, $"MCP server {BrowserHost.McpUrl}");
        ToolTipProperties.SetText(_copyToken, "Copy MCP token");
        _address.VerticalOptions = LayoutOptions.Center;

        var root = new Grid
        {
            RowDefinitions =
            [
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            ],
        };
        root.Add(toolbar, 0, 0);
        root.Add(_error, 0, 1);
        root.Add(_page, 0, 2);
        Content = root;

        _back.Clicked += (_, _) => _ = _host.BackAsync();
        _forward.Clicked += (_, _) => _ = _host.ForwardAsync();
        _reload.Clicked += (_, _) =>
        {
            if (_loading)
            {
                _host.Stop();
            }
            else
            {
                _ = _host.ReloadAsync();
            }
        };
        _address.Submitted += (_, text) =>
        {
            var url = ToUrl(text);
            _address.Editor.Unfocus();
            _address.SetUrl(url);
            _ = _host.NavigateAsync(url);
        };
        _page.SizeChanged += (_, _) => _ = _host.ResizeAsync(_page.Width, _page.Height);
        _page.ScaleChanged += (_, scale) => _ = _host.SetScaleAsync(scale);
        _page.Input += (_, input) => _host.Send(input);
        _agent.Clicked += (_, _) => _ = ChangeMcpAsync(_agent.IsOn ? _host.StopMcpAsync : StartMcpAsync);
        _copyToken.Clicked += (_, _) => _ = Clipboard.Default.SetTextAsync(BrowserHost.McpToken);
        _anonymous.CheckedChanged += (_, args) => _ = AnonymousChangedAsync(args.Value);

        _host.StateChanged += (_, state) => Show(state);
        _host.Rendered += (_, frame) => _page.Present(frame);
        _host.StatusChanged += (_, status) => Show(status);
        _host.McpChanged += (_, status) => Show(status);

        Loaded += (_, _) => _address.BeginEdit();
    }

    protected override void OnHandlerChanging(HandlerChangingEventArgs args)
    {
        base.OnHandlerChanging(args);
        if (args.NewHandler is null)
        {
            _ = _host.DisposeAsync().AsTask();
        }
    }

    private void Show(PageState state)
    {
        _back.IsEnabled = state.CanGoBack;
        _forward.IsEnabled = state.CanGoForward;
        _hasPage = true;
        _reload.IsEnabled = true;
        if (!_loading)
        {
            _address.SetUrl(state.Url ?? "");
        }
        if (Window is { } window)
        {
            window.Title = string.IsNullOrWhiteSpace(state.Title) ? state.Url ?? "" : state.Title.Trim();
        }
    }

    private void Show(LoadStatus status)
    {
        _loading = status is LoadStatus.Loading;
        _reload.SetIcon(_loading ? Icons.Stop : Icons.Reload, _loading ? "Stop" : "Reload");
        _reload.IsEnabled = _loading || _hasPage;
        _loadError = status is LoadStatus.Failed failed ? failed.Message : null;
        ShowError();
    }

    private Task StartMcpAsync() => _anonymous.IsChecked ? _host.StartAnonymousMcpAsync() : _host.StartMcpAsync();

    // The controls stay off until the change ends, so the running server always has the access the checkbox shows.
    private async Task ChangeMcpAsync(Func<Task> change)
    {
        _agent.IsEnabled = false;
        _anonymous.IsEnabled = false;
        try
        {
            await change();
        }
        finally
        {
            _agent.IsEnabled = true;
            _anonymous.IsEnabled = true;
        }
    }

    private async Task AnonymousChangedAsync(bool anonymous)
    {
        if (_confirmingAnonymous)
        {
            return;
        }
        if (anonymous)
        {
            _confirmingAnonymous = true;
            _anonymous.IsChecked = false;
            var allowed = await DisplayAlertAsync(
                "Allow anonymous MCP clients?",
                "Any process on this computer can then drive the page without the token. It can read what the page "
                + "shows, including passwords typed into forms, and act as you on the sites the page is signed in to.",
                "Allow anonymous",
                "Cancel");
            _anonymous.IsChecked = allowed;
            _confirmingAnonymous = false;
            if (!allowed)
            {
                return;
            }
        }
        _copyToken.IsEnabled = !anonymous;
        // A running server restarts with the new access.
        if (_agent.IsOn)
        {
            await ChangeMcpAsync(StartMcpAsync);
        }
    }

    private void Show(McpStatus status)
    {
        _agent.IsOn = status is McpStatus.On;
        _mcpError = status is McpStatus.Failed failed ? $"MCP server: {failed.Message}" : null;
        ShowError();
    }

    private void ShowError()
    {
        _error.Text = _mcpError ?? _loadError ?? "";
        _error.IsVisible = _error.Text.Length > 0;
    }

    // Text without a scheme is taken as an https address. Absolute file paths become file URLs.
    private static string ToUrl(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.IsFile))
        {
            return uri.IsFile ? uri.AbsoluteUri : text;
        }
        return "https://" + text;
    }
}
