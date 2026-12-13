// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionAttributeInvalidationTests
{
    [TestMethod]
    [DataRow("data-count")]
    [DataRow("data-reactid")]
    [DataRow("data-state")]
    [DataRow("aria-valuenow")]
    [DataRow("jsdata")]
    [DataRow("x-bookkeeping")]
    public async Task Timer_writing_an_attribute_nothing_renders_keeps_the_frame_clean(string attribute)
    {
        using var files = new Pages();
        var url = files.Write("bookkeeping.html", $$"""
            <style>body{margin:0;height:400px}#box{width:40px;height:40px;background:rgb(255,0,0)}#box::after{content:attr(data-other)}
            [data-unrelated]{color:rgb(0,0,255)}</style>
            <div id=box>text</div>
            <script>var n = 0; document.addEventListener('click', function(){
              setInterval(function(){ document.getElementById('box').setAttribute('{{attribute}}', String(++n)); }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(100, 100);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        foreach (var time in new long[] { 150, 250, 350 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"no rule or engine code reads {attribute}");
        }

        (await session.QueryAsync("#box")).Single().Html.Should().Contain($"{attribute}=\"3\"");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeTrue();
    }

    [TestMethod]
    [DataRow("#box[data-x=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x^=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x$=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x*=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x~=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box[data-x|=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box:not([data-x]){background:rgb(0,0,255)}")]
    [DataRow("#box:is(p, [data-x]){background:rgb(0,0,255)}")]
    [DataRow("[data-x] > span{display:block;height:20px;background:rgb(0,0,255)}")]
    [DataRow("@media (min-width: 1px){#box[data-x]{background:rgb(0,0,255)}}")]
    [DataRow("#box::after{content:attr(data-x)}")]
    [DataRow("#box{--label:attr(data-x)}#box::after{content:var(--label)}")]
    public async Task Timer_writing_an_attribute_a_stylesheet_reads_changes_the_next_frame(string rule)
    {
        using var files = new Pages();
        var url = files.Write("styled.html", $$"""
            <style>body{margin:0;height:400px}#box{width:80px;height:40px;background:rgb(255,0,0)}{{rule}}</style>
            <div id=box><span>in</span></div>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ document.getElementById('box').setAttribute('data-x', '2'); }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(100, 100);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeFalse("the rule reads data-x");
    }

    [TestMethod]
    [DataRow("#x{width:100px}", ".t", "", "x", "100")]
    [DataRow("#x{width:100px}", ".t", "x", "", "50")]
    [DataRow("#x + p{width:100px}", "#m2", "", "x", "100")]
    [DataRow("p:has(~ #x){width:100px}", "#m1", "y", "x", "100")]
    [DataRow("p:has(~ #x){width:100px}", "#m1", "x", "y", "50")]
    [DataRow("[id=x] span{width:100px}", "#s", "y", "x", "100")]
    public async Task Script_geometry_after_an_id_write_while_loading_reads_the_new_style(string rule, string measured, string before, string after,
        string width)
    {
        using var files = new Pages();
        var url = files.Write("ids.html", $$"""
            <style>body{margin:0;height:400px}p,div,span{display:block;width:50px}{{rule}}</style>
            <section><p id=m1>a</p><div class=t {{(before.Length == 0 ? "" : $"id={before}")}}>b<span id=s>c</span></div><p id=m2>d</p></section>
            <script>
              var m = document.querySelector('{{measured}}');
              m.offsetWidth;
              var t = document.querySelector('.t');
              if ('{{after}}') { t.id = '{{after}}'; } else { t.removeAttribute('id'); }
              document.body.setAttribute('data-w', String(m.offsetWidth));
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("body")).Single().Html.Should().Contain($"data-w=\"{width}\"");
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#checked", "13.2")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#indeterminate", "13.3")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#relational", "14.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#pseudo-classes", "4.16.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#radio-button-state-(type=radio)", "4.10.5.1.18")]
    [DataRow("input:checked + span", "<input id=c type=checkbox><span id=m></span>", "c.click()", "50 100")]
    [DataRow("input:checked + span", "<input id=c type=checkbox checked><span id=m></span>", "c.checked = false", "100 50")]
    [DataRow("input:checked ~ div span", "<input id=c type=checkbox><div><span id=m></span></div>", "c.click()", "50 100")]
    [DataRow("input:checked ~ label div span span:nth-child(2)", "<input id=c type=checkbox><label><div><span><span></span><span id=m></span></span></div></label>", "c.click()", "50 100")]
    [DataRow("#none", "<style>#m{display:none} input:checked ~ #m{display:flex}</style><input id=c type=checkbox><div id=m>x</div>", "c.click()", "0 300")]
    [DataRow("section:has(:checked)", "<section id=m><div><input id=c type=checkbox></div></section>", "c.click()", "50 100")]
    [DataRow("input:checked + span", "<input type=radio name=g checked><span id=m></span><input id=c type=radio name=g>", "c.click()", "100 50")]
    [DataRow("input:indeterminate + span", "<input type=radio name=g><span id=m></span><input id=c type=radio name=g>", "c.click()", "100 50")]
    [DataRow("input:indeterminate + span", "<input type=radio name=g><span id=m></span><input id=c type=radio name=g checked>", "c.checked = false", "50 100")]
    [DataRow("input:indeterminate + span", "<input type=radio name=h><span id=m></span><input id=c type=radio name=g>", "c.click()", "100 100")]
    [DataRow("input:invalid + span", "<input id=c type=checkbox required><span id=m></span>", "c.click()", "100 50")]
    [DataRow("form:invalid", "<form id=m><input id=c type=checkbox required></form>", "c.click()", "100 50")]
    [DataRow("form:valid", "<form id=m><div><input id=c type=checkbox required checked></div></form>", "c.checked = false", "100 50")]
    [DataRow("fieldset:valid", "<fieldset id=m><div><input id=c type=checkbox required></div></fieldset>", "c.click()", "50 100")]
    [DataRow("form:invalid", "<form id=m><input type=radio name=g required><input id=c type=radio name=g></form>", "c.click()", "100 50")]
    [DataRow("input:invalid + span", "<input type=radio name=g required><span id=m></span><input id=c type=radio name=g>", "c.click()", "100 50")]
    [DataRow("input:default + span", "<input id=c type=checkbox checked><span id=m></span>", "c.checked = false", "100 100")]
    public async Task Script_geometry_after_a_checkedness_change_reads_the_new_style(string selector, string markup, string action, string widths)
    {
        using var files = new Pages();
        var url = files.Write("checked.html", $$"""
            <style>body{margin:0;height:400px}span,section,form,fieldset{display:block;width:50px;margin:0;padding:0;border:0}
            {{selector}}{width:100px}</style>
            {{markup}}
            <script>
              var c = document.getElementById('c');
              var m = document.getElementById('m');
              var before = m.offsetWidth;
              {{action}};
              document.title = before + ' ' + m.offsetWidth;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 200), 16));

        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be(widths);
    }

    [TestMethod]
    public async Task Moving_a_child_to_another_slot_changes_the_next_frame()
    {
        using var files = new Pages();
        var url = files.Write("slot.html", """
            <style>body{margin:0;height:400px}#item{display:block;width:40px;height:40px;background:rgb(255,0,0)}</style>
            <div id=host><span id=item slot=a></span></div>
            <script>
            document.getElementById('host').attachShadow({mode:'open'}).innerHTML =
              '<div style="height:40px"><slot name=a></slot></div><div style="height:40px"><slot name=b></slot></div>';
            document.addEventListener('click', function(){
              setTimeout(function(){ document.getElementById('item').setAttribute('slot', 'b'); }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(100, 100);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(10, 10).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "the item starts in the first slot");

        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(10, 50).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    [TestMethod]
    public async Task Inline_style_attr_reference_changes_the_next_frame()
    {
        using var files = new Pages();
        var url = files.Write("inline-attr.html", """
            <style>body{margin:0;height:400px}#box{height:40px;background:rgb(255,0,0)}</style>
            <div id=box data-w="20px" style="width:attr(data-w length, 20px)"></div>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ document.getElementById('box').setAttribute('data-w', '90px'); }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(100, 100);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(60, 10).Should().NotBe(((byte)255, (byte)0, (byte)0, (byte)255), "the box starts 20px wide");

        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(60, 10).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    [TestMethod]
    [DataRow("#box[data-x=\"2\"]{background:rgb(0,0,255)}")]
    [DataRow("#box::after{content:attr(data-x)}")]
    public async Task Rule_added_after_earlier_writes_makes_later_writes_change_the_frame(string rule)
    {
        using var files = new Pages();
        var url = files.Write("late-rule.html", $$"""
            <style>body{margin:0;height:400px}#box{width:80px;height:40px;background:rgb(255,0,0)}</style>
            <div id=box></div>
            <script>
            var box = document.getElementById('box');
            box.setAttribute('data-x', '1');
            box.getBoundingClientRect();
            var sheet = document.createElement('style');
            sheet.textContent = '{{rule.Replace("\"", "\\\"")}}';
            document.head.appendChild(sheet);
            document.addEventListener('click', function(){
              setTimeout(function(){ box.setAttribute('data-x', '2'); }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(100, 100);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.Rgba.AsSpan().SequenceEqual(before.Rgba).Should().BeFalse("the late rule reads data-x");
    }

    [TestMethod]
    [DataRow("content: attr()", "#wrap,#t{display:block;width:60px}#t::after{content:attr(data-x)}", "<span id=t data-x=a></span>",
        "t.setAttribute('data-x', 'a much longer generated text')")]
    [DataRow("custom property attr()", "#wrap,#t{display:block;width:60px}#t{--label:attr(data-x)}#t::after{content:var(--label)}", "<span id=t data-x=a></span>",
        "t.setAttribute('data-x', 'a much longer generated text')")]
    [DataRow("alt text", "", "<img id=t alt=x>", "t.setAttribute('alt', 'a much longer replacement text')")]
    [DataRow("aria-label fallback text", "", "<img id=t aria-label=x>",
        "t.setAttribute('aria-label', 'a much longer replacement text')")]
    [DataRow("title fallback text", "", "<img id=t title=x>", "t.setAttribute('title', 'a much longer replacement text')")]
    [DataRow("[title] rule", "#t[title]{padding-left:50px}", "<span id=t>x</span>", "t.setAttribute('title', 'tip')")]
    [DataRow("[aria-expanded] rule", "#t[aria-expanded=true]{padding-left:50px}", "<span id=t aria-expanded=false>x</span>",
        "t.setAttribute('aria-expanded', 'true')")]
    [DataRow(":link", "#t:link{padding-left:50px}", "<a id=t>x</a>", "t.setAttribute('href', 'https://example.com/')")]
    [DataRow(":any-link removed", "#t:any-link{padding-left:50px}", "<a id=t href='https://example.com/'>x</a>",
        "t.removeAttribute('href')")]
    [DataRow(":read-write", "#t:read-write{padding-left:50px}", "<span id=t>x</span>", "t.setAttribute('contenteditable', '')")]
    [DataRow(":read-write inherited", "#t:read-write{padding-left:50px}", "<div id=outer><span id=t>x</span></div>",
        "document.getElementById('outer').setAttribute('contenteditable', 'true')")]
    [DataRow(":dir()", "#t:dir(rtl){padding-left:50px}", "<span id=t>x</span>", "t.setAttribute('dir', 'rtl')")]
    [DataRow(":lang()", "#t:lang(fr){padding-left:50px}", "<span id=t>x</span>", "t.setAttribute('lang', 'fr')")]
    [DataRow(":required", "#t:required{padding-left:50px}", "<input id=t>", "t.setAttribute('required', '')")]
    [DataRow(":read-only", "#t:read-only{padding-left:50px}", "<input id=t>", "t.setAttribute('readonly', '')")]
    [DataRow(":placeholder-shown", "#t:placeholder-shown{padding-left:50px}", "<input id=t>", "t.setAttribute('placeholder', 'hint')")]
    [DataRow("input size", "", "<input id=t>", "t.setAttribute('size', '60')")]
    [DataRow("list start", "li{list-style-position:inside}", "<ol id=list><li>x</li></ol>",
        "document.getElementById('list').setAttribute('start', '100000')")]
    public async Task Geometry_read_straight_after_an_attribute_write_sees_the_write(
        string name, string rule, string markup, string write)
    {
        using var files = new Pages();
        var url = files.Write("geometry.html", $$"""
            <style>body{margin:0;height:400px}#wrap,#t{display:inline-block}{{rule}}</style>
            <div id=wrap>{{markup}}</div>
            <script>document.addEventListener('click', function(){
              var t = document.getElementById('t');
              var wrap = document.getElementById('wrap');
              var size = function(){ var r = wrap.getBoundingClientRect(); return r.width + 'x' + r.height; };
              var before = size();
              {{write}};
              var after = size();
              document.title = before === after ? 'stale ' + before : 'fresh';
            });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var clicked = await session.ClickAsync(500, 150);

        clicked.Value.Title.Should().Be("fresh", $"the {name} write changes the element's box");
    }

    [TestMethod]
    [DataRow("#t{display:inline-block}#t[data-x^=\"2\"]{padding-left:50px}")]
    [DataRow("#t{display:block;width:60px}#t::after{content:attr(data-x)}")]
    public async Task Geometry_read_after_a_late_rule_sees_a_later_attribute_write(string rule)
    {
        using var files = new Pages();
        var url = files.Write("late-geometry.html", $$"""
            <style>body{margin:0;height:400px}</style>
            <span id=t>x</span>
            <script>
            var t = document.getElementById('t');
            t.setAttribute('data-x', '1');
            var size = function(){ var r = t.getBoundingClientRect(); return r.width + 'x' + r.height; };
            var first = size();
            var sheet = document.createElement('style');
            sheet.textContent = '{{rule.Replace("\"", "\\\"")}}';
            document.head.appendChild(sheet);
            var before = size();
            t.setAttribute('data-x', '2 with a much longer generated text');
            var after = size();
            document.title = before !== after ? 'fresh' : 'stale ' + first + ' ' + before + ' ' + after;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 200), 16));

        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be("fresh");
    }

    [TestMethod]
    public async Task Geometry_read_after_unread_attribute_writes_still_sees_other_changes()
    {
        using var files = new Pages();
        var url = files.Write("unread-geometry.html", """
            <style>body{margin:0;height:400px}#t{display:inline-block;width:70px}</style>
            <span id=t>x</span>
            <script>document.addEventListener('click', function(){
              var t = document.getElementById('t');
              t.setAttribute('data-x', '1');
              t.style.width = '90px';
              t.setAttribute('data-x', '2');
              document.title = String(t.getBoundingClientRect().width);
            });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var clicked = await session.ClickAsync(500, 150);

        clicked.Value.Title.Should().Be("90");
    }

    [TestMethod]
    [DataRow("#t[data-x=\"2\"]{padding-left:50px}", "t.setAttribute('data-x', '2')")]
    [DataRow("#t:any-link{padding-left:50px}", "t.setAttribute('href', 'https://example.com/')")]
    public async Task Computed_style_read_before_any_layout_sees_an_attribute_write(string rule, string write)
    {
        using var files = new Pages();
        var url = files.Write("computed.html", $$"""
            <style>body{margin:0;height:400px}{{rule}}</style>
            <a id=t>x</a>
            <script>
            var t = document.getElementById('t');
            var before = getComputedStyle(t).paddingLeft;
            {{write}};
            document.title = before + ' ' + getComputedStyle(t).paddingLeft;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 200), 16));

        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be("0px 50px");
    }

    [TestMethod]
    public async Task Computed_style_read_after_a_late_rule_sees_a_later_attribute_write()
    {
        using var files = new Pages();
        var url = files.Write("late-computed.html", """
            <style>body{margin:0;height:400px}</style>
            <span id=t data-x=1>x</span>
            <script>
            var t = document.getElementById('t');
            t.getBoundingClientRect();
            var sheet = document.createElement('style');
            sheet.textContent = '#t[data-x="2"]{padding-left:50px}';
            document.head.appendChild(sheet);
            var before = getComputedStyle(t).paddingLeft;
            t.setAttribute('data-x', '2');
            document.title = before + ' ' + getComputedStyle(t).paddingLeft;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(600, 200), 16));

        var loaded = await session.NavigateLoadedAsync(url);

        loaded.Value.Title.Should().Be("0px 50px");
    }

    [TestMethod]
    [DataRow("r.setAttribute('width', '50')")]
    [DataRow("r.width.baseVal.value = 50")]
    public async Task Writing_a_shape_attribute_inside_an_inline_svg_repaints_the_svg(string write)
    {
        using var files = new Pages();
        var url = files.Write("svg-shape.html", $$"""
            <style>body{margin:0;height:400px}svg{display:block}</style>
            <svg width="100" height="20"><rect id=r width="10" height="20" fill="rgb(255,0,0)"/></svg>
            <script>document.addEventListener('click', function(){
              setTimeout(function(){ var r = document.getElementById('r'); {{write}}; }, 100);
            });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(110, 110);
        using var before = await session.ExportFrameAsync(CancellationToken.None);
        before.GetPixel(30, 10).Should().NotBe(((byte)255, (byte)0, (byte)0, (byte)255), "the rect starts 10px wide");

        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        after.GetPixel(30, 10).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        after.GetPixel(70, 10).Should().NotBe(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-attributes-" + Guid.NewGuid());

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
