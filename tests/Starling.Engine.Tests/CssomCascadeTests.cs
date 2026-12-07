// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout;
using Starling.Css.Cssom;
using Starling.Css.Properties;
using Starling.Spec;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Starling.Engine.Tests;

/// <summary>
/// One CSSOM sheet object feeds script and the cascade: an edit through CSSOM,
/// on a constructed sheet or a <c>&lt;style&gt;</c> sheet, changes computed
/// style, the next frame and a PNG capture of a page that is already laid out.
/// </summary>
[TestClass]
public sealed class CssomCascadeTests
{
    [Spec("mediaqueries-5", "https://www.w3.org/TR/mediaqueries-5/#mf-user-preferences")]
    [SpecFact]
    public void Host_media_preferences_and_device_features_share_the_viewport_context()
    {
        var preferences = new MediaContext(
            ReducedMotion: ReducedMotion.Reduce, Contrast: Contrast.More, ForcedColors: ForcedColors.Active,
            Pointer: Pointer.Coarse, AnyPointer: Pointer.Coarse, Hover: Hover.None, AnyHover: Hover.None);
        var options = new RenderOptions(new ViewportSize(320, 180)) { MediaEnvironment = preferences, DeviceScaleFactor = 2 };
        var media = options.MediaFor(MediaContext.Default);
        media.Should().Be(preferences with { ViewportWidthPx = 320, ViewportHeightPx = 180, Resolution = 2 });

        var document = HtmlParser.Parse("""
            <style>@media (prefers-reduced-motion: reduce) and (pointer: coarse) { p { color: green; } }</style>
            <p id=target></p>
            """);
        var (root, style) = new Starling.Paint.Painter().LayoutDocumentWithStyle(document, new Starling.Layout.Size(320, 180),
            options.FontSize, images: null, externalStylesheet: null, webFonts: null, nowMs: null, media);
        var host = new BoxLayoutHost(root, style);
        host.MatchMedia("(forced-colors: active) and (prefers-contrast: more) and (hover: none)").Should().BeTrue();
        host.GetComputedProperty(document.GetElementById("target")!, "color").Should().Be("rgb(0, 128, 0)");
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#size-container")]
    [SpecFact]
    public void A_color_read_measures_the_query_container_before_matching()
    {
        var document = HtmlParser.Parse("<section id=container><p id=target></p></section>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet("""
            section { width: 70px; container-type: inline-size; }
            @container (width: 70px) { p { color: green; } }
            """));
        var host = new BoxLayoutHost(document,
            _ => (new LayoutEngine(style).LayoutDocument(document, new Starling.Layout.Size(100, 100)), style),
            cascadeOnlyBuilder: () => style);

        host.GetComputedProperty(document.GetElementById("target")!, "color").Should().Be("rgb(0, 128, 0)");
    }

    // The two snippets github.com runs: a selector check through a throwaway
    // constructed sheet, and the popover polyfill's adopted sheet.
    private const string GithubPage = """
        <!doctype html><html><head><style>body { margin: 0 } #box { width: 100px; height: 100px; background: rgb(0, 0, 255) }</style></head>
        <body><div id="box"></div><p id="out">?</p>
        <script>
            var log = [];
            try {
                var probe = new CSSStyleSheet();
                probe.insertRule(':popover-open {}');
                probe.deleteRule(0);
                log.push('selector-check-ok');
            } catch (e) { log.push('selector-check-' + e.name); }
            var P = null;
            try { (P = new CSSStyleSheet).replaceSync('#box { background: rgb(0, 128, 0) }'); } catch (e) { P = false; }
            if (P === false) { log.push('fallback-style'); }
            else { document.adoptedStyleSheets = [P, ...document.adoptedStyleSheets]; log.push('adopted'); }
            log.push(getComputedStyle(document.getElementById('box')).backgroundColor);
            document.getElementById('out').textContent = log.join(' ');
        </script></body></html>
        """;

    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#relative-weights", section: "2.2.1")]
    [SpecFact]
    public async Task Computed_font_weight_resolves_bolder_and_lighter_chains_to_numbers()
    {
        const string Html = """
            <!doctype html><html><head><style>
                #a { font-weight: 300 } .b { font-weight: bolder } .l { font-weight: lighter } #h { font-weight: bold }
            </style></head>
            <body><div id="a"><b class="b" id="a1"><b class="b" id="a2"><b class="b" id="a3"><i class="l" id="a4">x</i></b></b></b></div>
            <h1 id="h"><span class="l" id="h1"><span class="l" id="h2">y</span></span></h1><p id="out">?</p>
            <script>
                var ids = ['a', 'a1', 'a2', 'a3', 'a4', 'h', 'h1', 'h2'];
                document.getElementById('out').textContent =
                    ids.map(function (id) { return getComputedStyle(document.getElementById(id)).fontWeight; }).join(' ');
            </script></body></html>
            """;
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, Html);

        page.Document.GetElementById("out")!.TextContent.Should().Be("300 400 700 900 700 700 400 100");
    }

    [Spec("css-conditional", "https://drafts.csswg.org/css-conditional-3/#dom-cssmediarule-matches", section: "7.2")]
    [SpecFact]
    public async Task Media_rule_matches_evaluates_its_media_list_against_the_viewport()
    {
        const string Html = """
            <!doctype html><html><head><style>@media (min-width: 200px) {} @media (max-width: 100px) {} @media {} @media print {}</style></head>
            <body><p id="out">?</p>
            <script>
                var rules = document.styleSheets[0].cssRules;
                var log = [rules[0].matches, rules[1].matches, rules[2].matches, rules[3].matches].join();
                rules[1].media.mediaText = 'screen and (max-width: 400px)';
                log += '|' + rules[1].matches;
                document.getElementById('out').textContent = log;
            </script></body></html>
            """;
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, Html);

        page.Document.GetElementById("out")!.TextContent.Should().Be("true,false,true,false|true");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#dom-style-disabled", section: "4.2.6")]
    [Spec("svg", "https://svgwg.org/svg2-draft/styling.html#InterfaceSVGStyleElement", section: "6.3")]
    [SpecFact]
    public async Task Style_disabled_turns_the_sheet_off_and_restyles()
    {
        const string Html = """
            <!doctype html><html><head></head><body><div id="d"></div><p id="out">?</p>
            <script>
                var log = [];
                var div = document.getElementById('d');
                var detached = document.createElement('style');
                detached.textContent = 'div { color: red; }';
                detached.disabled = true;
                log.push(detached.disabled);
                var style = document.head.appendChild(document.createElement('style'));
                style.textContent = 'div { color: rgb(0, 128, 0); }';
                log.push(style.disabled + ' ' + getComputedStyle(div).color);
                style.disabled = true;
                log.push(style.disabled + ' ' + style.sheet.disabled + ' ' + getComputedStyle(div).color + ' ' + style.hasAttribute('disabled'));
                style.sheet.disabled = false;
                log.push(style.disabled + ' ' + getComputedStyle(div).color);
                var svg = document.body.appendChild(document.createElementNS('http://www.w3.org/2000/svg', 'svg'));
                var svgStyle = svg.appendChild(document.createElementNS('http://www.w3.org/2000/svg', 'style'));
                svgStyle.textContent = 'div { color: rgb(0, 0, 255); }';
                log.push(getComputedStyle(div).color + ' ' + (svgStyle.sheet instanceof CSSStyleSheet));
                svgStyle.disabled = true;
                log.push(svgStyle.disabled + ' ' + getComputedStyle(div).color);
                document.getElementById('out').textContent = log.join('|');
            </script></body></html>
            """;
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, Html);

        page.Document.GetElementById("out")!.TextContent.Should().Be(
            "false|false rgb(0, 128, 0)|true true rgb(0, 0, 0) false|false rgb(0, 128, 0)|rgb(0, 0, 255) true|true rgb(0, 128, 0)");
    }

    [Spec("css-variables-1", "https://www.w3.org/TR/css-variables-1/#invalid-at-computed-value-time", section: "3.2")]
    [SpecFact]
    public async Task Get_computed_style_serializes_values_computed_after_substitution()
    {
        const string Html = """
            <!doctype html><html><head><style>
            #d { --m: bogus; --ok: screen; --w: 3px; mix-blend-mode: var(--m); isolation: var(--missing, isolate); border-top: var(--w) solid var(--c, rgb(1, 2, 3)); }
            #e { mix-blend-mode: var(--ok); }
            </style></head>
            <body><div id="d"><p id="e"></p></div><p id="out">?</p>
            <script>
                var d = getComputedStyle(document.getElementById('d'));
                var e = getComputedStyle(document.getElementById('e'));
                document.getElementById('out').textContent =
                    [d.mixBlendMode, d.isolation, d.borderTopWidth, d.borderTopStyle, d.borderTopColor, e.mixBlendMode].join('|');
            </script></body></html>
            """;
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, Html);

        page.Document.GetElementById("out")!.TextContent.Should().Be("normal|isolate|3px|solid|rgb(1, 2, 3)|screen");
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-documentorshadowroot-adoptedstylesheets", section: "6.1.4")]
    [SpecFact]
    public async Task Github_constructed_sheet_snippets_run_and_the_adopted_rule_paints()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, GithubPage);

        page.Document.GetElementById("out")!.TextContent.Should()
            .Be("selector-check-ok adopted rgb(0, 128, 0)");
        var png = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.png");
        try
        {
            engine.CaptureToPng(page, png, fullPage: false);
            PngPixel(png, 50, 50).Should().Be((0, 128, 0), "the adopted rule follows the <style> rule");
        }
        finally
        {
            File.Delete(png);
        }
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-cssstylesheet-insertrule", section: "6.1.2")]
    [SpecFact]
    public async Task Cssom_edits_after_layout_reach_the_next_frame_and_capture()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, GithubPage);
        using var before = engine.RenderFrame(page, nowMs: 0);

        var adopted = Starling.Css.Cssom.DocumentOrShadowRoot.GetAdoptedStyleSheets(page.Document)[0];
        adopted.InsertRule("#box { background: rgb(255, 0, 0); height: 40px }", 1);
        using var inserted = engine.RenderFrame(page, nowMs: 0);

        adopted.DeleteRule(1);
        adopted.DeleteRule(0);
        var styleSheet = page.Document.GetElementsByTagName("style").First().Sheet!;
        ((CssomStyleRule)styleSheet.CssRules.Item(1)!).Style.SetProperty("background", "rgb(255, 255, 0)", null);
        var png = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.png");
        try
        {
            engine.CaptureToPng(page, png, fullPage: false);
            PixelAt(before, 50, 50).Should().Be((0, 128, 0));
            PixelAt(inserted, 50, 20).Should().Be((255, 0, 0), "the inserted rule wins over the earlier one");
            PixelAt(inserted, 50, 70).Should().NotBe((255, 0, 0), "the frame lays the shorter box out again");
            PngPixel(png, 50, 50).Should().Be((255, 255, 0), "the <style> sheet edit applies once no adopted rule overrides it");
        }
        finally
        {
            File.Delete(png);
        }
    }

    private const string SheetOwnersPage = """
        <!doctype html><html><head><style>body { margin: 0 } #box { width: 100px; height: 100px; background: rgb(0, 0, 255) }</style></head>
        <body><div id="box"></div>
        <div id="wrapper"><link rel="stylesheet" href="{0}"></div>
        <link id="direct" rel="stylesheet" href="{1}">
        <style id="print" media="print">#box { background: rgb(255, 255, 0) }</style>
        </body></html>
        """;

    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#the-link-element", section: "4.2.4")]
    [SpecFact]
    public async Task Removing_a_link_or_a_subtree_that_holds_a_link_removes_its_rules_from_computed_style()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutSheetOwnersAsync(engine);
        var linked = BoxBackground(engine, page);

        page.Document.Body!.RemoveChild(page.Document.GetElementById("direct")!);
        var withoutLink = BoxBackground(engine, page);
        page.Document.Body!.RemoveChild(page.Document.GetElementById("wrapper")!);
        var withoutSubtree = BoxBackground(engine, page);

        linked.Should().Be(Green, "the linked sheet comes last in tree order");
        withoutLink.Should().Be(Red);
        withoutSubtree.Should().Be(Blue, "the link inside the removed subtree leaves the document too");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#update-a-style-block", section: "4.2.6")]
    [SpecFact]
    public async Task Changing_the_media_attribute_of_a_style_or_link_element_changes_computed_style()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutSheetOwnersAsync(engine);
        var print = page.Document.GetElementById("print")!;
        var link = page.Document.GetElementById("direct")!;

        print.SetAttribute("media", "all");
        var styleShown = BoxBackground(engine, page);
        print.SetAttribute("media", "print");
        link.SetAttribute("media", "print");
        var linkHidden = BoxBackground(engine, page);
        link.SetAttribute("media", "screen");
        var linkShown = BoxBackground(engine, page);

        styleShown.Should().Be(Yellow);
        linkHidden.Should().Be(Red, "neither the print style nor the print link applies on screen");
        linkShown.Should().Be(Green);
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-documentorshadowroot-adoptedstylesheets", section: "6.1.4")]
    [SpecFact]
    public async Task Adopting_and_editing_a_sheet_after_layout_changes_computed_style()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutSheetOwnersAsync(engine);
        var adopted = CssomStyleSheet.Construct(page.Document, disabled: false);
        adopted.ReplaceSync("#box { background: rgb(0, 255, 255) }");

        page.Document.AdoptedStyleSheets = [adopted];
        var adoptedColor = BoxBackground(engine, page);
        adopted.InsertRule("#box { background: rgb(255, 0, 255) }", 1);
        var inserted = BoxBackground(engine, page);

        adoptedColor.Should().Be(Cyan, "adopted sheets follow the document's other author sheets");
        inserted.Should().Be(Magenta);
    }

    private const string GroupingRulePage = """
        <!doctype html><html><head><style id=s>body { margin: 0 } @media all { #a { width: 10px } } @supports (display: grid) { @media all { #b { width: 15px } } }</style></head>
        <body><div id=a style="height:1px"></div><div id=b style="height:1px"></div><p id=out>?</p>
        <script>
        var log = [];
        var rules = document.getElementById('s').sheet.cssRules;
        var media = rules[1], supports = rules[2];
        log.push(media.type, media.conditionText, media.cssRules.length, supports.type, supports.conditionText, supports.cssRules[0].type);
        log.push(media.insertRule('#a { width: 80px }', 1), media.cssRules.length, media.cssRules[1].cssText);
        log.push(getComputedStyle(document.getElementById('a')).width);
        supports.cssRules[0].insertRule('#b { width: 25px }', 1);
        log.push(getComputedStyle(document.getElementById('b')).width);
        log.push(media.insertRule('#a { height: 3px }'), media.cssRules[0].cssText);
        media.deleteRule(0);
        log.push(media.cssRules.length, getComputedStyle(document.getElementById('a')).height);
        media.deleteRule(1);
        log.push(getComputedStyle(document.getElementById('a')).width);
        function err(f) { try { f(); return 'ok'; } catch (e) { return e.name; } }
        log.push(err(function () { media.insertRule('#a {}', 5); }), err(function () { media.deleteRule(9); }),
          err(function () { media.insertRule('@import url(x.css);', 0); }), err(function () { media.insertRule('#a {} #b {}', 0); }));
        log.push(media.cssText.replace(/\s+/g, ' '));
        document.getElementById('out').textContent = 'mr ' + log.join('|');
        </script></body></html>
        """;

    [Spec("cssom", "https://drafts.csswg.org/cssom/#the-cssgroupingrule-interface", section: "6.4.4")]
    [SpecFact]
    public async Task Grouping_rules_insert_and_delete_child_rules_that_the_cascade_reads()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, GroupingRulePage);

        // Chrome's result for the same script.
        page.Document.GetElementById("out")!.TextContent.Should().Be(
            "mr 4|all|1|12|(display: grid)|4|1|2|#a { width: 80px; }|80px|25px|0|#a { height: 3px; }|2|1px|10px"
            + "|IndexSizeError|IndexSizeError|HierarchyRequestError|SyntaxError|@media all { #a { width: 10px; } }");
    }

    // The popover polyfill adopts its sheet into every shadow root it sees.
    private const string ShadowPage = """
        <!doctype html><html><head><style>body { margin: 0 } .box { width: 100px; height: 50px; background: rgb(0, 0, 255) }</style></head>
        <body><div id="host"></div><div class="box" id="outside"></div><p id="out">?</p>
        <script>
            var log = [];
            try {
                var root = document.getElementById('host').attachShadow({ mode: 'open' });
                root.innerHTML = '<div class="box" id="inside"></div>';
                var P = new CSSStyleSheet();
                P.replaceSync('.box { width: 100px; height: 50px; background: rgb(0, 128, 0) }');
                root.adoptedStyleSheets = [P, ...root.adoptedStyleSheets];
                log.push(root.adoptedStyleSheets.length, root.adoptedStyleSheets[0] === P, document.adoptedStyleSheets.length);
                log.push(getComputedStyle(root.getElementById('inside')).backgroundColor);
                log.push(getComputedStyle(document.getElementById('outside')).backgroundColor);
            } catch (e) { log.push(e.name + ': ' + e.message); }
            document.getElementById('out').textContent = log.join(' ');
        </script></body></html>
        """;

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-documentorshadowroot-adoptedstylesheets", section: "6.1.4")]
    [SpecFact]
    public async Task A_sheet_adopted_by_a_shadow_root_styles_only_its_shadow_tree()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, ShadowPage);

        page.Document.GetElementById("out")!.TextContent.Should()
            .Be("1 true 0 rgb(0, 128, 0) rgb(0, 0, 255)");
        var root = page.Document.GetElementById("host")!.ShadowRoot!;
        var png = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.png");
        try
        {
            engine.CaptureToPng(page, png, fullPage: false);
            PngPixel(png, 50, 25).Should().Be((0, 128, 0), "the adopted rule styles the shadow tree");
            PngPixel(png, 50, 75).Should().Be((0, 0, 255), "the adopted rule stays out of the document tree");

            DocumentOrShadowRoot.GetAdoptedStyleSheets(root)[0].ReplaceSync(".box { width: 100px; height: 50px; background: rgb(255, 0, 0) }");
            engine.CaptureToPng(page, png, fullPage: false);
            PngPixel(png, 50, 25).Should().Be((255, 0, 0), "an edit to the adopted sheet reaches the shadow tree");
            PngPixel(png, 50, 75).Should().Be((0, 0, 255));
        }
        finally
        {
            File.Delete(png);
        }
    }

    // GSAP SplitText on github.com reads getComputedStyle(e).whiteSpace.substring(0, 3).
    // Expected values are what Chrome returns for the same elements.
    private const string ComputedStylePage = """
        <!doctype html><html><body style="white-space: pre-wrap">
        <div id="d" style="white-space:nowrap;margin:1px 2px;border:1px solid red;padding:3px;font:italic 12px/18px serif;overflow:hidden;flex:1 1 0;gap:4px;inset:0px;transition:opacity 1s;animation:x 1s;background:red;outline:1px solid blue;border-radius:3px;grid-area:1/1/2/2;place-items:center;columns:2;list-style:none">x</div>
        <div id="e" style="margin:1px 2px 3px 4px;border-top:1px solid red;border-bottom:2px solid red;overflow:hidden auto;gap:1px 2px;flex:none;grid-area:auto;columns:auto;place-items:start end;font:700 10px/normal monospace;border-radius:1px 2px;list-style:square inside">x</div>
        <div id="f" style="transition:color 2s ease-in 1s;animation:spin 2s linear infinite;grid-row:2 / 3">x</div>
        <pre id="out"></pre>
        <script>
            function read(id, names) {
                var cs = getComputedStyle(document.getElementById(id));
                return names.map(function (n) { return id + '.' + n + '=' + (typeof cs[n] === 'string' ? cs[n] : typeof cs[n]); });
            }
            document.getElementById('out').textContent = [].concat(
                read('d', ['whiteSpace', 'white-space', 'margin', 'marginTop', 'border', 'borderTop', 'borderWidth', 'borderColor',
                    'borderStyle', 'padding', 'font', 'overflow', 'flex', 'flexFlow', 'gap', 'inset', 'transition', 'animation',
                    'background', 'outline', 'borderRadius', 'gridArea', 'placeItems', 'columns', 'listStyle', 'float', 'cssFloat',
                    'transform', 'webkitTransform', 'WebkitTransform', '-webkit-transform', 'boxSizing', 'verticalAlign',
                    'direction', 'writingMode', 'pointerEvents', 'textTransform', 'notAProperty']),
                read('e', ['margin', 'border', 'overflow', 'gap', 'flex', 'font', 'borderRadius', 'listStyle',
                    'placeItems', 'columns', 'gridArea']),
                read('f', ['transition', 'animation', 'gridRow'])).join('\n');
        </script></body></html>
        """;

    [Spec("cssom", "https://drafts.csswg.org/cssom/#resolved-values", section: "9")]
    [Spec("cssom", "https://drafts.csswg.org/cssom/#serialize-a-css-value", section: "6.7.2")]
    [SpecFact]
    public async Task Computed_style_reads_longhands_shorthands_and_aliases_by_attribute_name()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, ComputedStylePage);

        page.Document.GetElementById("out")!.TextContent.Split('\n').Should().Equal(
            "d.whiteSpace=nowrap", "d.white-space=nowrap", "d.margin=1px 2px", "d.marginTop=1px",
            "d.border=1px solid rgb(255, 0, 0)", "d.borderTop=1px solid rgb(255, 0, 0)", "d.borderWidth=1px",
            "d.borderColor=rgb(255, 0, 0)", "d.borderStyle=solid", "d.padding=3px", "d.font=italic 12px / 18px serif",
            "d.overflow=hidden", "d.flex=1 1 0px", "d.flexFlow=row nowrap", "d.gap=4px", "d.inset=0px",
            "d.transition=opacity 1s", "d.animation=1s x",
            "d.background=rgb(255, 0, 0) none repeat scroll 0% 0% / auto padding-box border-box",
            "d.outline=rgb(0, 0, 255) solid 1px", "d.borderRadius=3px", "d.gridArea=1 / 1 / 2 / 2", "d.placeItems=center",
            "d.columns=2", "d.listStyle=outside none none", "d.float=none", "d.cssFloat=none", "d.transform=none",
            "d.webkitTransform=none", "d.WebkitTransform=none", "d.-webkit-transform=none", "d.boxSizing=content-box",
            "d.verticalAlign=baseline", "d.direction=ltr", "d.writingMode=horizontal-tb", "d.pointerEvents=auto",
            "d.textTransform=none", "d.notAProperty=undefined",
            "e.margin=1px 2px 3px 4px", "e.border=", "e.overflow=hidden auto", "e.gap=1px 2px",
            "e.flex=0 0 auto", "e.font=700 10px monospace", "e.borderRadius=1px 2px", "e.listStyle=inside none square",
            "e.placeItems=start end", "e.columns=auto", "e.gridArea=auto",
            "f.transition=color 2s ease-in 1s", "f.animation=2s linear infinite spin", "f.gridRow=2 / 3");
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-window-getcomputedstyle", section: "9")]
    [SpecFact]
    public async Task Computed_style_of_a_pseudo_element_reads_its_own_cascade()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><head><style>#e { color: rgb(0, 0, 255) } #e::before { content: "hi"; color: rgb(1, 2, 3) } #e::after { content: "z"; color: rgb(4, 5, 6) }</style></head>
            <body><div id="e">x</div><p id="out"></p>
            <script>
                var e = document.getElementById('e');
                var before = getComputedStyle(e, '::before'), after = getComputedStyle(e, ':after');
                var bogus = getComputedStyle(e, '::bogus'), plain = getComputedStyle(e, 'before');
                document.getElementById('out').textContent = [before.color, after.color,
                    JSON.stringify(bogus.color), bogus.length, plain.color, before.length === plain.length].join('|');
            </script></body></html>
            """);

        page.Document.GetElementById("out")!.TextContent.Should()
            .Be("rgb(1, 2, 3)|rgb(4, 5, 6)|\"\"|0|rgb(0, 0, 255)|true");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#min-size-properties", section: "5.2")]
    [SpecFact]
    public async Task Resolved_auto_min_size_is_zero_except_on_flex_and_grid_items()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><body>
            <div id="flex" style="display:flex"><div id="item">a</div><div id="zero" style="min-width:0">b</div><div id="abs" style="position:absolute">c</div></div>
            <div id="grid" style="display:grid"><div id="cell">d</div></div>
            <pre id="pre">e</pre><div id="hidden" style="display:none"></div>
            <div style="display:flex"><div id="contents" style="display:contents"><span id="via">f</span></div></div>
            <p id="out">?</p>
            <script>
                var ids = ['item', 'zero', 'abs', 'cell', 'pre', 'flex', 'hidden', 'contents', 'via'];
                document.getElementById('out').textContent = ids.map(function (id) {
                    var cs = getComputedStyle(document.getElementById(id));
                    return id + ':' + cs.minWidth;
                }).join(' ');
            </script></body></html>
            """);

        page.Document.GetElementById("out")!.TextContent.Should()
            .Be("item:auto zero:0px abs:0px cell:auto pre:0px flex:0px hidden:0px contents:0px via:auto");
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-cssstyledeclaration-setproperty", section: "6.4.2")]
    [Spec("css-variables-1", "https://drafts.csswg.org/css-variables-1/#defining-variables", section: "2")]
    [SpecFact]
    public async Task Inline_custom_property_names_keep_their_case()
    {
        // Custom property names are case-sensitive, so setProperty, a later
        // edit of another property, and the typed style map must all keep the
        // name `--Box-Size` that var() looks up.
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><head><style>.box { display: block; width: var(--Box-Size, 1px); height: 1px }</style></head>
            <body><div class="box" id="set"></div><div class="box" id="markup" style="--Box-Size: 30px"></div>
            <div class="box" id="distinct"></div><div class="box" id="typed"></div><p id="out"></p>
            <script>
                var set = document.getElementById('set'), markup = document.getElementById('markup');
                var distinct = document.getElementById('distinct'), typed = document.getElementById('typed');
                set.style.setProperty('--Box-Size', '20px');
                markup.style.setProperty('color', 'red');
                distinct.style.setProperty('--Box-Size', '20px');
                distinct.style.setProperty('--box-size', '5px');
                typed.attributeStyleMap.set('--Box-Size', '40px');
                document.getElementById('out').textContent = [set, markup, distinct, typed].map(function (e) {
                    return e.id + ':' + getComputedStyle(e).width;
                }).concat([distinct.style.getPropertyValue('--Box-Size'), distinct.style.getPropertyValue('--box-size'),
                    typed.attributeStyleMap.get('--Box-Size').toString()]).join(' ');
            </script></body></html>
            """);

        page.Document.GetElementById("out")!.TextContent.Should()
            .Be("set:20px markup:30px distinct:20px typed:40px 20px 5px 40px");
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#css-rules", section: "6.4")]
    [Spec("css-nesting-1", "https://drafts.csswg.org/css-nesting-1/#cssom", section: "5")]
    [SpecFact]
    public async Task Rule_tree_edits_change_computed_style()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><head><style>
            #a { width: 1px; }
            #b { width: 1px; }
            @media print { #c { width: 30px; } }
            .d { width: 1px; }
            @layer base { #e { width: 1px; } }
            @keyframes grow { from { width: 1px; } to { width: 1px; } }
            </style><style id="other">#f { width: 60px; }</style></head>
            <body><div id="a"></div><div id="b" class="x"></div><div id="c"></div><div id="d" class="d"><span class="inner"></span></div>
            <div id="e"></div><div id="f"></div><p id="out"></p>
            <script>
                var rules = document.styleSheets[0].cssRules, width = function (id) { return getComputedStyle(document.getElementById(id)).width; };
                var out = [];
                rules[0].style.setProperty('width', '10px');
                out.push(width('a'));
                rules[1].selectorText = '.x';
                rules[1].style.width = '20px';
                out.push(width('b'));
                rules[2].media.mediaText = 'all';
                out.push(width('c'));
                rules[3].insertRule('& .inner { display: block; width: 40px; }', 0);
                out.push(getComputedStyle(document.querySelector('.inner')).width);
                rules[4].insertRule('#e { width: 50px; }', 1);
                out.push(width('e'));
                document.getElementById('other').sheet.media.mediaText = 'print';
                out.push(width('f'));
                rules[3].insertRule('width: 45px', 1);
                out.push(width('d'));
                document.styleSheets[0].deleteRule(0);
                out.push(width('a'));
                document.getElementById('out').textContent = out.join(' ');
            </script></body></html>
            """);

        page.Document.GetElementById("out")!.TextContent.Should().Be("10px 20px 30px 40px 50px 284px 45px 284px", "an auto width resolves to the used width of the block");
    }

    [Spec("css-counter-styles-3", "https://drafts.csswg.org/css-counter-styles-3/#the-csscounterstylerule-interface", section: "9")]
    [SpecFact]
    public async Task Counter_style_rule_edits_change_rendered_counters()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><head><style>
            @counter-style thumbs { system: cyclic; symbols: a b; suffix: " "; }
            </style></head><body><script>
                var rule = document.styleSheets[0].cssRules[0];
                rule.suffix = '") "';
                rule.symbols = 'x y z';
            </script></body></html>
            """);

        engine.RefreshStyleSheets(page);
        page.Style.CounterStyles.Render("thumbs", 2).Should().Be("y) ");
    }

    [Spec("compositing-1", "https://www.w3.org/TR/compositing-1/#mix-blend-mode")]
    [Spec("compositing-1", "https://www.w3.org/TR/compositing-1/#isolation")]
    [Spec("compositing-1", "https://www.w3.org/TR/compositing-1/#background-blend-mode", section: "3.4.3")]
    [SpecFact]
    public async Task Computed_style_reports_blend_modes_and_isolation()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, """
            <!doctype html><html><head><style>
            #a { mix-blend-mode: color-dodge; isolation: isolate; background-blend-mode: multiply, screen; }
            #b { --m: luminosity; mix-blend-mode: var(--m); background-blend-mode: var(--m); }
            #c { mix-blend-mode: plus-lighter; }
            #d { mix-blend-mode: bogus; isolation: bogus; background-blend-mode: multiply, bogus; }
            </style></head><body><div id="a"></div><div id="b"></div><div id="c"></div><div id="d"></div><div id="e"></div>
            <p id="out">?</p><script>
                document.getElementById('out').textContent = ['a', 'b', 'c', 'd', 'e'].map(function (id) {
                    var cs = getComputedStyle(document.getElementById(id));
                    return [cs.mixBlendMode, cs.isolation, cs.backgroundBlendMode].join('/');
                }).join(' | ');
            </script></body></html>
            """);

        page.Document.GetElementById("out")!.TextContent.Should().Be(
            "color-dodge/isolate/multiply, screen | luminosity/auto/luminosity | plus-lighter/auto/normal | " +
            "normal/auto/normal | normal/auto/normal");
    }

    private static readonly (byte, byte, byte) Red = (255, 0, 0);
    private static readonly (byte, byte, byte) Green = (0, 128, 0);
    private static readonly (byte, byte, byte) Blue = (0, 0, 255);
    private static readonly (byte, byte, byte) Yellow = (255, 255, 0);
    private static readonly (byte, byte, byte) Cyan = (0, 255, 255);
    private static readonly (byte, byte, byte) Magenta = (255, 0, 255);

    // The style refresh that frames, captures and relayouts run before they read the page's cascade.
    private static (byte Red, byte Green, byte Blue) BoxBackground(StarlingEngine engine, LaidOutPage page)
    {
        engine.RefreshStyleSheets(page);
        var color = page.Style.Compute(page.Document.GetElementById("box")!).GetColor(PropertyId.BackgroundColor);
        return (color.R, color.G, color.B);
    }

    private static async Task<LaidOutPage> LayOutSheetOwnersAsync(StarlingEngine engine)
    {
        var red = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.css");
        var green = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.css");
        try
        {
            File.WriteAllText(red, "#box { background: rgb(255, 0, 0) }");
            File.WriteAllText(green, "#box { background: rgb(0, 128, 0) }");
            return await LayOutAsync(engine, SheetOwnersPage
                .Replace("{0}", Path.GetFileName(red), StringComparison.Ordinal)
                .Replace("{1}", Path.GetFileName(green), StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(red);
            File.Delete(green);
        }
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-atrule", section: "2.5.1")]
    [SpecFact]
    public async Task Scope_rules_paint_inside_their_root_and_stop_at_a_limit()
    {
        // The second <style> has no prelude, so its parent #b is the root.
        const string Html = """
            <!doctype html><html><head><style>
                body { margin: 0 } div { height: 50px; background: rgb(0, 0, 255) }
                @scope (#a) to (.limit) { div { background: rgb(0, 128, 0) } }
            </style></head>
            <body><section id="a"><div></div><div class="limit"></div></section>
            <section id="b"><style>@scope { div { background: rgb(255, 0, 0) } }</style><div></div></section>
            <div></div></body></html>
            """;
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine, Html);
        using var frame = engine.RenderFrame(page, nowMs: 0);

        PixelAt(frame, 20, 25).Should().Be((0, 128, 0));
        PixelAt(frame, 20, 75).Should().Be((0, 0, 255), "the limit is outside the scope");
        PixelAt(frame, 20, 125).Should().Be((255, 0, 0));
        PixelAt(frame, 20, 175).Should().Be((0, 0, 255), "the div after #b is outside its implicit scope");
    }

    private static async Task<LaidOutPage> LayOutAsync(StarlingEngine engine, string html)
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-cssom-{Guid.NewGuid():N}.html");
        try
        {
            File.WriteAllText(fixture, html);
            var laid = await engine.LayoutPageAsync(
                new Uri(fixture).AbsoluteUri,
                new RenderOptions(new ViewportSize(300, 300), FontSize: 16f),
                CancellationToken.None);

            laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
            return laid.Value;
        }
        finally
        {
            File.Delete(fixture);
        }
    }

    private static (byte Red, byte Green, byte Blue) PixelAt(Starling.Common.Image.RenderedBitmap bitmap, int x, int y)
    {
        var offset = ((y * bitmap.Width) + x) * 4;
        return (bitmap.Rgba[offset], bitmap.Rgba[offset + 1], bitmap.Rgba[offset + 2]);
    }

    private static (byte Red, byte Green, byte Blue) PngPixel(string path, int x, int y)
    {
        using var image = Image.Load<Rgba32>(path);
        var pixel = image[x, y];
        return (pixel.R, pixel.G, pixel.B);
    }
}
