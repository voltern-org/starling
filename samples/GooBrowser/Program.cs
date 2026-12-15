// SPDX-License-Identifier: Apache-2.0
using Goo;
using Starling.Samples.GooBrowser;
using Theme = Starling.Samples.GooBrowser.Theme;

Application.Configure("Starling", "1.0", "dev.starling.goobrowser");
Application.Run(new Window
{
    Title = "Starling",
    Size = new LayoutSize(1100, 760),
    Background = Theme.Bg,
    Root = new Browser(args.FirstOrDefault()),
});
