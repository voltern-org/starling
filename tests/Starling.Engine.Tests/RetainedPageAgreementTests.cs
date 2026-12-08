// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Layout.Verification;
using Starling.Paint;

namespace Starling.Engine.Tests;

/// <summary>After every change a page's script or host makes, the boxes and pixels a page session
/// brings up to date from its retained styles and tree equal a layout of the same live document by a
/// style engine built from scratch.</summary>
[TestClass]
public sealed class RetainedPageAgreementTests
{
    private const int Rounds = 60;

    // Each key runs one change. The page picks the change's target with a generator seeded by the test.
    private const string Script = """
        <script>
        var seed = SEED;
        function next(n) { seed = (seed * 1103515245 + 12345) % 2147483648; return seed % n; }
        function pick(list) { return list[next(list.length)]; }
        function all(selector) { return Array.prototype.slice.call(document.querySelectorAll(selector)); }
        function toggle(el, name, values) {
          if (next(3) == 0) { el.removeAttribute(name); return name + ' removed'; }
          var value = pick(values); el.setAttribute(name, value); return name + '=' + value;
        }
        var adopted = new CSSStyleSheet();
        adopted.replaceSync('li.b { color: rgb(0, 90, 0) }');
        var steps = {
          a: function () {
            var s = document.getElementById('base');
            s.textContent = s.textContent.indexOf('padding-left: 4px') >= 0
              ? s.textContent.replace('padding-left: 4px', 'padding-left: 9px')
              : s.textContent.replace('padding-left: 9px', 'padding-left: 4px');
            return 'style text edit';
          },
          b: function () {
            var extra = document.getElementById('extra');
            if (extra) { extra.remove(); return 'style removed'; }
            var s = document.createElement('style'); s.id = 'extra';
            s.textContent = 'ul { margin-left: 12px } li:nth-child(3) { font-size: 20px }';
            document.head.appendChild(s); return 'style inserted';
          },
          c: function () { return toggle(document.getElementById('narrow'), 'media', ['(max-width: 300px)', '(min-width: 300px)', 'print']); },
          d: function () { var sheet = document.getElementById('base').sheet; sheet.disabled = !sheet.disabled; return 'disabled ' + sheet.disabled; },
          e: function () {
            document.adoptedStyleSheets = document.adoptedStyleSheets.length ? [] : [adopted];
            return 'adopted ' + document.adoptedStyleSheets.length;
          },
          f: function () {
            adopted.replaceSync(next(2) ? 'li.b { color: rgb(0, 90, 0) }' : 'li.b { color: rgb(90, 0, 0); padding-top: 3px }');
            return 'adopted text';
          },
          g: function () { return toggle(pick(all('td')), 'bgcolor', ['#ff0000', 'blue']); },
          h: function () { return toggle(pick(all('table, td, img')), 'width', ['40', '90', '20%']); },
          i: function () { return toggle(pick(all('td, p')), 'align', ['center', 'right']); },
          j: function () { return toggle(pick(all('li')), 'hidden', ['']); },
          k: function () { return next(2) ? toggle(pick(all('ul, li, p')), 'lang', ['fr', 'en']) : toggle(pick(all('ul, li, p')), 'dir', ['rtl', 'ltr']); },
          l: function () {
            var input = pick(all('input'));
            switch (next(4)) {
              case 0: input.checked = !input.checked; return 'checked ' + input.checked;
              case 1: input.disabled = !input.disabled; return 'disabled ' + input.disabled;
              case 2: input.value = input.value ? '' : 'x'; return 'value ' + input.value;
              default: return toggle(input, 'placeholder', ['p']);
            }
          },
          m: function () { var li = pick(all('li')); li.classList.toggle(pick(['a', 'b'])); return 'class ' + li.className; },
          n: function () {
            var hosts = all('div.box').filter(function (d) { return !d.shadowRoot; });
            if (!hosts.length) { return 'nothing'; }
            var root = hosts[0].attachShadow({ mode: 'open' });
            root.innerHTML = '<style>:host { border: 2px solid rgb(0, 0, 200) } p { color: rgb(200, 0, 0) } slot[name=s] { color: rgb(0, 0, 120) }'
              + ' ::slotted(span.a) { background-color: rgb(0, 200, 200) } slot.on::slotted(*) { padding-left: 6px } :host(.wide) { padding: 4px }</style>'
              + '<p part="x">shadow <slot></slot></p><slot name="s"></slot>';
            return 'shadow attached';
          },
          o: function () { return toggle(pick(all('div.box > span')), 'slot', ['s']); },
          p: function () {
            var sheet = document.getElementById('base').sheet;
            if (sheet.cssRules.length > 6) { sheet.deleteRule(sheet.cssRules.length - 1); return 'rule deleted'; }
            sheet.insertRule('li:nth-child(2n) { background-color: rgb(250, 250, 200) }', sheet.cssRules.length); return 'rule inserted';
          },
          q: function () { return toggle(pick(all('li, p')), 'style', ['color: rgb(1, 2, 200)', 'margin-left: 5px']); },
          r: function () {
            var hosts = all('div.box').filter(function (d) { return d.shadowRoot; });
            if (!hosts.length) { return 'nothing'; }
            var host = pick(hosts);
            switch (next(3)) {
              case 0: return toggle(host.shadowRoot.querySelector('p'), 'part', ['x', 'y', 'x y']);
              case 1: return toggle(host.shadowRoot.querySelector('slot'), 'class', ['on']);
              default: host.classList.toggle('wide'); return 'host class ' + host.className;
            }
          },
          s: function () { var span = pick(all('div.box > span')); span.classList.toggle('a'); return 'light class ' + span.className; },
          t: function () {
            var table = document.querySelector('table');
            switch (next(3)) {
              case 0: return toggle(table, 'cellpadding', ['0', '6']);
              case 1: return toggle(table, 'border', ['0', '2']);
              default: return toggle(table, 'cellspacing', ['1', '5']);
            }
          },
          u: function () { return next(2) ? toggle(document.body, 'text', ['#0000c0', 'green']) : toggle(pick(all('font')), pick(['color', 'size', 'face']), ['3', '+1', 'red', 'monospace']); }
        };
        document.addEventListener('keydown', function (e) { document.title = steps[e.key](); });
        </script>
        """;

    private const string Body = """
        <style id="base">
        body { margin: 0; font: 16px/20px sans-serif } li { display: block; min-height: 20px; padding-left: 4px }
        li.a { background-color: rgb(230, 230, 250) } li:lang(fr) { color: rgb(0, 120, 0) } :dir(rtl) { text-align: right }
        input:checked + label { color: rgb(200, 0, 0) } input:disabled { opacity: 0.5 } input:placeholder-shown { border-color: rgb(0, 200, 0) }
        p:has(input:checked) { border-left: 3px solid } ::part(x) { background-color: rgb(250, 230, 230) }
        div.box.wide::part(y) { color: rgb(0, 0, 250) } .box::part(x y) { padding-left: 7px }
        @scope (ul) to (li.b) { li { padding-top: 2px } } @scope (li.a) { :scope { border-left: 2px solid } }
        </style>
        <style id="narrow" media="(max-width: 300px)">li { margin-left: 20px } @media (min-resolution: 2dppx) { p { border-top: 2px solid } }</style>
        <ul><li>one</li><li class="a">two</li><li>three</li><li class="b">four</li><li>five</li></ul>
        <table width="200"><tr><td bgcolor="#00ff00">a</td><td align="right">b</td></tr></table>
        <p align="center"><input type="checkbox" id="c"><label for="c">check</label> <input placeholder="type"></p>
        <img width="30" height="10" alt=""> <font color="red">old</font>
        <div class="box"><span>light one</span><span>light two</span></div>
        <div class="box"><span>light three</span></div>
        """;

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task Frames_from_retained_styles_match_a_layout_from_scratch(int seed)
    {
        var random = new Random(seed);
        var path = Path.Combine(Path.GetTempPath(), "starling-retained-page-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><head></head><body>" + Body + Script.Replace("SEED", (seed * 7919).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) + "</body></html>");
        var viewport = new ViewportSize(400, 400);
        var scale = 1d;
        await using var session = new PageSession(new RenderOptions(viewport, 16));
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        using (await session.RenderAsync())
        {
        }

        var painter = new Painter();

        const string Keys = "abcdefghijklmnopqrstu";
        for (var round = 0; round < Rounds; round++)
        {
            string change;
            switch (random.Next(Keys.Length + 2))
            {
                case var host when host == Keys.Length:
                    viewport = new ViewportSize(viewport.Width == 400 ? 280 : 400, 400);
                    await session.ResizeAsync(viewport);
                    change = $"viewport {viewport.Width}";
                    break;
                case var host when host == Keys.Length + 1:
                    scale = scale == 1 ? 2 : 1;
                    await session.SetDeviceScaleAsync(scale);
                    change = $"scale {scale}";
                    break;
                case var key:
                    await session.PressKeyAsync(Keys[key].ToString());
                    change = (await session.GetStateAsync()).Title ?? "?";
                    break;
            }

            using (await session.RenderAsync())
            {
            }

            var page = await session.LaidOutPageAsync();
            var size = new Starling.Layout.Size(viewport.Width, viewport.Height);
            var (reference, _) = painter.LayoutDocumentWithStyle(
                page.Document, size, page.DefaultFontSize, images: null, page.Stylesheets.Resolve, page.WebFonts, nowMs: null,
                Starling.Css.Media.ColorScheme.Light, scale);
            LayoutVerifier.FindFirstDivergence(reference, page.Root).Should().BeNull($"round {round} after {change}");
            using var actual = painter.PaintLaidOut(page.Root, size, scrollState: null);
            using var expected = painter.PaintLaidOut(reference, size, scrollState: null);
            actual.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue($"the pixels in round {round} after {change}");
        }
    }
}
