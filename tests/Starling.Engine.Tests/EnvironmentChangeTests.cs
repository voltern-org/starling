// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A live page picks image sources and applies media-dependent
/// styles again when the viewport or device scale changes.</summary>
[TestClass]
public sealed class EnvironmentChangeTests
{
    private const string EnvironmentChanges = "https://html.spec.whatwg.org/multipage/images.html#img-environment-changes";

    private static async Task<(ImageRouteServer Server, PageSession Session)> OpenAsync(string body, int width = 80)
    {
        var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 4, 4, "rgb(255,0,0)");
        server.Svg("/blue.svg", 4, 4, "rgb(0,0,255)");
        server.Svg("/bg.svg", 20, 20, "rgb(0,0,255)");
        server.Raw("/wide.css", () => ImageRouteServer.Response(200, "text/css", "#box { background-color: rgb(0, 128, 0) }"u8.ToArray()));
        server.Page("/page", """
            <style>html,body{margin:0;background:#fff} img,#box{display:block;width:20px;height:20px} #out{position:absolute;left:40px;top:0;margin:0}</style>
            <p id=out></p>
            <script>
              var events = [];
              document.addEventListener('load', function (e) {
                if (e.target.localName === 'img') { events.push(e.target.currentSrc.split('/').pop()); report(); }
              }, true);
              function report() { document.getElementById('out').textContent = events.join(' '); }
            </script>
            """ + body);
        var session = new PageSession(new RenderOptions(new ViewportSize(width, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return (server, session);
    }

    private static async Task<string> SettleAsync(PageSession session, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var text = "";
        for (var step = 0; step < 20 && text != expected; step++)
        {
            await session.WaitForResourceFetchesAsync(deadline.Token);
            await session.AdvanceAsync(ct: deadline.Token);
            text = (await session.QueryAsync("#out")).Single().Text;
        }

        return text;
    }

    private static async Task<string> PixelAsync(PageSession session, int x, int y)
    {
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var i = (y * frame.Width + x) * 4;
        return $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}";
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_wider_viewport_loads_the_larger_srcset_candidate()
    {
        var (server, session) = await OpenAsync("""<img srcset="/red.svg 100w, /blue.svg 400w" sizes="100vw">""");
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");

                await session.ResizeAsync(new ViewportSize(300, 80));

                (await SettleAsync(session, "red.svg blue.svg")).Should().Be("red.svg blue.svg");
                (await PixelAsync(session, 10, 10)).Should().Be("0,0,255");
            }
        }
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_picture_source_whose_media_starts_matching_is_loaded()
    {
        var (server, session) = await OpenAsync("""<picture><source media="(min-width: 200px)" srcset="/blue.svg"><img src="/red.svg"></picture>""");
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");

                await session.ResizeAsync(new ViewportSize(300, 80));

                (await SettleAsync(session, "red.svg blue.svg")).Should().Be("red.svg blue.svg");
            }
        }
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_higher_device_scale_loads_the_denser_candidate()
    {
        var (server, session) = await OpenAsync("""<img srcset="/red.svg 1x, /blue.svg 2x">""");
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");

                await session.SetDeviceScaleAsync(2);

                (await SettleAsync(session, "red.svg blue.svg")).Should().Be("red.svg blue.svg");
            }
        }
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_failed_candidate_keeps_the_current_image()
    {
        var (server, session) = await OpenAsync("""<img srcset="/red.svg 100w, /missing.svg 400w" sizes="100vw">""");
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");

                await session.ResizeAsync(new ViewportSize(300, 80));
                await session.WaitForResourceFetchesAsync();
                await session.AdvanceAsync();

                server.Hits("/missing.svg").Should().Be(1);
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");
                (await PixelAsync(session, 10, 10)).Should().Be("255,0,0");
            }
        }
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_page_without_script_loads_the_denser_candidate_at_a_higher_device_scale()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 4, 4, "rgb(255,0,0)");
        server.Svg("/blue.svg", 4, 4, "rgb(0,0,255)");
        server.Page("/plain", """<img srcset="/red.svg 1x, /blue.svg 2x">""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/plain")).IsOk.Should().BeTrue();

        await session.SetDeviceScaleAsync(2);
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();

        server.Hits("/blue.svg").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<script>;</script>")]
    [Spec("css-images-4", "https://drafts.csswg.org/css-images-4/#image-set-notation", "2.2")]
    public async Task An_image_set_background_selects_again_at_a_new_device_scale(string script)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 4, 4, "rgb(255,0,0)");
        server.Svg("/blue.svg", 4, 4, "rgb(0,0,255)");
        server.Page("/page", """
            <style>html,body{margin:0;background:#fff}
            #box{width:20px;height:20px;background-size:20px 20px;
              background-image:image-set(url(/red.svg) 1x, url(/blue.svg) 2x)}</style>
            <div id=box></div>
            """ + script);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        var before = await PixelAsync(session, 10, 10);

        await session.SetDeviceScaleAsync(2);
        // Paint selects the option, and a selection that is not loaded starts its fetch.
        (await session.BitmapOutput.AcquireAsync()).Dispose();

        await session.AdvanceAsync();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();

        before.Should().Be("255,0,0");
        server.Hits("/blue.svg").Should().Be(1);
        (await PixelAsync(session, 20, 20)).Should().Be("0,0,255");
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task An_image_without_srcset_is_not_fetched_again()
    {
        var (server, session) = await OpenAsync("""<img src="/red.svg">""");
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, "red.svg")).Should().Be("red.svg");

                await session.ResizeAsync(new ViewportSize(300, 80));
                await session.SetDeviceScaleAsync(2);
                await session.WaitForResourceFetchesAsync();
                await session.AdvanceAsync();

                server.Hits("/red.svg").Should().Be(1);
                (await session.QueryAsync("#out")).Single().Text.Should().Be("red.svg");
            }
        }
    }

    [SpecFact]
    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-medialist-mediatext", "4.1")]
    public async Task A_link_and_a_media_rule_apply_once_the_viewport_matches()
    {
        var (server, session) = await OpenAsync("""
            <link rel=stylesheet media="(min-width: 200px)" href="/wide.css">
            <style>@media (min-width: 200px) { #bg { background-image: url(/bg.svg) } }</style>
            <div id=box></div><div id=bg style="width:20px;height:20px"></div>
            """);
        using (server)
        {
            await using (session)
            {
                await session.WaitForResourceFetchesAsync();
                await session.AdvanceAsync();
                (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().NotBe("rgb(0, 128, 0)");

                await session.ResizeAsync(new ViewportSize(300, 80));
                for (var step = 0; step < 5; step++)
                {
                    (await session.BitmapOutput.AcquireAsync()).Dispose();

                    await session.WaitForResourceFetchesAsync();
                    await session.AdvanceAsync();
                }

                (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().Be("rgb(0, 128, 0)");
                (await PixelAsync(session, 10, 30)).Should().Be("0,0,255");
            }
        }
    }

    [SpecFact]
    [Spec("html", EnvironmentChanges, "4.8.4.3.6")]
    public async Task A_lazy_image_resized_before_it_loads_fetches_only_the_new_candidate()
    {
        var (server, session) = await OpenAsync("""
            <div style="height:5000px"></div>
            <img loading=lazy srcset="/red.svg 100w, /blue.svg 400w" sizes="100vw">
            """);
        using (server)
        {
            await using (session)
            {
                await session.AdvanceAsync();
                server.Hits("/red.svg").Should().Be(0);

                await session.ResizeAsync(new ViewportSize(300, 80));
                await session.AdvanceAsync();
                await session.ScrollToAsync(0, 4950);

                (await SettleAsync(session, "blue.svg")).Should().Be("blue.svg");
                server.Hits("/red.svg").Should().Be(0);
            }
        }
    }
}
