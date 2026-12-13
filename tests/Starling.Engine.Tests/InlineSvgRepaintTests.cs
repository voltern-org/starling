// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A change to one shape of an inline <c>&lt;svg&gt;</c> paints the same
/// pixels as a page that had the changed state from the start.
/// </summary>
[TestClass]
[Spec("svg2", "https://www.w3.org/TR/SVG2/render.html")]
public sealed class InlineSvgRepaintTests
{
    private const string Grid = """
        <rect id="a" x="10" y="10" width="30" height="30"/>
        <rect id="b" x="35" y="20" width="30" height="30" fill-opacity="0.5"/>
        <circle id="c" cx="80" cy="80" r="15" stroke="#123" stroke-width="6"/>
        <rect id="d" x="60" y="5" width="30" height="20" stroke="#000" stroke-width="3" stroke-linejoin="miter"/>
        <path id="e" d="M5 95 L50 92 L5 89" fill="none" stroke="#06c" stroke-width="2" stroke-miterlimit="40"/>
        """;

    [SpecFact]
    [DataRow("#b{fill:#0a0}", "#b:hover{fill:#0a0}")]
    [DataRow("#b{transform:translate(20px,30px)}", "#b:hover{transform:translate(20px,30px)}")]
    [DataRow("#b{stroke:#f0f;stroke-width:12px}", "#b:hover{stroke:#f0f;stroke-width:12px}")]
    [DataRow("#b{display:none}", "#b:hover{opacity:0}")]
    [DataRow("#e{transform:translate(30px,0px)}", "#b:hover~#e{transform:translate(30px,0px)}")]
    public async Task A_hover_change_paints_as_the_changed_page_does(string changed, string hover)
    {
        using var files = new Pages();
        using var expected = await RenderAsync(files, "expected.html", changed);
        await using var session = await OpenAsync(files, "live.html", hover);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        await session.MoveAsync(50, 35);
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        Differences(after, expected).Should().Be(0);
        Differences(before, expected).Should().BeGreaterThan(0);
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
    public async Task An_animated_shape_paints_each_frame_as_a_still_page_does()
    {
        using var files = new Pages();
        using var expected = await RenderAsync(files, "expected.html", "#c{transform:translate(-25px,-25px)}");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(files, "live.html",
            "#c{animation:k 1s linear infinite}@keyframes k{from{transform:translate(0px,0px)}to{transform:translate(-50px,-50px)}}", clock);
        await session.AdvanceAsync(clock, 0);
        using var first = await session.ExportFrameAsync(CancellationToken.None);
        await session.AdvanceAsync(clock, 500);
        using var half = await session.ExportFrameAsync(CancellationToken.None);

        Differences(half, expected).Should().Be(0);
        Differences(first, expected).Should().BeGreaterThan(0);
    }

    [SpecFact]
    [DataRow("#a:hover{transform:translate(40px,40px)}", "#a{transform:translate(40px,40px)}")]
    [DataRow("#a:hover~g{transform:translate(30px,10px)}", "g{transform:translate(30px,10px)}")]
    [DataRow("#a:hover~#b{stroke:#00f;stroke-width:20px}", "#b{stroke:#00f;stroke-width:20px}")]
    public async Task Repeated_hover_changes_paint_as_each_still_page_does(string hover, string changed)
    {
        const string Shapes = """
            <rect id="a" x="5" y="5" width="20" height="20"/><rect id="b" x="60" y="60" width="20" height="20"/>
            <g><rect id="c" x="30" y="5" width="20" height="20"/><circle id="d" cx="20" cy="70" r="10"/></g>
            """;
        using var files = new Pages();
        using var plain = await StillAsync(files, "plain.html", "", Shapes);
        using var expected = await StillAsync(files, "expected.html", changed, Shapes);
        await using var session = await LiveAsync(files, "live.html", hover, Shapes);
        var frames = new List<Starling.Common.Image.RenderedBitmap>();
        try
        {
            foreach (var (x, y) in new[] { (10, 10), (95, 5), (10, 10), (95, 5), (10, 10) })
            {
                await session.MoveAsync(x, y);
                frames.Add(await session.ExportFrameAsync(CancellationToken.None));
            }

            frames.Select((frame, i) => Differences(frame, i % 2 == 0 ? expected : plain))
                .Should().AllSatisfy(count => count.Should().Be(0));
        }
        finally
        {
            frames.ForEach(frame => frame.Dispose());
        }
    }

    [SpecFact]
    public async Task A_shape_a_group_moved_repaints_where_it_now_is()
    {
        const string Shapes = """
            <rect id="b" x="5" y="80" width="10" height="10"/>
            <g id="g"><rect id="c" x="30" y="5" width="20" height="20"/></g>
            """;
        using var files = new Pages();
        using var expected = await StillAsync(files, "expected.html", "#b{fill:#0a0}#g{transform:translate(40px,55px)}#c{fill:#00f}", Shapes);
        await using var session = await LiveAsync(files, "live.html", "", Shapes + """
            <script>
              var steps = [
                function () { document.getElementById('b').style.fill = '#0a0'; },
                function () { document.getElementById('g').style.transform = 'translate(40px,55px)'; },
                function () { document.getElementById('c').style.fill = '#00f'; }];
              document.addEventListener('keydown', function () { steps.shift()(); });
            </script>
            """);
        using var first = await session.ExportFrameAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            await session.PressKeyAsync("a");
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
        }

        using var after = await session.ExportFrameAsync(CancellationToken.None);

        Differences(after, expected).Should().Be(0);
    }

    [SpecFact]
    public async Task A_text_change_after_a_hover_frame_paints_the_new_text()
    {
        const string Shapes = """<rect id="a" x="5" y="5" width="20" height="20"/><text id="t" x="5" y="80" font-size="20">AB</text>""";
        using var files = new Pages();
        using var expected = await StillAsync(files, "expected.html", "", Shapes.Replace(">AB<", ">BBBB<", StringComparison.Ordinal));
        await using var session = await LiveAsync(files, "live.html", "#a:hover{fill:#0a0}", Shapes + """
            <script>document.addEventListener('keydown', function () { document.getElementById('t').firstChild.data = 'BBBB'; });</script>
            """);
        await session.MoveAsync(10, 10);
        using var hovered = await session.ExportFrameAsync(CancellationToken.None);
        await session.MoveAsync(95, 95);
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        await session.PressKeyAsync("a");
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        Differences(after, expected).Should().Be(0);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/styling.html#PresentationAttributes", "6.6")]
    public async Task A_fill_attribute_write_after_a_hover_frame_paints_the_new_fill()
    {
        const string Shapes = """<rect id="a" x="5" y="5" width="20" height="20"/><rect id="b" x="50" y="50" width="30" height="30" fill="#00f"/>""";
        using var files = new Pages();
        using var expected = await StillAsync(files, "expected.html", "", Shapes.Replace("#00f", "#0a0", StringComparison.Ordinal));
        await using var session = await LiveAsync(files, "live.html", "#a:hover{fill:#0a0}", Shapes + """
            <script>document.addEventListener('keydown', function () { document.getElementById('b').setAttribute('fill', '#0a0'); });</script>
            """);
        await session.MoveAsync(10, 10);
        using var hovered = await session.ExportFrameAsync(CancellationToken.None);
        await session.MoveAsync(95, 95);
        using var left = await session.ExportFrameAsync(CancellationToken.None);
        await session.PressKeyAsync("a");
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        after.GetPixel(65, 65).Should().Be(((byte)0, (byte)170, (byte)0, (byte)255));
        Differences(after, expected).Should().Be(0);
    }

    private static async Task<PageSession> LiveAsync(Pages files, string name, string css, string shapes)
    {
        var url = files.Write(name, "<style>body{margin:0;background:#fff}svg{display:block}" + css + "</style>"
            + "<svg width=\"100\" height=\"100\" fill=\"#c33\">" + shapes + "</svg>");
        var session = new PageSession(new RenderOptions(new ViewportSize(100, 100), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task<Starling.Common.Image.RenderedBitmap> StillAsync(Pages files, string name, string css, string shapes)
    {
        await using var session = await LiveAsync(files, name, css, shapes);
        return await session.ExportFrameAsync(CancellationToken.None);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/linking.html#URLReference", "16.1.6")]
    public async Task A_hover_with_a_change_to_another_svgs_gradient_paints_the_new_gradient()
    {
        using var files = new Pages();
        var url = files.Write("cross.html", """
            <style>body{margin:0;background:#fff}svg{display:block}#h:hover{fill:#00f}</style>
            <svg style="display:none"><linearGradient id="g"><stop id="s" offset="0" stop-color="#f00"/></linearGradient></svg>
            <svg width="100" height="100"><rect width="50" height="100" fill="url(#g)"/><rect id="h" x="50" width="50" height="100"/></svg>
            <script>document.addEventListener('click', function () { document.getElementById('s').style.stopColor = '#0f0'; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 100), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        await session.ClickAsync(75, 50);
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        before.GetPixel(25, 50).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        after.GetPixel(25, 50).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        after.GetPixel(75, 50).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
    [DataRow("#c{transform:translate(-25px,-25px)}", "#c{animation:k 1s linear infinite}@keyframes k{from{transform:translate(0px,0px)}to{transform:translate(-50px,-50px)}}")]
    [DataRow("#b{fill:#0a0}", "#b{animation:k 1s steps(2,jump-none) infinite}@keyframes k{from{fill:#c33}to{fill:#0a0}}")]
    public async Task An_engine_frame_paints_an_animated_shape_as_a_still_page_does(string still, string animated)
    {
        using var files = new Pages();
        using var expected = await RenderAsync(files, "expected.html", still);
        var engine = new StarlingEngine();
        var url = files.Write("live.html", "<style>body{margin:0;background:#fff}svg{display:block}" + animated + "</style>"
            + "<svg width=\"100\" height=\"100\" fill=\"#c33\">" + Grid + "</svg>");
        var laid = await engine.LayoutPageAsync(url, new RenderOptions(new ViewportSize(100, 100), 16), CancellationToken.None);
        laid.IsOk.Should().BeTrue();
        using var page = laid.Value;

        using var first = engine.RenderFrame(page, 0);
        using var half = engine.RenderFrame(page, 500);

        Differences(half, expected).Should().Be(0);
        Differences(first, expected).Should().BeGreaterThan(0);
    }

    private const string RandomPage = """
        <style>body{margin:0;background:#fff}svg{display:block}.hot{fill:#0a0;stroke:#00f;stroke-width:3px}
        #s1:hover{fill:#f0f}#g0:hover>circle{stroke:#000;stroke-width:5px}.tint{fill:#09c}</style>
        <svg id="main" width="200" height="100">
          <defs>
            <linearGradient id="lg"><stop id="st0" offset="0" stop-color="#f00"/><stop id="st1" offset="1" stop-color="#00f"/></linearGradient>
            <clipPath id="cp"><circle id="cpc" cx="150" cy="50" r="30"/></clipPath>
            <rect id="tmpl" width="20" height="20" fill="#963"/>
          </defs>
          <rect id="s0" x="5" y="5" width="40" height="30" fill="url(#lg)"/>
          <rect id="s1" x="50" y="5" width="30" height="30" fill="#c33"/>
          <g id="g0" transform="translate(0,40)"><circle id="s2" cx="20" cy="20" r="15" fill="#36c" stroke="#123" stroke-width="2"/><path id="s3" d="M40 5 L80 35 L40 35 Z" fill="#3a6"/></g>
          <rect id="s4" x="120" y="10" width="70" height="80" fill="#fa0" clip-path="url(#cp)"/>
          <use id="u0" href="#tmpl" x="90" y="60"/>
          <rect id="s5" x="90" y="10" width="20" height="40" fill="url(#xg)"/>
          <rect id="s6" x="150" y="92" width="40" height="6" fill="url(#yg)"/>
          <g id="g1" fill="#09c"><rect id="s7" class="tint" x="120" y="92" width="25" height="6"/><rect id="s8" x="120" y="86" width="25" height="5"/></g>
          <text id="t0" x="5" y="96" font-size="12">Hi</text>
        </svg>
        <svg width="0" height="0" style="position:absolute"><linearGradient id="xg"><stop id="xs" offset="0" stop-color="#0c0"/></linearGradient></svg>
        <svg width="20" height="20" style="position:absolute;left:170px;top:105px"><linearGradient id="yg"><stop id="ys" offset="0" stop-color="#909"/></linearGradient><rect width="20" height="20" fill="url(#yg)"/></svg>
        <p id="p">tail</p>
        """;

    // Each operation is a script statement over the page above; one runs per key press.
    private static string RandomOperation(Random random, int step)
    {
        string Shape() => new[] { "s0", "s1", "s2", "s3", "s4", "s5", "u0", "n" + random.Next(step + 1) }[random.Next(8)];
        string Color() => $"rgb({random.Next(256)},{random.Next(256)},{random.Next(256)})";
        int N(int max) => random.Next(max);
        return random.Next(18) switch
        {
            0 => $"e('{Shape()}', x => x.setAttribute('fill', '{Color()}'))",
            1 => $"e('{Shape()}', x => x.setAttribute(x.localName == 'circle' ? 'cx' : 'x', '{N(150)}'))",
            2 => $"e('{(N(3) == 0 ? "g0" : Shape())}', x => x.style.transform = 'translate({N(40) - 20}px,{N(40) - 20}px)')",
            3 => $"e('{Shape()}', x => x.classList.toggle('hot'))",
            4 => $"e('{Shape()}', x => x.setAttribute('stroke-dasharray', '{N(8) + 1} {N(6)}'))",
            5 => $"e('{Shape()}', x => x.style.strokeWidth = '{N(10)}px')",
            6 => N(2) == 0 ? $"e('st0', x => x.setAttribute('stop-color', '{Color()}'))" : $"e('st1', x => x.style.stopColor = '{Color()}')",
            7 => $"e('cpc', x => x.setAttribute('r', '{N(40) + 5}'))",
            8 => $"e('tmpl', x => x.setAttribute('width', '{N(30) + 5}'))",
            9 => $"e('{(N(2) == 0 ? "xs" : "ys")}', x => x.setAttribute('stop-color', '{Color()}'))",
            10 => $"add('n{step}', {N(180)}, {N(90)}, '{Color()}', {N(10)})",
            11 => $"e('{Shape()}', x => x.remove())",
            12 => $"e('p', x => x.firstChild.data = 'tail {N(100)}')",
            13 => "e('lg', x => x.id = 'lg2') || e('lg2', x => x.id = 'lg')",
            14 => $"e('t0', x => x.firstChild.data = 'Hi{new string('i', N(5))}')",
            15 => $"e('g1', x => x.setAttribute('fill', '{(N(2) == 0 ? "#09c" : Color())}'))",
            16 => $"e('{(N(2) == 0 ? "g0" : "g1")}', x => x.style.display = x.style.display ? '' : 'none')",
            _ => $"e('s3', x => x.setAttribute('d', 'M{N(60)} {N(40)} L80 35 L40 {N(40)} Z'))",
        };
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    public async Task Each_frame_after_random_svg_changes_paints_as_the_same_page_from_scratch(int seed)
    {
        const int Steps = 24;
        var random = new Random(seed);
        var operations = Enumerable.Range(0, Steps).Select(step => "function () { " + RandomOperation(random, step) + "; }").ToArray();
        var script = $$"""
            <script>
              function e(id, f) { var x = document.getElementById(id); if (x) { f(x); return true; } return false; }
              function add(id, x, y, fill, at) {
                var r = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
                r.id = id; r.setAttribute('x', x); r.setAttribute('y', y); r.setAttribute('width', 15); r.setAttribute('height', 12);
                r.setAttribute('fill', fill);
                var main = document.getElementById('main');
                main.insertBefore(r, main.children[Math.min(main.children.length - 1, at)]);
              }
              var ops = [{{string.Join(",\n", operations)}}];
              document.addEventListener('keydown', function () { ops.shift()(); });
            </script>
            """;
        using var files = new Pages();
        await using var live = new PageSession(new RenderOptions(new ViewportSize(200, 130), 16));
        (await live.NavigateLoadedAsync(files.Write("live.html", RandomPage + script))).IsOk.Should().BeTrue();
        using var first = await live.ExportFrameAsync(CancellationToken.None);
        (double X, double Y) pointer = (199, 129);
        for (var step = 0; step < Steps; step++)
        {
            await live.PressKeyAsync("a");
            if (random.Next(3) == 0)
            {
                pointer = (random.Next(200), random.Next(100));
            }

            // A still pointer keeps its hover target when content moves under it, so each frame moves it.
            await live.MoveAsync(pointer.X, pointer.Y);

            using var frame = await live.ExportFrameAsync(CancellationToken.None);
            var html = (await live.QueryAsync("html"))[0].Html;
            await using var still = new PageSession(new RenderOptions(new ViewportSize(200, 130), 16));
            (await still.NavigateLoadedAsync(files.WriteDocument($"still{step}.html", html))).IsOk.Should().BeTrue();
            await still.MoveAsync(pointer.X, pointer.Y);
            using var expected = await still.ExportFrameAsync(CancellationToken.None);

            Differences(frame, expected, 200, 130).Should().Be(0,
                $"step {step} of seed {seed}, {operations[step]}, differs in {DifferenceBounds(frame, expected, 200, 130)}: {html}");
        }
    }

    private static async Task<PageSession> OpenAsync(Pages files, string name, string css, ManualPageClock? clock = null)
    {
        var url = files.Write(name, "<style>body{margin:0;background:#fff}svg{display:block}" + css + "</style>"
            + "<svg width=\"100\" height=\"100\" fill=\"#c33\">" + Grid + "</svg>");
        var options = new RenderOptions(new ViewportSize(100, 100), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task<Starling.Common.Image.RenderedBitmap> RenderAsync(Pages files, string name, string css)
    {
        await using var session = await OpenAsync(files, name, css);
        return await session.ExportFrameAsync(CancellationToken.None);
    }

    private static string DifferenceBounds(Starling.Common.Image.RenderedBitmap a, Starling.Common.Image.RenderedBitmap b, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        var sample = "";
        var worst = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
                    var (pa, pb) = (a.GetPixel(x, y), b.GetPixel(x, y));
                    var d = Math.Max(Math.Max(Math.Abs(pa.R - pb.R), Math.Abs(pa.G - pb.G)), Math.Abs(pa.B - pb.B));
                    if (d > worst)
                    {
                        worst = d;
                        sample = $"{x},{y} is {pa} not {pb}";
                    }
                }
            }
        }

        return $"x {left}..{right}, y {top}..{bottom}, worst {sample}";
    }

    private static int Differences(Starling.Common.Image.RenderedBitmap a, Starling.Common.Image.RenderedBitmap b, int width = 100, int height = 100)
    {
        var count = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-svg-repaint-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public string WriteDocument(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html>" + html);
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
