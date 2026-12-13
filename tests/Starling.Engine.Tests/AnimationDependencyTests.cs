// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A frame that animates a property gives the values that depend on it, on
/// the element and its descendants, as a page that declares the frame's value.
/// </summary>
[TestClass]
public sealed class AnimationDependencyTests
{
    // Each animation reaches its held value at 1% of 10s and keeps it, so any
    // frame after 100ms has the static page's value.
    private const string Held = "@keyframes k { 0% { {{p}}: {{from}} } 1% { {{p}}: {{to}} } 100% { {{p}}: {{to}} } } #a { animation: k 10s linear }";

    [SpecFact]
    [Spec("css-cascade-5", "https://www.w3.org/TR/css-cascade-5/#inheriting", "7")]
    [DataRow("inherited color", "color", "#000000", "#c02020", "p { margin: 0; font: 40px/1 sans-serif }", "<div id=a><p>XX</p></div>")]
    [DataRow("own color text", "color", "#000000", "#c02020", "#a { font: 40px/1 sans-serif }", "<div id=a>XX</div>")]
    [DataRow("constant text", "color", "#c02020", "#c02020", "#a { font: 40px/1 sans-serif }", "<div id=a>XX</div>")]
    [DataRow("constant bg text", "background-color", "#c02020", "#c02020", "#a { font: 40px/1 sans-serif }", "<div id=a>XX</div>")]
    [DataRow("inherited letter-spacing", "letter-spacing", "0px", "12px", "p { margin: 0; font: 30px/1 sans-serif; color: #2040c0 }", "<div id=a><p>XX</p></div>")]
    [DataRow("currentColor border", "color", "#000000", "#c02020", "#a { width: 40px; height: 40px; border: 10px solid currentColor }", "<div id=a></div>")]
    [DataRow("inherited currentColor border", "color", "#000000", "#c02020", "i { display: block; width: 40px; height: 40px; border: 10px solid currentColor }", "<div id=a><i></i></div>")]
    [DataRow("currentColor outline", "color", "#000000", "#c02020", "#a { width: 40px; height: 40px; margin: 20px; outline: 10px solid currentColor }", "<div id=a></div>")]
    [DataRow("currentColor shadow", "color", "#000000", "#c02020", "#a { width: 40px; height: 40px; background: #20c020; box-shadow: 10px 10px currentColor }", "<div id=a></div>")]
    [DataRow("currentColor decoration", "color", "#000000", "#c02020", "p { margin: 0; font: 40px/1 sans-serif; text-decoration: underline; -webkit-text-fill-color: #20c020 }", "<div id=a><p>XX</p></div>")]
    [DataRow("svg currentColor fill", "color", "#000000", "#c02020", "", "<svg id=a width=60 height=60><rect width=50 height=50 fill=currentColor /></svg>")]
    public async Task A_frame_paints_what_depends_on_an_animated_property_as_the_static_page(
        string name, string property, string from, string to, string css, string body)
    {
        _ = name;
        using var files = new Pages();
        var held = Held.Replace("{{p}}", property, StringComparison.Ordinal)
            .Replace("{{from}}", from, StringComparison.Ordinal).Replace("{{to}}", to, StringComparison.Ordinal);
        var url = files.Write("live.html", "<style>body { margin: 0 } " + css + " " + held + "</style>" + body);
        var still = files.Write("still.html", "<style>body { margin: 0 } " + css + " #a { " + property + ": " + to + " }</style>" + body);

        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 50);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.AdvanceAsync(liveClock, 400);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);

        await using var fresh = await Open(still);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the frame paints as the page that declares the held value");
    }

    [SpecFact]
    [Spec("cssom-1", "https://www.w3.org/TR/cssom-1/#resolved-values", "6.7.2")]
    [DataRow("animated width", "width", "0px", "100px", "", "#a", "width")]
    [DataRow("animated percentage width", "width", "0%", "50%", "#c { width: 100px }", "#a", "width")]
    [DataRow("width under an animated padding", "padding-left", "0px", "30px", "#c { width: 100px }", "#a i", "width")]
    [DataRow("inherited color", "color", "#000000", "#c02020", "", "#a i", "color")]
    [DataRow("inherited letter-spacing", "letter-spacing", "0px", "12px", "", "#a i", "letter-spacing")]
    [DataRow("currentColor border", "color", "#000000", "#c02020", "#a { border: 1px solid currentColor }", "#a", "border-top-color")]
    [DataRow("currentColor outline", "color", "#000000", "#c02020", "#a { outline: 1px solid currentColor }", "#a", "outline-color")]
    [DataRow("currentColor decoration", "color", "#000000", "#c02020", "", "#a", "text-decoration-color")]
    [DataRow("currentColor caret", "color", "#000000", "#c02020", "", "#a", "caret-color")]
    [DataRow("currentColor accent", "color", "#000000", "#c02020", "#a { accent-color: currentColor }", "#a", "accent-color")]
    [DataRow("currentColor shadow", "color", "#000000", "#c02020", "#a { box-shadow: 1px 2px currentColor }", "#a", "box-shadow")]
    [DataRow("svg currentColor fill", "color", "#000000", "#c02020", "", "#a rect", "fill")]
    public async Task Get_computed_style_reads_what_depends_on_an_animated_property_as_the_static_page(
        string name, string property, string from, string to, string css, string target, string read)
    {
        _ = name;
        using var files = new Pages();
        var held = Held.Replace("{{p}}", property, StringComparison.Ordinal)
            .Replace("{{from}}", from, StringComparison.Ordinal).Replace("{{to}}", to, StringComparison.Ordinal);
        var body = "<div id=c><div id=a><i>x</i><svg><rect width=5 height=5 fill=currentColor /></svg></div></div>"
            + "<script>document.addEventListener('click', function () { document.title = getComputedStyle(document.querySelector('"
            + target + "')).getPropertyValue('" + read + "'); });</script>";
        var url = files.Write("live.html", "<style>body { margin: 0 } " + css + " " + held + "</style>" + body);
        var still = files.Write("still.html", "<style>body { margin: 0 } " + css + " #a { " + property + ": " + to + " }</style>" + body);

        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 50);
        await live.AdvanceAsync(liveClock, 400);
        await live.ClickAsync(150, 110);
        await using var fresh = await Open(still);
        await fresh.ClickAsync(150, 110);

        (await live.GetStateAsync()).Title.Should().Be((await fresh.GetStateAsync()).Title);
    }

    [SpecFact]
    [Spec("cssom-1", "https://www.w3.org/TR/cssom-1/#resolved-values", "6.7.2")]
    [DataRow("percentage width", "#a { width: 50% }", "#a", "width", "50px")]
    [DataRow("percentage height", "#c { height: 80px } #a { height: 25% }", "#a", "height", "20px")]
    [DataRow("border-box width", "#a { width: 50%; padding: 0 5px; border: 2px solid; box-sizing: border-box }", "#a", "width", "50px")]
    [DataRow("content-box width", "#a { width: 50%; padding: 0 5px; border: 2px solid }", "#a", "width", "50px")]
    [DataRow("auto width", "#a { padding: 0 5px }", "#a", "width", "90px")]
    [DataRow("inline width", "", "#a i", "width", "auto")]
    [DataRow("no box", "#a { display: none; width: 50% }", "#a", "width", "50%")]
    [DataRow("currentColor border", "#a { border: 1px solid currentColor }", "#a", "border-top-color", "rgb(192, 32, 32)")]
    [DataRow("auto outline", "#a { outline: 1px solid }", "#a", "outline-color", "rgb(192, 32, 32)")]
    [DataRow("auto caret", "", "#a", "caret-color", "rgb(192, 32, 32)")]
    [DataRow("currentColor accent", "#a { accent-color: currentColor }", "#a", "accent-color", "rgb(192, 32, 32)")]
    [DataRow("currentColor decoration", "", "#a", "text-decoration-color", "rgb(192, 32, 32)")]
    [DataRow("svg currentColor fill", "", "#a rect", "fill", "rgb(192, 32, 32)")]
    [DataRow("svg currentColor stroke", "#a rect { stroke: currentColor }", "#a rect", "stroke", "rgb(192, 32, 32)")]
    [DataRow("currentColor box-shadow", "#a { box-shadow: 1px 2px currentColor }", "#a", "box-shadow", "1px 2px rgb(192, 32, 32)")]
    [DataRow("two box-shadows", "#a { box-shadow: 1px 2px currentColor, inset 0 0 3px #00ff00 }", "#a", "box-shadow", "1px 2px rgb(192, 32, 32), inset 0 0 3px rgb(0, 255, 0)")]
    [DataRow("text-shadow without a color", "#a { text-shadow: 1px 2px 3px }", "#a", "text-shadow", "rgb(192, 32, 32) 1px 2px 3px")]
    [DataRow("column-rule-color", "", "#a", "column-rule-color", "rgb(192, 32, 32)")]
    [DataRow("border-left-color", "", "#a", "border-left-color", "rgb(192, 32, 32)")]
    public async Task Get_computed_style_resolves_layout_and_color_dependent_values(
        string name, string css, string target, string read, string expected)
    {
        _ = name;
        using var files = new Pages();
        var url = files.Write("page.html", "<style>body { margin: 0 } #c { width: 100px } #a { color: #c02020 } " + css + "</style>"
            + "<div id=c><div id=a><i>x</i><svg><rect width=5 height=5 fill=currentColor /></svg></div></div>"
            + "<script>document.title = getComputedStyle(document.querySelector('" + target + "')).getPropertyValue('" + read + "');</script>");

        await using var page = await Open(url);

        (await page.GetStateAsync()).Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#font-relative-lengths", "6.1.1")]
    public async Task A_font_relative_keyframe_of_a_custom_property_computes_against_the_animated_font()
    {
        using var files = new Pages();
        const string Css = """
            @property --x { syntax: "<length>"; inherits: false; initial-value: 0px; }
            body { margin: 0 }
            #a { height: 10px; width: var(--x); background: #c02020; font-size: 10px }
            """;
        var url = files.Write("live.html", "<style>" + Css + """
            @keyframes k { 0% { font-size: 10px; --x: 1em } 1% { font-size: 20px; --x: 2em } 100% { font-size: 20px; --x: 2em } }
            #a { animation: k 10s linear }
            </style><div id=a></div>
            <script>document.addEventListener('click', function () { document.title = String(document.getElementById('a').offsetWidth); });</script>
            """);
        var still = files.Write("still.html", "<style>" + Css + "#a { font-size: 20px; --x: 2em }</style><div id=a></div>");

        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 50);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.AdvanceAsync(liveClock, 400);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);
        await live.ClickAsync(1, 1);

        await using var fresh = await Open(still);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        (await live.GetStateAsync()).Title.Should().Be("40");
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the frame paints as the page that declares the held value");
    }

    private static async Task<PageSession> Open(string url, ManualPageClock? clock = null)
    {
        var options = new RenderOptions(new ViewportSize(160, 120), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-animation-dependencies-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
