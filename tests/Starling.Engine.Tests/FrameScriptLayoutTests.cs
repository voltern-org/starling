// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Script in an iframe document reads layout and computed style of that document
/// at once, before any paint. Each page reports what script read as the parent's title.
/// Expected values follow from CSS: the frame's viewport is the iframe's content box, the
/// <c>body</c> has the default 8px margin, and a block fills its containing block.</summary>
[TestClass]
public sealed class FrameScriptLayoutTests
{
    private const string ClientWidth = "https://drafts.csswg.org/cssom-view/#dom-element-clientwidth";
    private const string OffsetWidth = "https://drafts.csswg.org/cssom-view/#dom-htmlelement-offsetwidth";
    private const string BoundingRect = "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect";
    private const string ComputedStyle = "https://drafts.csswg.org/cssom/#dom-window-getcomputedstyle";

    // Appends an empty div to root and reads it at once. Reads:
    // div clientWidth, offsetWidth, rect width, computed width, computed padding-left,
    // root clientWidth, body clientWidth, html clientWidth, innerWidth.
    private const string Measure = """
        function measure(root) {
          var div = document.createElement('div');
          root.appendChild(div);
          var cs = getComputedStyle(div);
          return [div.clientWidth, div.offsetWidth, div.getBoundingClientRect().width, cs.width, cs.paddingLeft,
            root.clientWidth, document.body.clientWidth, document.documentElement.clientWidth, innerWidth].join();
        }
        """;

    private static PageSession NewSession(int width = 200, int height = 200) => new(new RenderOptions(new ViewportSize(width, height), 16));

    // A same-origin frame has no border here, so its viewport is exactly the width and height attributes.
    private static string Frame(string src, int width, int height) =>
        $"""<iframe src="{src}" width="{width}" height="{height}" style="border:0"></iframe>""";

    private static async Task<string> TitleAfterLoadAsync(FrameOrigins origins, string page, PageSession session)
    {
        var loaded = await session.NavigateLoadedAsync(origins.OnA("/parent.html", page));
        loaded.IsOk.Should().BeTrue();
        return loaded.Value.Title ?? "<no title>";
    }

    // Body margin 8 leaves 800 - 16 = 784 for the body, #root and a block in it.
    private const string Expected800 = "784,784,784,784px,0px,784,784,800,800";

    private const string RootPage = """
        <div id="root"></div>
        <button id="b">b</button>
        """;

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_frame_script_measures_an_inserted_element_while_the_frame_is_parsed()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/frame.html", $$"""
            <!doctype html>
            {{RootPage}}
            <script>
            {{Measure}}
            window.result = measure(document.getElementById('root'));
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () { document.title = document.querySelector('iframe').contentWindow.result; });
            </script>
            """, session);

        title.Should().Be(Expected800);
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_frame_load_listener_measures_an_inserted_element()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/frame.html", $$"""
            <!doctype html>
            {{RootPage}}
            <script>
            {{Measure}}
            addEventListener('load', function () { window.result = measure(document.getElementById('root')); });
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () { document.title = document.querySelector('iframe').contentWindow.result; });
            </script>
            """, session);

        title.Should().Be(Expected800);
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_frame_click_listener_triggered_by_the_parent_measures_an_inserted_element()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/frame.html", $$"""
            <!doctype html>
            {{RootPage}}
            <script>
            {{Measure}}
            document.getElementById('b').addEventListener('click', function () { window.result = measure(document.getElementById('root')); });
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () {
              var f = document.querySelector('iframe');
              f.contentDocument.getElementById('b').click();
              document.title = f.contentWindow.result;
            });
            </script>
            """, session);

        title.Should().Be(Expected800);
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_function_of_the_frame_called_through_contentWindow_measures_an_inserted_element()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/frame.html", $$"""
            <!doctype html>
            {{RootPage}}
            <script>
            {{Measure}}
            window.run = function () { return measure(document.getElementById('root')); };
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () { document.title = document.querySelector('iframe').contentWindow.run(); });
            </script>
            """, session);

        title.Should().Be(Expected800);
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task The_parent_reads_the_geometry_of_a_frame_element_through_contentDocument()
    {
        using var origins = await FrameOrigins.StartAsync();
        // The body margin of 20px puts the box at (20, 20) in the frame. The parent's own
        // body margin of 8px puts the iframe at (8, 8) in the parent, so the two differ.
        origins.OnA("/frame.html", """
            <!doctype html>
            <style>
            body { margin: 20px; }
            #box { width: 300px; height: 50px; }
            </style>
            <div id="box"></div>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () {
              var f = document.querySelector('iframe');
              var box = f.contentDocument.getElementById('box');
              var r = box.getBoundingClientRect();
              var cs = f.contentWindow.getComputedStyle(box);
              document.title = [box.clientWidth, box.clientHeight, box.offsetWidth, box.offsetHeight,
                r.left, r.top, r.width, r.height, cs.width, cs.height,
                f.contentDocument.documentElement.clientWidth].join();
            });
            </script>
            """, session);

        title.Should().Be("300,50,300,50,20,20,300,50,300px,50px,800");
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_stylesheet_rule_in_the_frame_sizes_an_element_with_padding_and_border()
    {
        using var origins = await FrameOrigins.StartAsync();
        // Content box 300x40, padding 25px / 10px, border 5px.
        // clientWidth = 300 + 2*25 = 350, offsetWidth = 350 + 2*5 = 360.
        // clientHeight = 40 + 2*10 = 60, offsetHeight = 60 + 2*5 = 70.
        // The resolved width is the content width, 300px.
        origins.OnA("/frame.html", """
            <!doctype html>
            <style>
            #box { box-sizing: content-box; width: 300px; height: 40px; padding: 10px 25px; border: 5px solid; margin: 0; }
            </style>
            <div id="box"></div>
            <script>
            var box = document.getElementById('box');
            var cs = getComputedStyle(box);
            window.result = [box.clientWidth, box.offsetWidth, box.getBoundingClientRect().width,
              box.clientHeight, box.offsetHeight, box.getBoundingClientRect().height,
              cs.width, cs.height, cs.paddingLeft, cs.paddingTop, cs.borderLeftWidth].join();
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 800, 600)}}
            <script>
            addEventListener('load', function () { document.title = document.querySelector('iframe').contentWindow.result; });
            </script>
            """, session);

        title.Should().Be("350,360,360,60,70,70,300px,40px,25px,10px,5px");
    }

    [SpecFact]
    [Spec("cssom-view", OffsetWidth, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_read_after_a_frame_style_sheet_arrives_uses_its_rules()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/frame.css", "#box { width: 123px; height: 10px; }");
        // The inline script reads layout before the sheet can have arrived. The value it gets is
        // not checked: the later read must not repeat a layout made without the sheet.
        origins.OnA("/frame.html", """
            <!doctype html>
            <link rel="stylesheet" href="/frame.css">
            <div id="box"></div>
            <script>window.early = document.getElementById('box').offsetWidth;</script>
            """);
        await using var session = NewSession();
        var loaded = await session.NavigateLoadedAsync(origins.OnA("/parent.html", $$"""
            {{Frame("/frame.html", 800, 600)}}
            <button id="read">read</button>
            <script>
            document.getElementById('read').onclick = function () {
              var f = document.querySelector('iframe');
              var box = f.contentDocument.getElementById('box');
              document.title = [box.offsetWidth, f.contentWindow.getComputedStyle(box).width].join();
            };
            </script>
            """));
        loaded.IsOk.Should().BeTrue();

        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();
        (await session.ClickAsync("#read")).IsOk.Should().BeTrue();

        (await session.GetStateAsync()).Title.Should().Be("123,123px");
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_frame_narrower_than_the_page_viewport_lays_out_at_the_frame_width()
    {
        using var origins = await FrameOrigins.StartAsync();
        // The page viewport is 1000x700 and the frame viewport is 400x300. The frame body is
        // 400 - 16 = 384 wide, so a block of width 50% is 192px, and html is 300 high.
        origins.OnA("/frame.html", $$"""
            <!doctype html>
            <div id="root"></div>
            <div id="half" style="width:50%"></div>
            <script>
            {{Measure}}
            var half = document.getElementById('half');
            window.result = [measure(document.getElementById('root')), half.clientWidth,
              getComputedStyle(half).width, document.documentElement.clientHeight, innerHeight].join('|');
            </script>
            """);
        await using var session = NewSession(1000, 700);

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/frame.html", 400, 300)}}
            <script>
            addEventListener('load', function () { document.title = document.querySelector('iframe').contentWindow.result; });
            </script>
            """, session);

        title.Should().Be("384,384,384,384px,0px,384,384,400,400|192|192px|300|300");
    }

    [SpecFact]
    [Spec("cssom-view", ClientWidth, "7")]
    [Spec("cssom-view", BoundingRect, "7")]
    [Spec("cssom", ComputedStyle, "9")]
    public async Task A_frame_nested_in_a_frame_lays_out_at_its_own_width()
    {
        using var origins = await FrameOrigins.StartAsync();
        // Outer viewport 600 wide: its body is 584. Inner viewport 300 wide: its body is 284.
        // Each frame has a margin of 8px, so the inner iframe sits at (8, 8) in the outer frame.
        origins.OnA("/inner.html", $$"""
            <!doctype html>
            <div id="root"></div>
            <script>
            {{Measure}}
            window.result = measure(document.getElementById('root'));
            </script>
            """);
        origins.OnA("/outer.html", $$"""
            <!doctype html>
            <div id="root"></div>
            {{Frame("/inner.html", 300, 200)}}
            <script>
            {{Measure}}
            var inner = document.querySelector('iframe');
            var r = inner.getBoundingClientRect();
            window.result = measure(document.getElementById('root'));
            window.innerRect = [r.left, r.top, r.width, r.height, inner.offsetWidth].join();
            </script>
            """);
        await using var session = NewSession();

        var title = await TitleAfterLoadAsync(origins, $$"""
            {{Frame("/outer.html", 600, 400)}}
            <script>
            addEventListener('load', function () {
              var outer = document.querySelector('iframe').contentWindow;
              var inner = outer.document.querySelector('iframe').contentWindow;
              document.title = [outer.result, outer.innerRect, inner.result, inner.measure(inner.document.getElementById('root'))].join('|');
            });
            </script>
            """, session);

        const string Outer = "584,584,584,584px,0px,584,584,600,600";
        const string Inner = "284,284,284,284px,0px,284,284,300,300";
        title.Should().Be($"{Outer}|8,8,300,200,300|{Inner}|{Inner}");
    }
}
