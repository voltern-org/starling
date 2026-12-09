// SPDX-License-Identifier: Apache-2.0
using Uno.UI.Hosting;

namespace Starling.Samples.UnoBrowser;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new App(args.FirstOrDefault()))
            .UseX11()
            .UseLinuxFrameBuffer()
            .UseMacOS()
            .UseWin32()
            .Build();

        host.Run();
    }
}
