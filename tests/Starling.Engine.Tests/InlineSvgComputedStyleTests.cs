// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// An inline <c>&lt;svg&gt;</c> paints from the computed style of its
/// elements: author style sheets, inline style, <c>var()</c>, state
/// selectors, animations and transitions, with presentation attributes as
/// zero-specificity author declarations.
/// </summary>
[TestClass]
[Spec("svg2", "https://www.w3.org/TR/SVG2/styling.html#PresentationAttributes")]
public sealed class InlineSvgComputedStyleTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);

    private static async Task<PageSession> OpenAsync(Pages files, string body, ManualPageClock? clock = null)
    {
        var url = files.Write("svg.html", "<style>body{margin:0;background:#fff}svg{display:block}</style>" + body);
        var options = new RenderOptions(new ViewportSize(120, 120), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    [SpecFact]
    [Spec("fill-stroke-3", "https://www.w3.org/TR/fill-stroke-3/#fill-opacity", "3.6")]
    public async Task A_style_sheet_rule_overrides_a_presentation_attribute()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>rect{fill-opacity:0}</style>
            <svg width="100" height="100"><rect width="100" height="100" fill="#ff0000" fill-opacity="1"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(50, 50).Should().Be(White);
    }

    [SpecFact]
    [Spec("fill-stroke-3", "https://www.w3.org/TR/fill-stroke-3/#fill-opacity", "3.6")]
    public async Task A_style_sheet_rule_that_sets_the_initial_value_overrides_a_presentation_attribute()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>rect{fill-opacity:1}</style>
            <svg width="100" height="100"><rect width="100" height="100" fill="#ff0000" fill-opacity="0"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(50, 50).Should().Be(Red);
    }

    [SpecFact]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-clip-path", "6.1")]
    public async Task A_clip_path_from_a_style_sheet_clips_the_shape()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>rect{clip-path:url(#c)}</style>
            <svg width="100" height="100"><clipPath id="c"><rect width="50" height="100"/></clipPath>
            <rect width="100" height="100" fill="#ff0000"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(25, 50).Should().Be(Red);
        frame.GetPixel(75, 50).Should().Be(White);
    }

    [SpecFact]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-clip-path", "6.1")]
    [DataRow("svg", "document.getElementById('cr').setAttribute('width', '80')")]
    [DataRow("svg", "var r = document.createElementNS('http://www.w3.org/2000/svg', 'rect'); r.setAttribute('x', '50'); r.setAttribute('width', '30'); r.setAttribute('height', '100'); document.getElementById('c').appendChild(r)")]
    [DataRow("svg", "document.getElementById('cr').classList.add('wide')")]
    [DataRow("div", "document.getElementById('cr').setAttribute('width', '80')")]
    [DataRow("div", "document.getElementById('cr').classList.add('wide')")]
    [DataRow("div", "var r = document.createElementNS('http://www.w3.org/2000/svg', 'rect'); r.setAttribute('x', '50'); r.setAttribute('width', '30'); r.setAttribute('height', '100'); document.getElementById('c').appendChild(r)")]
    public async Task A_script_change_to_a_referenced_clip_path_repaints_the_clipped_element(string clipped, string change)
    {
        using var files = new Pages();
        const string Clip = """<clipPath id="c"><rect id="cr" width="40" height="100"/></clipPath>""";
        var target = clipped == "svg"
            ? $"""<svg width="100" height="100">{Clip}<rect width="100" height="100" fill="#ff0000" clip-path="url(#c)"/></svg>"""
            : $"""<svg width="0" height="0" style="position:absolute">{Clip}</svg><div style="width:100px;height:100px;background:#ff0000;clip-path:url(#c)"></div>""";
        await using var session = await OpenAsync(files, $$"""
            <style>.wide{transform:scale(2,1)}</style>
            {{target}}
            <script>document.addEventListener('click', function(){ {{change}}; });</script>
            """);
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            before.GetPixel(60, 50).Should().Be(White);
        }

        await session.ClickAsync(10, 50);

        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(60, 50).Should().Be(Red);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/coords.html#VectorEffects", "8.11")]
    [DataRow("""vector-effect="non-scaling-stroke" """)]
    [DataRow("""style="vector-effect:non-scaling-stroke" """)]
    [DataRow("""class="thin" """)]
    public async Task A_non_scaling_stroke_keeps_its_width_under_a_transform(string effect)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $$"""
            <style>.thin{vector-effect:non-scaling-stroke}</style>
            <svg width="100" height="100"><g transform="scale(4)">
              <rect x="5" y="5" width="15" height="15" fill="none" stroke="#ff0000" stroke-width="2" {{effect}}/>
            </g></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(20, 50).Should().Be(Red);
        frame.GetPixel(17, 50).Should().Be(White, "a scaled stroke would reach 4 px out");
    }

    [SpecFact]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#ClipPathElement", "14.3.5")]
    public async Task Text_in_a_clip_path_clips_to_its_glyphs()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <svg width="100" height="100">
              <clipPath id="t"><text x="0" y="80" font-size="90">I</text></clipPath>
              <rect width="100" height="100" fill="#ff0000" clip-path="url(#t)"/>
            </svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var red = 0;
        for (var y = 0; y < 100; y++)
        {
            for (var x = 0; x < 100; x++)
            {
                red += frame.GetPixel(x, y) == Red ? 1 : 0;
            }
        }

        red.Should().BeGreaterThan(300, "the glyph lets the rect through");
        frame.GetPixel(95, 50).Should().Be(White, "past the glyph's advance nothing is let through");
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-property", "6")]
    [DataRow("""style="transform:translateX(30px)" """)]
    [DataRow("""transform="translate(30 0)" """)]
    public async Task The_outer_svg_transform_moves_the_drawing_once(string svgAttributes)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $"""
            <svg {svgAttributes}width="60" height="100"><rect width="30" height="100" fill="#ff0000"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(45, 50).Should().Be(Red);
        frame.GetPixel(75, 50).Should().Be(White);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/linking.html#URLReference", "16.1.6")]
    [DataRow("""<clipPath id="x"><rect width="50" height="100"/></clipPath>""", """<rect width="100" height="100" fill="#ff0000" clip-path="url(#x)"/>""")]
    [DataRow("""<linearGradient id="x"><stop offset="0" stop-color="#ff0000"/><stop offset="1" stop-color="#ff0000"/></linearGradient>""", """<rect width="50" height="100" fill="url(#x)"/>""")]
    [DataRow("""<rect id="x" width="50" height="100" fill="#ff0000"/>""", """<use href="#x"/>""")]
    public async Task A_reference_reaches_a_resource_in_another_svg(string resource, string shape)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $"""
            <svg width="0" height="0" style="position:absolute"><defs>{resource}</defs></svg>
            <svg width="100" height="100">{shape}</svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(25, 50).Should().Be(Red);
        frame.GetPixel(75, 50).Should().Be(White);
    }

    [SpecFact]
    [Spec("fill-stroke-3", "https://www.w3.org/TR/fill-stroke-3/#stroke-dasharray", "5.4")]
    public async Task Stroke_properties_come_from_the_style_sheet()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>line{stroke:#ff0000;stroke-width:10px;stroke-dasharray:20 20;stroke-linecap:butt}</style>
            <svg width="100" height="100"><line x1="0" y1="50" x2="100" y2="50"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(10, 50).Should().Be(Red, "the first dash covers 0 to 20");
        frame.GetPixel(30, 50).Should().Be(White, "the first gap covers 20 to 40");
    }

    [SpecFact]
    [Spec("css-variables-1", "https://www.w3.org/TR/css-variables-1/#using-variables", "3")]
    public async Task Fill_resolves_a_custom_property()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>:root{--paint:#0000ff}rect{fill:var(--paint)}</style>
            <svg width="100" height="100"><rect width="100" height="100" fill="#ff0000"/></svg>
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(50, 50).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#class-html", "6.6")]
    public async Task A_class_change_that_changes_fill_repaints()
    {
        using var files = new Pages();
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(files, """
            <style>rect{fill:#ff0000}rect.on{fill:#0000ff}</style>
            <svg width="100" height="100"><rect id=r width="100" height="100"/></svg>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ document.getElementById('r').classList.add('on'); }, 50);
            });</script>
            """, clock);
        await session.ClickAsync(50, 50);
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            before.GetPixel(50, 50).Should().Be(Red);
        }

        await session.AdvanceAsync(clock, 100);

        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(50, 50).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.2")]
    public async Task Hovering_a_shape_whose_fill_changes_on_hover_repaints()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>rect{fill:#ff0000}svg:hover rect{fill:#0000ff}</style>
            <svg width="100" height="100"><rect width="100" height="100"/></svg>
            """);
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            before.GetPixel(50, 50).Should().Be(Red);
        }

        await session.MoveAsync(50, 50);

        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(50, 50).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#keyframes", "3")]
    public async Task A_fill_animation_paints_the_interpolated_color_each_frame()
    {
        using var files = new Pages();
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(files, """
            <style>rect{animation:k 1s linear forwards}@keyframes k{from{fill:#000000}to{fill:#ffffff}}</style>
            <svg width="100" height="100"><rect width="100" height="100"/></svg>
            """, clock);
        await session.AdvanceAsync(clock, 0);

        await session.AdvanceAsync(clock, 250);
        using (var quarter = await session.ExportFrameAsync(CancellationToken.None))
        {
            ((int)quarter.GetPixel(50, 50).Item1).Should().BeCloseTo(64, 8);
        }

        await session.AdvanceAsync(clock, 750);
        using var threeQuarters = await session.ExportFrameAsync(CancellationToken.None);
        ((int)threeQuarters.GetPixel(50, 50).Item1).Should().BeCloseTo(191, 8);
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
    public async Task A_shape_animation_starts_at_load_like_a_box_animation()
    {
        using var files = new Pages();
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(files, """
            <style>.a{animation:k 1s linear forwards}@keyframes k{from{fill:#000000;background:#000000}to{fill:#ffffff;background:#ffffff}}
            div{width:20px;height:20px}</style>
            <div class="a"></div><svg width="100" height="20"><rect class="a" width="100" height="20"/></svg>
            """, clock);

        await session.AdvanceAsync(clock, 500);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var box = frame.GetPixel(10, 10).Item1;
        ((int)box).Should().BeCloseTo(128, 8);
        ((int)frame.GetPixel(50, 30).Item1).Should().BeCloseTo(box, 2, "the shape and the box started together");
    }

    [SpecFact]
    [Spec("css-transitions-1", "https://www.w3.org/TR/css-transitions-1/#transitions", "2")]
    public async Task A_stroke_width_transition_paints_each_frame()
    {
        using var files = new Pages();
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(files, """
            <style>line{stroke:#ff0000;stroke-width:2px;transition:stroke-width 1s linear}line.wide{stroke-width:42px}</style>
            <svg width="100" height="100"><line id=l x1="0" y1="50" x2="100" y2="50"/></svg>
            <script>document.addEventListener('click', function(){ document.getElementById('l').classList.add('wide'); });</script>
            """, clock);
        (await session.BitmapOutput.AcquireAsync()).Dispose();

        await session.ClickAsync(50, 50);

        await session.AdvanceAsync(clock, 500);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(50, 50 - 9).Should().Be(Red, "halfway the stroke is about 22px wide");
        frame.GetPixel(50, 50 - 14).Should().Be(White);
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-inline-svg-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
