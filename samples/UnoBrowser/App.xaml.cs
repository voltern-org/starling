// SPDX-License-Identifier: Apache-2.0
namespace Starling.Samples.UnoBrowser;

public sealed partial class App : Application
{
    private readonly string? _startUrl;
    private Window? _window;

    /// <summary>Opens <paramref name="startUrl"/> at launch when it is not null.</summary>
    public App(string? startUrl)
    {
        InitializeComponent();
        _startUrl = startUrl;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new Window { Title = "Starling" };
        _window.Content = new MainPage(_window, _startUrl);
#if DEBUG
        // The Uno App MCP did not connect to the app without this call.
        _window.UseStudio();
#endif
        _window.Activate();
    }
}
