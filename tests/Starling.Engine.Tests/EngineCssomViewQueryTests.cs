// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// CSSOM View queries that script answers from the engine's laid-out box tree:
/// <c>document.elementFromPoint</c>, <c>element.checkVisibility</c> and
/// <c>document.scrollingElement</c>. Each page writes what it read into
/// <c>#out</c>, which sits at the top of the page so that the boxes under test
/// keep fixed positions below it.
/// </summary>
[TestClass]
public sealed class EngineCssomViewQueryTests
{
    private static readonly RenderOptions DefaultOptions = new(new ViewportSize(800, 600), 16f);

    [SpecFact]
    [Spec("css-overscroll-1", "https://drafts.csswg.org/css-overscroll/#overscroll-behavior-properties")]
    public async Task Logical_overscroll_longhands_follow_the_scrollers_writing_mode()
    {
        var outcome = await RenderHtmlAsync("""
            <div id="target" style="writing-mode:vertical-rl;overscroll-behavior-inline:none;overscroll-behavior-block:chain"></div>
            <p id="out"></p>
            <script>
              const target = document.getElementById('target');
              const style = getComputedStyle(target);
              document.getElementById('out').textContent = [style.overscrollBehaviorX, style.overscrollBehaviorY,
                style.overscrollBehaviorBlock, style.overscrollBehaviorInline].join('|');
            </script>
            """);

        outcome.DisplayText.Should().Contain("chain|none|chain|none");
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#box-insets")]
    public async Task Sticky_percentage_insets_use_the_nearest_scroll_container()
    {
        var result = await RenderHtmlAsync("""
            <body style="margin:0">
              <div style="overflow:hidden;width:300px;height:100px">
                <div style="width:80px;height:40px">
                  <div id="sticky" style="position:sticky;top:25%;left:10%"></div>
                </div>
              </div>
              <p id="out"></p><script>
                const css = getComputedStyle(document.getElementById('sticky'));
                document.getElementById('out').textContent = [css.top, css.left, css.bottom].join(' ');
              </script>
            </body>
            """);

        result.DisplayText.Should().Contain("25px 30px auto");
    }

    [SpecFact]
    [Spec("cssom", "https://drafts.csswg.org/cssom/#resolved-values")]
    public async Task Positioned_insets_resolve_against_the_containing_block()
    {
        var outcome = await RenderHtmlAsync("""
            <body style="margin:0">
              <div style="position:relative;width:160px;height:80px;padding:10px;border:5px solid">
                <div id="abs" style="position:absolute;left:10%;bottom:20%;width:12px;height:8px"></div>
                <div id="rel" style="position:relative;left:10%;bottom:20%"></div>
                <div id="logical" style="direction:rtl;position:absolute;inset-inline-start:calc(25% - 5px);width:10px"></div>
                <div id="stat" style="left:10%"></div>
              </div>
              <p id="out"></p>
              <script>
                function offsets(id) {
                  const css = getComputedStyle(document.getElementById(id));
                  return [css.left, css.right, css.top, css.bottom].join(' ');
                }
                const logical = getComputedStyle(document.getElementById('logical'));
                document.getElementById('out').textContent = [offsets('abs'), offsets('rel'), offsets('stat'),
                  logical.insetInlineStart, logical.left].join('|');
              </script>
            </body>
            """);

        outcome.DisplayText.Should().Contain("18px 150px 72px 20px|16px -16px -16px 16px|10% auto auto auto|40px|130px");
    }

    [SpecFact]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#content-visibility")]
    public async Task Hidden_contents_exclude_descendants_from_hit_testing_until_revealed()
    {
        var outcome = await RenderHtmlAsync("""
            <body style="margin:0">
              <div id="host" style="content-visibility:hidden;height:40px">
                <div id="child" style="position:relative;z-index:1;width:40px;height:40px"></div>
              </div>
              <p id="out"></p>
              <script>
                const host = document.getElementById('host');
                const child = document.getElementById('child');
                const before = [document.elementFromPoint(10, 10).id, host.checkVisibility(), child.checkVisibility()];
                host.style.contentVisibility = 'visible';
                const after = [document.elementFromPoint(10, 10).id, child.checkVisibility()];
                document.getElementById('out').textContent = before.join(',') + ' then ' + after.join(',');
              </script>
            </body>
            """);

        outcome.DisplayText.Should().Contain("host,true,false then child,true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementfrompoint", "5")]
    public async Task elementFromPoint_returns_the_topmost_laid_out_element_at_a_viewport_point()
    {
        var html = @"<!doctype html><html><body style='margin:0'>
            <div id='a' style='position:absolute;left:0;top:100px;width:200px;height:100px'>
              <div id='b' style='margin-left:50px;width:50px;height:50px'></div>
            </div>
            <div id='fixed' style='position:fixed;left:300px;top:100px;width:50px;height:50px'></div>
            <div id='tall' style='position:absolute;left:0;top:500px;width:10px;height:2000px'></div>
            <p id='out' style='margin:0;height:20px'>?</p>
            <script>
                function at(x, y) { var e = document.elementFromPoint(x, y); return e === null ? 'null' : (e.id || e.localName); }
                var seen = [at(10, 110), at(60, 110), at(60, 160), at(310, 110), at(700, 300), at(900, 10), at(10, -5)];
                window.scrollTo(0, 100);
                seen.push(at(60, 10), at(310, 110), at(700, 300));
                document.getElementById('out').textContent = 'hits=' + seen.join(',');
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("hits=a,b,a,fixed,html,null,null,b,fixed,html");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementsfrompoint", "5")]
    public async Task elementsFromPoint_lists_every_element_at_a_point_topmost_first()
    {
        var html = @"<!doctype html><html><body style='margin:0'>
            <div id='a' style='position:absolute;left:0;top:100px;width:200px;height:100px'>
              <div id='b' style='margin-left:50px;width:50px;height:50px'></div>
            </div>
            <div id='over' style='position:absolute;left:40px;top:120px;width:30px;height:30px;z-index:1'></div>
            <div id='ghost' style='position:absolute;left:40px;top:120px;width:30px;height:30px;z-index:2;pointer-events:none'></div>
            <p id='out' style='margin:0;height:20px'>?</p>
            <script>
                function all(x, y) { return document.elementsFromPoint(x, y).map(function (e) { return e.id || e.localName; }).join('>'); }
                document.getElementById('out').textContent = 'stacks=' + [all(60, 130), all(10, 110), all(700, 300), all(-1, 5), all(900, 5)].join('|')
                    + ' array=' + Array.isArray(document.elementsFromPoint(1, 1));
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("stacks=over>b>a>html|a>html|html|| array=true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-clienttop", "7")]
    public async Task clientTop_and_clientLeft_report_the_border_widths_of_a_non_inline_box()
    {
        var html = @"<!doctype html><html><body style='margin:0'>
            <p id='out'>?</p>
            <div id='box' style='border-style:solid;border-width:7px 3px 2px 5px;padding:4px;width:50px'>x</div>
            <span id='inline' style='border:9px solid'>x</span>
            <span id='ib' style='display:inline-block;border:6px solid'>x</span>
            <div id='unstyled'>x</div>
            <div id='none' style='display:none;border:4px solid'>x</div>
            <script>
                function edges(id) { var e = document.getElementById(id); return id + '=' + e.clientTop + ',' + e.clientLeft; }
                document.getElementById('out').textContent = [
                    edges('box'), edges('inline'), edges('ib'), edges('unstyled'), edges('none'),
                    'detached=' + document.createElement('div').clientTop
                ].join(' ');
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("box=7,5 inline=0,0 ib=6,6 unstyled=0,0 none=0,0 detached=0");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-checkvisibility", "7")]
    public async Task checkVisibility_reports_whether_an_element_has_a_box_and_passes_the_requested_checks()
    {
        var html = @"<!doctype html><html><body style='margin:0'>
            <p id='out'>?</p>
            <div id='shown'>shown</div>
            <div id='none' style='display:none'><span id='inNone'>x</span></div>
            <div id='contents' style='display:contents'><span id='inContents'>x</span></div>
            <div id='hidden' style='visibility:hidden'><span id='inHidden'>x</span><span id='revealed' style='visibility:visible'>x</span></div>
            <div id='clear' style='opacity:0'><span id='inClear'>x</span></div>
            <script>
                function check(id, options) { return id + '=' + document.getElementById(id).checkVisibility(options); }
                document.getElementById('out').textContent = [
                    check('shown'), check('none'), check('inNone'), check('contents'), check('inContents'),
                    check('hidden'), check('inHidden', { visibilityProperty: true }), check('revealed', { checkVisibilityCSS: true }),
                    check('inClear'), check('inClear', { opacityProperty: true }), check('clear', { checkOpacity: true }),
                    check('shown', { opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true })
                ].join(' ');
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain(
            "shown=true none=false inNone=false contents=false inContents=true "
            + "hidden=true inHidden=false revealed=true inClear=true inClear=false clear=false shown=true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-htmlelement-offsetleft", "7")]
    public async Task offsetLeft_and_offsetTop_measure_from_the_offset_parent()
    {
        // Chrome's values. A static body is not subtracted, so its children
        // report coordinates from the initial containing block; a positioned
        // body is subtracted at its border edge.
        var html = @"<!doctype html><html><body style='margin:8px;padding:5px;border:3px solid'>
            <div id='a' style='margin-left:7px;height:10px'></div>
            <div id='p' style='position:relative;margin:4px 0 0 11px;border:6px solid;padding:9px 0 0 2px'>
              <div style='padding-left:13px'><div id='b' style='margin-left:3px;height:10px'></div></div>
            </div>
            <div id='f' style='position:fixed;top:30px;left:40px;height:10px'></div>
            <p id='out'>?</p>
            <script>
                function at(id) { var e = document.getElementById(id); return id + '=' + e.offsetLeft + ',' + e.offsetTop; }
                var seen = [at('a'), at('b'), at('f'), at('p')];
                document.body.style.position = 'relative';
                seen.push(at('a'), at('p'));
                document.getElementById('out').textContent = 'offsets ' + seen.join(' ');
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("offsets a=23,16 b=18,9 f=40,30 p=27,30 a=15,8 p=19,22");
    }

    [SpecFact]
    [Spec("css-values-4", "https://drafts.csswg.org/css-values-4/", "#rem")]
    public async Task rem_follows_the_root_font_size_after_script_changes_it()
    {
        // Chrome's values: 2rem is 40px under a 20px root and 50px after the
        // script sets 25px, also inside a box with its own font size.
        var html = @"<!doctype html><html style='font-size:20px'><body style='margin:0'>
            <div id='a' style='width:2rem;height:1px'></div>
            <div id='b' style='font-size:10px;width:2rem;height:1px'></div>
            <div id='g' style='display:grid;grid-template-columns:2rem 1fr;column-gap:1rem;width:300px'><i>x</i><i id='g2'>y</i></div>
            <p id='out'>?</p>
            <script>
                function at() { return ['a', 'b', 'g2'].map(function (id) { var e = document.getElementById(id); return e.offsetLeft + '/' + e.offsetWidth; }).join(','); }
                var before = at();
                document.documentElement.style.fontSize = '25px';
                document.getElementById('out').textContent = 'rem ' + before + ' ' + at();
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("rem 0/40,0/40,60/240 0/50,0/50,75/225");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-scrollingelement", "5")]
    public async Task scrollingElement_in_quirks_mode_is_the_body_unless_the_body_scrolls_on_its_own()
    {
        const string script = @"<script>
                document.getElementById('out').textContent = document.compatMode + ':'
                    + (document.scrollingElement === null ? 'null' : document.scrollingElement.localName);
            </script>";

        var plain = await RenderHtmlAsync("<html><body><p id='out'>?</p>" + script + "</body></html>");
        var scrollable = await RenderHtmlAsync(
            "<html style='overflow:hidden'><body style='overflow:auto'><p id='out'>?</p>" + script + "</body></html>");
        var standards = await RenderHtmlAsync(
            "<!doctype html><html style='overflow:hidden'><body style='overflow:auto'><p id='out'>?</p>" + script + "</body></html>");

        plain.DisplayText.Should().Contain("BackCompat:body");
        scrollable.DisplayText.Should().Contain("BackCompat:null");
        standards.DisplayText.Should().Contain("CSS1Compat:html");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "9")]
    public async Task Range_text_rects_have_one_rect_per_line_at_the_laid_out_text_position()
    {
        // Chrome's values. The text starts inside #box's border and padding
        // (13+3+7, 40+3+5); the span's 30px padding separates the two text
        // nodes; the space that wraps "aaaa bbbb" does not widen the first line.
        var html = @"<!doctype html><html><body style='margin:0;font:16px/20px monospace'>
            <p id='out' style='margin:0;height:20px'>?</p>
            <div id='box' style='position:absolute;left:13px;top:40px;border:3px solid;padding:5px 7px;width:600px'>abc <span style='padding-left:30px'>x</span></div>
            <div id='narrow' style='position:absolute;left:0;top:100px;width:5ch'>aaaa bbbb</div>
            <div id='word' style='position:absolute;left:0;top:200px'>aaaa</div>
            <div id='words' style='position:absolute;left:0;top:300px'>one two three</div>
            <script>
                function textRange(node) { var r = document.createRange(); r.selectNodeContents(node); return r; }
                var box = document.getElementById('box');
                var abc = textRange(box.firstChild).getClientRects();
                var x = textRange(box.lastChild.firstChild).getBoundingClientRect();
                var narrow = textRange(document.getElementById('narrow').firstChild).getClientRects();
                var word = textRange(document.getElementById('word').firstChild).getBoundingClientRect();
                var words = textRange(document.getElementById('words').firstChild).getClientRects();
                document.getElementById('out').textContent = [
                    'origin=' + abc[0].left + ',' + Math.floor(abc[0].top),
                    'gap=' + Math.round((x.left - abc[0].right) * 10) / 10,
                    'lines=' + narrow.length,
                    'firstLine=' + (Math.abs(narrow[0].width - word.width) < 0.01),
                    'oneLine=' + words.length
                ].join(' ');
            </script>
          </body></html>";

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("origin=23,48 gap=30 lines=2 firstLine=true oneLine=1");
    }

    private static async Task<RenderOutcome> RenderHtmlAsync(string html)
    {
        var tempHtml = Path.Combine(Path.GetTempPath(), $"starling-cssom-view-{Guid.NewGuid():N}.html");
        var tempPng = Path.Combine(Path.GetTempPath(), $"starling-cssom-view-{Guid.NewGuid():N}.png");
        await File.WriteAllTextAsync(tempHtml, html, CancellationToken.None);
        try
        {
            var engine = new StarlingEngine();
            var url = new Uri(tempHtml).AbsoluteUri;
            var result = await engine.RenderAsync(url, DefaultOptions, tempPng, CancellationToken.None);
            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            return result.Value;
        }
        finally
        {
            try { File.Delete(tempHtml); } catch (IOException) { }
            try { File.Delete(tempPng); } catch (IOException) { }
        }
    }
}
