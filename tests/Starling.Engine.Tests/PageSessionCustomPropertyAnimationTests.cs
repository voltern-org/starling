// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// An animated registered custom property paints and reads back through
/// <c>getComputedStyle</c> on every frame, and its transitions fire events
/// that name it.
/// </summary>
[TestClass]
[Spec("css-properties-values-api-1", "https://www.w3.org/TR/css-properties-values-api-1/#animation-behavior-of-custom-properties", "2.6")]
public sealed class PageSessionCustomPropertyAnimationTests
{
    [Spec("css-animations-1", "https://drafts.csswg.org/css-animations-1/#animation-play-state")]
    [SpecFact]
    public void The_first_computed_style_read_observes_paused_css_animations()
    {
        var document = HtmlParser.Parse("<p id=target></p>");
        var element = document.GetElementById("target")!;
        var style = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: true, loggerFactory: null, timeline: AnimationTimeline.For(document));
        style.AddStyleSheet(CssParser.ParseStyleSheet("""
            @keyframes first { from { --a: true } to { --a: true } }
            @keyframes second { from { --b: true } to { --b: true } }
            p { animation: first 10s paused, second 10s paused; }
            """));
        var root = new LayoutEngine(style).LayoutDocument(document, new Size(100, 100));
        var host = new BoxLayoutHost(root, style, document);

        host.GetBaseComputedProperty(element, "--a").Should().BeEmpty();
        host.GetComputedProperty(element, "--a").Should().Be("true");
        host.GetComputedProperty(element, "--b").Should().Be("true");
    }

    [SpecFact]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#conic-gradients", "3.3")]
    public async Task An_animated_angle_turns_a_conic_gradient()
    {
        using var files = new Pages();
        var url = files.Write("conic.html", """
            <style>
            @property --angle { syntax: "<angle>"; inherits: false; initial-value: 0deg; }
            @keyframes spin { to { --angle: 360deg } }
            body { margin: 0 }
            div { width: 40px; height: 40px; animation: spin 1s linear infinite;
                  background: conic-gradient(from var(--angle), #ff0000 0deg 180deg, #0000ff 180deg 360deg) }
            </style>
            <div></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 10);
        using (var start = await session.ExportFrameAsync(CancellationToken.None))
        {
            // Red fills the right half while the gradient starts near 0deg.
            Dominant(start.GetPixel(35, 20)).Should().Be('r');
            Dominant(start.GetPixel(5, 20)).Should().Be('b');
        }

        await session.AdvanceAsync(clock, 500);
        using var half = await session.ExportFrameAsync(CancellationToken.None);
        // Half a turn later the halves swap.
        Dominant(half.GetPixel(35, 20)).Should().Be('b');
        Dominant(half.GetPixel(5, 20)).Should().Be('r');
    }

    [SpecFact]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#dom-window-getcomputedstyle")]
    public async Task Computed_style_reads_the_animated_value()
    {
        using var files = new Pages();
        var url = files.Write("read.html", """
            <style>
            @property --x { syntax: "<length>"; inherits: true; initial-value: 0px; }
            @keyframes grow { from { --x: 0px } to { --x: 100px } }
            section { animation: grow 1s linear infinite }
            div { width: var(--x); height: 10px }
            </style>
            <section><div></div></section>
            <script>
            document.addEventListener('click', function(){
              var s = getComputedStyle(document.querySelector('section'));
              var d = getComputedStyle(document.querySelector('div'));
              document.title = [s.getPropertyValue('--x'), d.getPropertyValue('--x'), d.width].join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 250);

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("25px 25px 25px");
    }

    [SpecFact]
    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#processing-a-keyframes-argument", "6.6.4")]
    public async Task A_script_animation_sets_a_custom_property_by_its_exact_name()
    {
        using var files = new Pages();
        var url = files.Write("script.html", """
            <style>@property --Len { syntax: "<length>"; inherits: false; initial-value: 0px; }</style>
            <div></div>
            <script>
            var div = document.querySelector('div');
            var animation = div.animate({ '--Len': ['0px', '100px'], '--tag': ['a', 'b'] }, 1000);
            document.addEventListener('click', function(){
              var s = getComputedStyle(div);
              var frames = animation.effect.getKeyframes().map(function(k){ return k['--Len'] + '/' + k['--tag']; });
              document.title = [s.getPropertyValue('--Len'), s.getPropertyValue('--len') || 'none', s.getPropertyValue('--tag')].concat(frames).join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 10);
        await session.AdvanceAsync(clock, 250);

        await session.ClickAsync(5, 5);

        // An unregistered property flips at the midpoint; the registered one interpolates.
        (await session.GetStateAsync()).Title.Should().MatchRegex(@"^2\d(\.\d+)?px none a 0px/a 100px/b$");
    }

    [SpecFact]
    [Spec("css-properties-values-api-1", "https://www.w3.org/TR/css-properties-values-api-1/#calculation-of-computed-values", "2.4")]
    public async Task A_registered_url_computes_against_its_style_sheet()
    {
        using var files = new Pages();
        Directory.CreateDirectory(Path.Combine(files.Directory, "css"));
        File.WriteAllText(Path.Combine(files.Directory, "css", "site.css"), """
            @property --u { syntax: "<url>"; inherits: true; initial-value: url("data:,"); }
            div { --u: url(img/a.png) }
            """);
        var url = files.Write("url.html", """
            <link rel="stylesheet" href="css/site.css">
            <div><p></p></div>
            <script>
            document.addEventListener('click', function(){
              var u = getComputedStyle(document.querySelector('p')).getPropertyValue('--u');
              document.title = u.slice(u.indexOf('/css/'));
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("/css/img/a.png\")");
    }

    [SpecFact]
    public async Task An_animated_length_lays_out_the_descendant_that_reads_it()
    {
        using var files = new Pages();
        var url = files.Write("width.html", """
            <style>
            @property --x { syntax: "<length>"; inherits: true; initial-value: 0px; }
            @keyframes grow { from { --x: 0px } to { --x: 100px } }
            body { margin: 0 }
            section { animation: grow 1s linear infinite }
            div { width: var(--x); height: 20px; background: #ff0000 }
            </style>
            <section><div></div></section>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 100);
        using (var narrow = await session.ExportFrameAsync(CancellationToken.None))
        {
            Dominant(narrow.GetPixel(40, 10)).Should().NotBe('r');
        }

        await session.AdvanceAsync(clock, 500);
        using var wide = await session.ExportFrameAsync(CancellationToken.None);
        Dominant(wide.GetPixel(40, 10)).Should().Be('r');
    }

    [SpecFact]
    [Spec("css-transitions-1", "https://www.w3.org/TR/css-transitions-1/#transition-events", "6")]
    public async Task A_custom_property_transition_fires_events_with_its_name()
    {
        using var files = new Pages();
        var url = files.Write("events.html", """
            <style>
            @property --x { syntax: "<length>"; inherits: false; initial-value: 0px; }
            div { --x: 0px; width: 20px; height: 20px; transition: --x 100ms linear }
            div.on { --x: 50px }
            </style>
            <div></div>
            <script>
            var seen = [];
            var div = document.querySelector('div');
            ['transitionrun', 'transitionstart', 'transitionend'].forEach(function(type){
              div.addEventListener(type, function(e){ seen.push(e.type + ':' + e.propertyName); document.title = seen.join(' '); });
            });
            document.addEventListener('click', function(){ div.className = 'on'; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 50);
        await session.AdvanceAsync(clock, 100);

        (await session.GetStateAsync()).Title.Should().Be("transitionrun:--x transitionstart:--x transitionend:--x");
    }

    [SpecFact]
    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#dom-animation-commitstyles", "6.4")]
    public async Task Commit_styles_writes_custom_properties_inline()
    {
        using var files = new Pages();
        var url = files.Write("commit.html", """
            <style>@property --len { syntax: "<length>"; inherits: false; initial-value: 0px; }</style>
            <div></div>
            <script>
            var div = document.querySelector('div');
            var animation = div.animate({ '--len': ['0px', '100px'], '--tag': ['a', 'b'] }, 1000);
            animation.pause();
            animation.currentTime = 250;
            document.addEventListener('click', function(){
              animation.commitStyles();
              animation.cancel();
              document.title = [div.style.getPropertyValue('--len'), div.style.getPropertyValue('--tag'), getComputedStyle(div).getPropertyValue('--len')].join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 10);

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("25px a 25px");
    }

    [SpecFact]
    [Spec("css-cascade-5", "https://www.w3.org/TR/css-cascade-5/#at-import", "2")]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#dom-cssstylesheet-cssstylesheet", "6.1.2")]
    [DataRow("imported by a style element", "<style>@import url(css/site.css);</style>", "", "/css/img/a.png")]
    [DataRow("imported by an imported sheet", "<style>@import url(css/outer.css);</style>", "", "/css/deep/img/a.png")]
    [DataRow("a linked sheet edited through CSSOM", "<link rel=\"stylesheet\" href=\"css/site.css\">",
        "document.styleSheets[0].insertRule('p {}', 0);", "/css/img/a.png")]
    [DataRow("a constructed sheet with a base URL", "", "adopt({ baseURL: 'css/' });", "/css/img/a.png")]
    [DataRow("a constructed sheet without one", "", "adopt({});", "/img/a.png")]
    public async Task A_registered_url_computes_against_its_sheet_base_url(string name, string markup, string setup, string expected)
    {
        _ = name;
        using var files = new Pages();
        Directory.CreateDirectory(Path.Combine(files.Directory, "css", "deep"));
        File.WriteAllText(Path.Combine(files.Directory, "css", "site.css"), "div { --u: url(img/a.png) }");
        File.WriteAllText(Path.Combine(files.Directory, "css", "outer.css"), "@import url(deep/inner.css);");
        File.WriteAllText(Path.Combine(files.Directory, "css", "deep", "inner.css"), "div { --u: url(img/a.png) }");
        var url = files.Write("base.html", $$"""
            <style>@property --u { syntax: "<url>"; inherits: true; initial-value: url("data:,"); }</style>
            {{markup}}
            <div><p></p></div>
            <script>
            function adopt(options) {
              var sheet = new CSSStyleSheet(options);
              sheet.replaceSync('div { --u: url(img/a.png) }');
              document.adoptedStyleSheets = [sheet];
            }
            document.addEventListener('click', function(){
              {{setup}}
              var u = getComputedStyle(document.querySelector('p')).getPropertyValue('--u');
              var dir = location.href.slice(0, location.href.lastIndexOf('/'));
              document.title = u.replace(dir, '');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be($"url(\"{expected}\")");
    }

    [SpecFact]
    [Spec("css-properties-values-api-1", "https://www.w3.org/TR/css-properties-values-api-1/#calculation-of-computed-values", "2.4")]
    [DataRow("a declaration reading both", "--x", "width: calc(var(--x) + 1em)", "40px")]
    [DataRow("a font-relative registered length", "--x", "--y: 2em; width: calc(var(--x) + var(--y))", "55px")]
    [DataRow("an animated font-relative property", "--x", "--x: 2em; width: var(--x)", "25px")]
    public async Task A_custom_property_and_the_font_animate_in_one_pass(string name, string animated, string declarations, string width)
    {
        _ = name;
        using var files = new Pages();
        var url = files.Write("font.html", $$"""
            <style>
            @property --x { syntax: "<length>"; inherits: false; initial-value: 0px; }
            @property --y { syntax: "<length>"; inherits: false; initial-value: 0px; }
            @keyframes font { from { font-size: 10px } to { font-size: 30px } }
            @keyframes custom { from { {{animated}}: 0px } to { {{animated}}: 100px } }
            div { animation: font 1s linear -250ms paused, custom 1s linear -250ms paused; height: 10px; {{declarations}} }
            </style>
            <div></div>
            <script>
            document.addEventListener('click', function(){ document.title = document.querySelector('div').offsetWidth + 'px'; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 10);
        await session.AdvanceAsync(clock, 20);

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be(width);
    }

    [SpecFact]
    [Spec("css-variables-1", "https://www.w3.org/TR/css-variables-1/#substitute-a-var", "3")]
    [Spec("css-cascade-5", "https://www.w3.org/TR/css-cascade-5/#default", "7.3")]
    [DataRow("revert-layer", "50px")]
    [DataRow("revert", "70px")]
    [DataRow("inherit", "90px")]
    [DataRow("initial", "70px")]
    [DataRow("unset", "70px")]
    public async Task A_keyword_an_animated_reference_substitutes_acts_as_in_the_cascade(string keyword, string width)
    {
        using var files = new Pages();
        var url = files.Write("keyword.html", $$"""
            <style>
            @layer base, top;
            @layer base { div { width: 50px } }
            @layer top { div { --w: 10px; width: var(--w); height: 10px } }
            section { box-sizing: border-box; width: 90px; padding-right: 20px }
            </style>
            <section><div></div></section>
            <script>
            var div = document.querySelector('div');
            div.animate({ '--w': ['{{keyword}}', '{{keyword}}'] }, { duration: 1000, iterations: Infinity });
            document.addEventListener('click', function(){ document.title = div.offsetWidth + 'px'; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(160, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 10);
        await session.AdvanceAsync(clock, 250);

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be(width);
    }

    private static char Dominant((byte R, byte G, byte B, byte A) pixel)
        => pixel.R > 200 && pixel.B < 60 ? 'r' : pixel.B > 200 && pixel.R < 60 ? 'b' : '?';

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-custom-property-animations-" + Guid.NewGuid());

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
