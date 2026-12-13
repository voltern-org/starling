// SPDX-License-Identifier: Apache-2.0
using Microsoft.UI.Xaml.Automation;
using Starling.Engine;

namespace Starling.Samples.UnoBrowser;

public sealed partial class MainPage : Page
{
    private readonly BrowserHost _host = new();
    private readonly PageView _page = new();
    private readonly Window _window;
    private string? _startUrl;
    private bool _loading;
    private bool _hasPage;

    /// <summary>Opens <paramref name="startUrl"/> once the page view has a size. Null or blank text opens nothing.</summary>
    public MainPage(Window window, string? startUrl)
    {
        InitializeComponent();
        _window = window;
        _startUrl = string.IsNullOrWhiteSpace(startUrl) ? null : startUrl.Trim();

        AutomationProperties.SetAutomationId(_page, "PageView");
        PageHost.Child = _page;

        BackButton.Click += (_, _) => _ = _host.BackAsync();
        ForwardButton.Click += (_, _) => _ = _host.ForwardAsync();
        ReloadButton.Click += (_, _) =>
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
        Address.Submitted += (_, text) => Navigate(text);
        _page.SizeChanged += (_, _) =>
        {
            _ = _host.ResizeAsync(_page.ActualWidth, _page.ActualHeight);

            // The host drops a navigation made before it has a viewport of at least one pixel.
            if (_startUrl is { } text && _page.ActualWidth >= 1 && _page.ActualHeight >= 1)
            {
                _startUrl = null;
                Navigate(text);
            }
        };
        _page.ScaleChanged += (_, scale) => _ = _host.SetScaleAsync(scale);
        _page.Input += (_, input) => _host.Send(input);

        _host.StateChanged += (_, state) => Show(state);
        _host.Rendered += (_, frame) => _page.Present(frame);
        _host.StatusChanged += (_, status) => Show(status);

        if (_startUrl is null)
        {
            Loaded += (_, _) => Address.BeginEdit();
        }
        else
        {
            Loaded += (_, _) => _page.Focus(FocusState.Programmatic);
        }

        _window.Closed += (_, _) =>
        {
            _ = _host.DisposeAsync().AsTask();
            _page.ClearFrame();
        };
    }

    private void Navigate(string text)
    {
        var url = ToUrl(text);
        Address.SetUrl(url);
        _ = _host.NavigateAsync(url);
    }

    private void Show(PageState state)
    {
        BackButton.IsEnabled = state.CanGoBack;
        ForwardButton.IsEnabled = state.CanGoForward;
        _hasPage = true;
        ReloadButton.IsEnabled = true;
        if (!_loading)
        {
            Address.SetUrl(state.Url ?? "");
        }

        _window.Title = string.IsNullOrWhiteSpace(state.Title) ? state.Url ?? "" : state.Title.Trim();
    }

    private void Show(LoadStatus status)
    {
        _loading = status is LoadStatus.Loading;
        ReloadIcon.Visibility = _loading ? Visibility.Collapsed : Visibility.Visible;
        StopIcon.Visibility = _loading ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ReloadButton, _loading ? "Stop" : "Reload");
        ReloadButton.IsEnabled = _loading || _hasPage;
        ErrorText.Text = status is LoadStatus.Failed failed ? failed.Message : "";
        ErrorStrip.Visibility = status is LoadStatus.Failed ? Visibility.Visible : Visibility.Collapsed;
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
