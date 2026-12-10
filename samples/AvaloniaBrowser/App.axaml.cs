// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Starling.Samples.AvaloniaBrowser;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new BrowserWindow(desktop.Args is [var url, ..] ? url : null);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
