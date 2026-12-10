// SPDX-License-Identifier: Apache-2.0
using Avalonia;

namespace Starling.Samples.AvaloniaBrowser;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
