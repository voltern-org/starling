// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Starling.Dom;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A live page that keeps removing nodes and is rendered, but whose script never
/// reads layout again: what the page keeps of the removed nodes does not grow with them.</summary>
[TestClass]
public sealed class RemovedNodeRetentionTests
{
    // Rounds * (2 + NodesPerRound) changes: more than the document's style change log holds.
    private const int Rounds = 20;
    private const int NodesPerRound = 250;

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-remove", "4.2.3")]
    public async Task Nodes_removed_from_a_live_page_that_never_reads_layout_again_can_be_collected()
    {
        using var origins = await FrameOrigins.StartAsync();
        var url = origins.OnA("/page.html", """
            <body><p>page</p>
            <script>document.body.offsetHeight;</script>
            """);
        using var session = new BrowserSession();
        var options = new RenderOptions(new ViewportSize(320, 240), 16f);
        var page = (await session.NavigateInteractiveAsync(url, options)).Value;
        var held = new List<WeakReference<Element>>();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var round = 0; round < Rounds; round++)
        {
            ReplaceNodes(page.Document, held, Content.Text);
            page.Scripting!.PumpFrame(clock.ElapsedMilliseconds, page.Viewport.Height);
            var shown = session.RelayoutCurrent(page, options);
            page.Dispose();
            page = shown;
        }

        Collect();

        // Only the newest removals may still be held; the first half must be gone.
        held.Take(held.Count / 2).Count(static w => w.TryGetTarget(out _)).Should().Be(0);
        page.Dispose();
    }

    [TestMethod]
    [DataRow("", Content.Text, DisplayName = "static")]
    [DataRow("<style>div { animation: fade 1s infinite } @keyframes fade { to { opacity: 0.5 } }</style>", Content.Text, DisplayName = "animated")]
    [DataRow("", Content.InlineSvg, DisplayName = "inline svg")]
    [DataRow("<style>section { padding-top: 5000px }</style>", Content.LazyImage, DisplayName = "lazy image below the viewport")]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-remove", "4.2.3")]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#lazy-loading-attributes", "2.5.7")]
    public async Task Nodes_removed_from_a_page_session_that_draws_frames_can_be_collected(string style, Content content)
    {
        using var origins = await FrameOrigins.StartAsync();
        var url = origins.OnA("/page.html", $"""
            {style}<body><p>page</p>
            <script>document.body.offsetHeight;</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(320, 240), 16f));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var held = new List<WeakReference<Element>>();

        for (var round = 0; round < Rounds; round++)
        {
            ReplaceNodes((await session.PageAsync()).Document, held, content);
            await session.AdvanceAsync(clock, (round + 1) * 16);
        }

        Collect();

        held.Take(held.Count / 2).Count(static w => w.TryGetTarget(out _)).Should().Be(0);
    }

    public enum Content
    {
        Text,
        InlineSvg,
        LazyImage,
    }

    // Removes the section the last round added, which the last render laid out, and adds a new one.
    // The attribute writes add style changes without adding nodes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReplaceNodes(Document document, List<WeakReference<Element>> held, Content content)
    {
        var body = document.Body!;
        if (document.GetElementsByTagName("section").FirstOrDefault() is { } old)
        {
            body.RemoveChild(old);
        }

        var section = document.CreateElement("section");
        for (var i = 0; i < NodesPerRound; i++)
        {
            var div = document.CreateElement("div");
            switch (content)
            {
                case Content.InlineSvg:
                    var svg = document.CreateElementNS(Starling.Dom.Svg.SvgElement.SvgNamespace, "svg");
                    svg.SetAttribute("width", "8");
                    svg.SetAttribute("height", "8");
                    var rect = document.CreateElementNS(Starling.Dom.Svg.SvgElement.SvgNamespace, "rect");
                    rect.SetAttribute("width", "8");
                    rect.SetAttribute("height", "8");
                    svg.AppendChild(rect);
                    div.AppendChild(svg);
                    break;
                case Content.LazyImage:
                    var img = document.CreateElement("img");
                    img.SetAttribute("loading", "lazy");
                    img.SetAttribute("width", "8");
                    img.SetAttribute("height", "8");
                    img.SetAttribute("src", "/never-fetched.png");
                    div.AppendChild(img);
                    break;
                default:
                    div.TextContent = "x";
                    break;
            }

            section.AppendChild(div);
            held.Add(new WeakReference<Element>(div));
        }

        body.AppendChild(section);
        var p = document.GetElementsByTagName("p")[0];
        for (var i = 0; i < NodesPerRound; i++)
        {
            p.SetAttribute("data-n", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static void Collect()
    {
        for (var i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
