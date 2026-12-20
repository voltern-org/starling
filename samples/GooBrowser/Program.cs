// SPDX-License-Identifier: Apache-2.0
using Goo;
using Starling.Samples.GooBrowser;
using Theme = Starling.Samples.GooBrowser.Theme;

var logs = OperatingSystem.IsMacOS()
    ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs")
    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
using var timings = new PerformanceLog(Path.Join(logs, "Starling", "GooBrowser"));
Application.Configure("Starling", "1.0", "dev.starling.goobrowser");
Application.Run(new Window
{
    Title = "Starling",
    Size = new LayoutSize(1100, 760),
    Background = Theme.Bg,
    Root = new Browser(args.FirstOrDefault()),
});
