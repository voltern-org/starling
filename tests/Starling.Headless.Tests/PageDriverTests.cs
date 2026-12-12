// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Dom.Events;
using Starling.Engine;
using Starling.Engine.Accessibility;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;
using Starling.Spec;

namespace Starling.Headless.Tests;

[TestClass]
public sealed class PageDriverTests
{
    private string _dir = "";

    [TestInitialize]
    public void CreateFixtureDirectory()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"starling-browse-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void DeleteFixtureDirectory() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public async Task Picture_is_null_before_a_page_opens_and_the_viewport_pixels_after()
    {
        using var driver = NewDriver();
        (await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None)).Should().BeNull();

        await driver.OpenAsync(Page("p.html", "<!doctype html><body><h1>Hi</h1></body>"), CancellationToken.None);
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        (picture!.Width, picture.Height).Should().Be((1280, 800));
        picture.Rgba.Should().HaveCount(1280 * 800 * 4);
    }

    [TestMethod]
    public async Task Picture_scrolls_to_the_bottom_to_a_row_and_back_to_the_top()
    {
        var url = Page("tall.html", """
            <!doctype html><body style="margin:0">
              <div style="height:3000px;background:#fff"></div>
              <a href="#" style="display:block;height:40px;background:#c00">Low link</a>
              <div style="height:3000px;background:#00c"></div>
            </body>
            """);
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        var link = outline.Rows.ToList().FindIndex(static r => r.Name == "Low link");

        var top = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        var atLink = await driver.PictureAsync(new PictureScroll.ToRow(link), CancellationToken.None);
        var stillAtLink = await driver.PictureAsync(new PictureScroll.ToRow(link), CancellationToken.None);
        var bottom = await driver.PictureAsync(new PictureScroll.Bottom(), CancellationToken.None);
        var topAgain = await driver.PictureAsync(new PictureScroll.Top(), CancellationToken.None);

        atLink!.Rgba.Should().NotEqual(top!.Rgba);
        stillAtLink!.Rgba.Should().Equal(atLink.Rgba);
        bottom!.Rgba.Should().NotEqual(atLink.Rgba).And.NotEqual(top.Rgba);
        topAgain!.Rgba.Should().Equal(top.Rgba);
    }

    [TestMethod]
    public async Task Open_lists_semantic_rows_in_document_order()
    {
        var url = Page("a.html", """
            <!doctype html><html><head><title>Home</title></head><body>
              <h1>Welcome</h1>
              <nav><ul><li><a href="b.html">Next</a></li></ul></nav>
              <p>Some text</p>
              <label for="q">Search</label><input id="q" value="cats">
              <input type="checkbox" id="c" checked><label for="c">Remember</label>
              <button>Go</button>
            </body></html>
            """);
        using var driver = NewDriver();

        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        outline.Title.Should().Be("Home");
        outline.Url.Should().Be(url);
        outline.Rows.Should().Equal(
            new OutlineRow(0, AccessibilityRole.Heading, "Welcome", new RowKind.Heading(1)),
            new OutlineRow(0, AccessibilityRole.Navigation, "Next", RowKind.Text.Instance),
            new OutlineRow(1, AccessibilityRole.List, "Next", RowKind.Text.Instance),
            new OutlineRow(2, AccessibilityRole.ListItem, "Next", RowKind.Text.Instance),
            new OutlineRow(3, AccessibilityRole.Link, "Next", RowKind.Link.Instance),
            new OutlineRow(0, AccessibilityRole.Paragraph, "Some text", RowKind.Text.Instance),
            new OutlineRow(0, AccessibilityRole.TextField, "Search", new RowKind.Field("cats")),
            new OutlineRow(0, AccessibilityRole.CheckBox, "Remember", new RowKind.Toggle(true)),
            new OutlineRow(0, AccessibilityRole.Button, "Go", RowKind.Button.Instance));
    }

    [TestMethod]
    public async Task Activating_an_outline_button_can_open_a_scripted_tab()
    {
        var target = Page("guide.html", "<title>Guide</title>");
        var url = Page("start.html", "<button onclick=\"window.open('guide.html')\">Read</button>");
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var source = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Read"), CancellationToken.None));

        source.Url.Should().Be(url);
        var request = driver.TakeTabRequest();
        request.Should().NotBeNull();
        using var destination = driver.NewTab();
        Loaded(await destination.OpenTabAsync(request!, CancellationToken.None)).Url.Should().Be(target);
    }

    [TestMethod]
    public async Task Following_a_link_loads_the_target_page()
    {
        var target = Page("b.html", "<!doctype html><title>Second</title><p>Arrived</p>");
        var url = Page("a.html", "<!doctype html><title>First</title><a href='b.html'>Go</a>");
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var second = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Link, "Go"), CancellationToken.None));

        second.Title.Should().Be("Second");
        second.Url.Should().Be(target);
        second.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "Arrived");
    }

    [TestMethod]
    public async Task A_link_the_page_handles_with_pushState_shows_the_new_url()
    {
        var url = Page("a.html", """
            <!doctype html><title>First</title>
            <a id="soft" href="?view=2">Soft</a>
            <script>
              document.getElementById('soft').addEventListener('click', e => {
                e.preventDefault();
                history.pushState(null, '', e.target.href);
              });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var soft = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Link, "Soft"), CancellationToken.None));

        soft.Title.Should().Be("First");
        soft.Url.Should().Be(url + "?view=2");
    }

    [TestMethod]
    public async Task A_javascript_link_runs_in_the_page_and_its_string_result_replaces_the_document_at_its_url()
    {
        var url = Page("js.html", """
            <!doctype html><title>First</title>
            <a href="javascript:document.title = 'Ran'; '<p>' + document.title + '%20it</p>'">Run</a>
            <script>document.title = 'First';</script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Link, "Run"), CancellationToken.None));

        after.Url.Should().Be(url);
        after.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "Ran it");
        after.Rows.Should().NotContain(r => r.Role == AccessibilityRole.Link);
    }

    [TestMethod]
    public async Task Script_location_changes_a_form_post_redirect_and_a_meta_refresh_load_their_documents()
    {
        using var server = EchoHttpServer.Start(
            new Dictionary<string, string>
            {
                ["/start"] = "<!doctype html><title>Start</title><button onclick=\"location.href = '/scripted'\">Go</button>",
                ["/scripted"] = "<!doctype html><title>Scripted</title><form method=post action=/submit><input name=q value=v aria-label=Query><button>Send</button></form>",
                ["/refresh"] = "<!doctype html><title>Refresh</title><meta http-equiv=refresh content=\"0; url=/landed\">",
            },
            new Dictionary<string, string> { ["/submit"] = "/refresh" });
        using var driver = NewDriver();
        var start = Loaded(await driver.OpenAsync(server.Url("/start"), CancellationToken.None));

        var scripted = Loaded(await driver.ActivateAsync(RowOf(start, AccessibilityRole.Button, "Go"), CancellationToken.None));
        var landed = Loaded(await driver.ActivateAsync(RowOf(scripted, AccessibilityRole.Button, "Send"), CancellationToken.None));

        scripted.Url.Should().Be(server.Url("/scripted"));
        landed.Url.Should().Be(server.Url("/landed"));
        landed.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "GET /landed");
    }

    [TestMethod]
    public async Task A_link_to_a_named_target_that_does_not_exist_stays_on_the_page()
    {
        Page("b.html", "<!doctype html><title>Second</title>");
        var url = Page("a.html", """
            <!doctype html><title>First</title><a href="b.html" target="elsewhere">Go</a>
            <script>document.title = 'First';</script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Link, "Go"), CancellationToken.None));

        after.Url.Should().Be(url);
        after.Title.Should().Be("First");
    }

    [TestMethod]
    public async Task A_link_whose_click_handler_prevents_default_stays_on_the_page()
    {
        Page("b.html", "<!doctype html><title>Second</title>");
        var url = Page("a.html", """
            <!doctype html><title>First</title>
            <a id="l" href="b.html">Go</a>
            <script>
              document.getElementById('l').addEventListener('click', function (e) {
                e.preventDefault();
                var p = document.createElement('p');
                p.textContent = 'Stayed';
                document.body.appendChild(p);
              });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Link, "Go"), CancellationToken.None));

        after.Url.Should().Be(url);
        after.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "Stayed");
    }

    [TestMethod]
    public async Task A_click_handler_change_shows_in_the_next_outline()
    {
        var url = Page("a.html", ClickCounterPage);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Add"), CancellationToken.None));

        after.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "Added 1");
    }

    [TestMethod]
    public async Task Timer_work_started_by_a_click_settles_before_the_outline_returns()
    {
        var url = Page("a.html", """
            <!doctype html><title>Timer</title>
            <button id="b">Later</button>
            <script>
              document.getElementById('b').addEventListener('click', function () {
                setTimeout(function () {
                  var p = document.createElement('p');
                  p.textContent = 'Timer fired';
                  document.body.appendChild(p);
                }, 30);
              });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Later"), CancellationToken.None));

        after.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "Timer fired");
    }

    [TestMethod]
    public async Task Back_and_forward_walk_history_and_keep_scripts_live()
    {
        var urlA = Page("a.html", ClickCounterPage);
        var urlB = Page("b.html", "<!doctype html><title>Second</title><p>B</p>");
        using var driver = NewDriver();
        Loaded(await driver.OpenAsync(urlA, CancellationToken.None));
        Loaded(await driver.OpenAsync(urlB, CancellationToken.None));

        var back = Loaded(await driver.BackAsync(CancellationToken.None));
        back.Url.Should().Be(urlA);
        var clicked = Loaded(await driver.ActivateAsync(RowOf(back, AccessibilityRole.Button, "Add"), CancellationToken.None));
        clicked.Rows.Should().Contain(r => r.Name == "Added 1");

        var forward = Loaded(await driver.ForwardAsync(CancellationToken.None));
        forward.Url.Should().Be(urlB);
        forward.Title.Should().Be("Second");
    }

    [TestMethod]
    public async Task Back_and_forward_without_history_fail()
    {
        var url = Page("a.html", "<!doctype html><title>Only</title><p>x</p>");
        using var driver = NewDriver();
        Loaded(await driver.OpenAsync(url, CancellationToken.None));

        (await driver.BackAsync(CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
        (await driver.ForwardAsync(CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
    }

    [TestMethod]
    public async Task Reload_restores_the_page_as_served()
    {
        var url = Page("a.html", ClickCounterPage);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Add"), CancellationToken.None));

        var reloaded = Loaded(await driver.ReloadAsync(CancellationToken.None));

        reloaded.Url.Should().Be(url);
        reloaded.Rows.Should().NotContain(r => r.Name == "Added 1");
    }

    [TestMethod]
    public async Task Set_text_updates_the_value_and_runs_input_listeners()
    {
        var url = Page("a.html", """
            <!doctype html><title>Echo</title>
            <input id="q" aria-label="Query">
            <p id="out">empty</p>
            <script>
              var q = document.getElementById('q');
              q.addEventListener('input', function () {
                document.getElementById('out').textContent = 'echo:' + q.value;
              });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        var row = RowOf(first, AccessibilityRole.TextField, "Query");

        var after = Loaded(await driver.SetTextAsync(row, "hello", CancellationToken.None));

        after.Rows[row].Kind.Should().Be(new RowKind.Field("hello"));
        after.Rows.Should().Contain(r => r.Role == AccessibilityRole.Paragraph && r.Name == "echo:hello");
    }

    [TestMethod]
    public async Task Toggle_checks_a_checkbox_on_a_page_without_scripts()
    {
        var url = Page("a.html", """
            <!doctype html><title>Prefs</title>
            <input type="checkbox" id="c"><label for="c">Remember</label>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        var row = RowOf(first, AccessibilityRole.CheckBox, "Remember");
        first.Rows[row].Kind.Should().Be(new RowKind.Toggle(false));

        var after = Loaded(await driver.ActivateAsync(row, CancellationToken.None));

        after.Rows[row].Kind.Should().Be(new RowKind.Toggle(true));
    }

    [TestMethod]
    public async Task Toggle_checks_a_scripted_checkbox_once()
    {
        var url = Page("a.html", """
            <!doctype html><title>Prefs</title>
            <input type="checkbox" id="c"><label for="c">Remember</label>
            <script>
              var changes = 0;
              document.getElementById('c').addEventListener('change', function () { document.title = 'changes ' + ++changes; });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        var row = RowOf(first, AccessibilityRole.CheckBox, "Remember");

        var after = Loaded(await driver.ActivateAsync(row, CancellationToken.None));

        after.Rows[row].Kind.Should().Be(new RowKind.Toggle(true));
        after.Title.Should().Be("changes 1");
    }

    [TestMethod]
    public async Task A_submit_the_page_handles_returns_the_updated_outline()
    {
        var url = Page("a.html", """
            <!doctype html><title>Form</title>
            <form id="f"><input name="q" aria-label="Query"><button>Send</button></form>
            <script>
              document.getElementById('f').addEventListener('submit', function (e) {
                e.preventDefault();
                var p = document.createElement('p');
                p.textContent = 'Handled ' + document.querySelectorAll('p').length;
                document.body.appendChild(p);
              });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Send"), CancellationToken.None));

        after.Rows.Where(r => r.Role == AccessibilityRole.Paragraph).Select(r => r.Name).Should().Equal("Handled 0");
    }

    [TestMethod]
    public async Task Bad_rows_and_wrong_actions_fail()
    {
        var url = Page("a.html", "<!doctype html><title>T</title><h1>Head</h1><a href='b.html'>Link</a>");
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        (await driver.ActivateAsync(-1, CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
        (await driver.ActivateAsync(first.Rows.Count, CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
        (await driver.ActivateAsync(RowOf(first, AccessibilityRole.Heading, "Head"), CancellationToken.None))
            .Should().BeOfType<DriveResult.Failed>();
        (await driver.SetTextAsync(RowOf(first, AccessibilityRole.Link, "Link"), "x", CancellationToken.None))
            .Should().BeOfType<DriveResult.Failed>();
    }

    [TestMethod]
    public async Task Actions_before_any_page_fail()
    {
        using var driver = NewDriver();

        (await driver.ActivateAsync(0, CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
        (await driver.ReloadAsync(CancellationToken.None)).Should().BeOfType<DriveResult.Failed>();
    }

    [TestMethod]
    public async Task A_failed_navigation_keeps_the_current_page_usable()
    {
        var url = Page("a.html", ClickCounterPage);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var missing = await driver.OpenAsync("file://" + Path.Combine(_dir, "missing.html"), CancellationToken.None);

        missing.Should().BeOfType<DriveResult.Failed>()
            .Which.Message.Should().NotBeNullOrWhiteSpace();
        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Add"), CancellationToken.None));
        after.Url.Should().Be(url);
        after.Rows.Should().Contain(r => r.Name == "Added 1");
    }

    private const string ClickCounterPage = """
        <!doctype html><title>Counter</title>
        <button id="b">Add</button>
        <script>
          var n = 0;
          document.getElementById('b').addEventListener('click', function () {
            n = n + 1;
            var p = document.createElement('p');
            p.textContent = 'Added ' + n;
            document.body.appendChild(p);
          });
        </script>
        """;

    private const string PointerPage = """
        <!doctype html><title>Pointer</title>
        <style>
          body { margin: 0 }
          #go, #b, #q, #h { position: absolute; left: 0; width: 200px; height: 40px; display: block; margin: 0; padding: 0; border: 0 }
          #go { top: 0 } #b { top: 100px } #q { top: 200px } #h { top: 300px }
        </style>
        <a id="go" href="b.html"><span>Go</span></a>
        <button id="b">Count</button>
        <input id="q" aria-label="Query" value="old">
        <div id="h">Hover me</div>
        <p id="log">none</p>
        <script>
          var log = document.getElementById('log');
          document.getElementById('b').addEventListener('mousedown', function (e) {
            log.textContent = 'down at ' + e.clientX + ',' + e.clientY;
          });
          document.getElementById('b').addEventListener('click', function () {
            log.textContent += ' then click';
          });
          document.getElementById('h').addEventListener('mouseover', function () {
            log.textContent = 'over';
          });
        </script>
        """;

    [TestMethod]
    public async Task A_click_on_a_link_child_follows_the_link()
    {
        var url = Page("a.html", PointerPage);
        Page("b.html", "<!doctype html><title>Second</title><p>B</p>");
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var result = await ClickAsync(driver, new ViewportPoint(10, 10), CancellationToken.None);

        Loaded(result).Title.Should().Be("Second");
    }

    [TestMethod]
    public async Task A_click_on_a_select_opens_its_picker_and_a_click_on_an_option_chooses_it()
    {
        // The select spans y 0 to 24; the picker's 20px rows start at y 25: a, b, c. A text field lies under b and a
        // link under c.
        var url = Page("a.html", """
            <!doctype html>
            <style>html, body { margin: 0 } select { position: absolute; top: 0; left: 0; width: 120px; font: 16px/20px sans-serif }
            h1 { position: absolute; top: 200px }</style>
            <select><option>a<option>b<option>c</select><h1>none</h1>
            <input aria-label=Under style="position: absolute; top: 46px; left: 0; width: 150px; height: 20px; padding: 0; border: 0">
            <a href=b.html style="position: absolute; top: 66px; left: 0; display: block; width: 150px; height: 20px">Under link</a>
            <script>
            var s = document.querySelector('select');
            s.addEventListener('change', function () { document.querySelector('h1').textContent = 'chose ' + s.value; });
            </script>
            """);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        Page("b.html", "<!doctype html><title>Second</title>");
        await ClickAsync(driver, new ViewportPoint(60, 12), CancellationToken.None);
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        var result = await ClickAsync(driver, new ViewportPoint(60, 56), CancellationToken.None);

        var at = ((int)(36 * picture!.Scale) * picture.Width + (int)(100 * picture.Scale)) * 4;
        picture.Rgba.AsSpan(at, 3).ToArray().Should().Equal([30, 144, 255], "the picker shows with the selected option highlighted");
        Loaded(result).Rows
            .Should().Contain(static r => r.Name == "chose b", "the field under the row gets no click");

        await ClickAsync(driver, new ViewportPoint(60, 12), CancellationToken.None);
        var second = await ClickAsync(driver, new ViewportPoint(60, 76), CancellationToken.None);
        var overLink = Loaded(second);

        overLink.Title.Should().NotBe("Second", "the link under the row is not followed");
        overLink.Rows.Should().Contain(static r => r.Name == "chose c");
    }

    [TestMethod]
    public async Task A_click_sends_mousedown_and_click_at_the_point()
    {
        var url = Page("a.html", PointerPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var result = await ClickAsync(driver, new ViewportPoint(20, 110), CancellationToken.None);

        Loaded(result).Rows
            .Should().Contain(static r => r.Name == "down at 20,110 then click");
    }

    [TestMethod]
    public async Task A_press_on_a_text_field_focuses_it_and_typed_keys_edit_its_value()
    {
        var url = Page("a.html", PointerPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var pointer = new Engine.PointerInput(20, 210, MouseButton.Primary, EventModifiers.None);
        var pressed = await driver.PressAsync(pointer, CancellationToken.None);
        await driver.ReleaseAsync(pointer, CancellationToken.None);
        var typed = await driver.PressKeysAsync(
            [new PageKey("End", EventModifiers.None), new PageKey("!", EventModifiers.None), new PageKey("?", EventModifiers.None),
             new PageKey("Backspace", EventModifiers.None)],
            CancellationToken.None);

        pressed.Should().BeOfType<DriveResult.Loaded>().Which.TakesText.Should().BeTrue();
        var outline = Loaded(typed);
        outline.Rows[RowOf(outline, AccessibilityRole.TextField, "Query")].FieldText.Should().Be("old!");
    }

    [TestMethod]
    public async Task Caret_moves_in_one_batch_of_keys_see_the_text_typed_before_them()
    {
        var url = Page("a.html", """
            <!doctype html><title>Batch</title>
            <style>body { margin: 0 } input, textarea { display: block; width: 300px; font: 16px/20px monospace }</style>
            <input aria-label="Line">
            <textarea aria-label="Lines" rows="4"></textarea>
            """);
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        await driver.FocusAsync(RowOf(outline, AccessibilityRole.TextField, "Line"), CancellationToken.None);
        await driver.PressKeysAsync(Keys("a", "b", "c", "Home", "X"), CancellationToken.None);
        await driver.FocusAsync(RowOf(outline, AccessibilityRole.TextField, "Lines"), CancellationToken.None);
        var after = Loaded(await driver.PressKeysAsync(Keys("a", "Enter", "b", "ArrowUp", "X"), CancellationToken.None));

        after.Rows[RowOf(after, AccessibilityRole.TextField, "Line")].FieldText.Should().Be("Xabc");
        after.Rows[RowOf(after, AccessibilityRole.TextField, "Lines")].FieldText.Should().Be("aX\nb");
    }

    private static PageKey[] Keys(params string[] keys) => [.. keys.Select(static key => new PageKey(key, EventModifiers.None))];

    [TestMethod]
    public async Task Enter_in_a_form_field_sends_the_form()
    {
        var url = Page("a.html", """
            <!doctype html><title>First</title>
            <form action="b.html"><input name="q" aria-label="Query" autofocus></form>
            """);
        Page("b.html", "<!doctype html><title>Second</title>");
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        await driver.FocusAsync(RowOf(outline, AccessibilityRole.TextField, "Query"), CancellationToken.None);

        var result = await driver.PressKeysAsync(
            [new PageKey("h", EventModifiers.None), new PageKey("i", EventModifiers.None), new PageKey("Enter", EventModifiers.None)],
            CancellationToken.None);

        var second = Loaded(result);
        second.Title.Should().Be("Second");
        second.Url.Should().EndWith("b.html?q=hi");
    }

    private const string SelectPage = """
        <!doctype html><title>Select</title>
        <style>body { margin: 0; font: 20px/40px sans-serif } p { margin: 0; white-space: nowrap }</style>
        <p>Hello world</p>
        <input aria-label="Box" value="" style="position: absolute; top: 100px; left: 0; width: 300px">
        """;

    [TestMethod]
    public async Task A_drag_selects_text_that_the_picture_shows_and_copy_puts_it_on_the_clipboard()
    {
        var url = Page("a.html", SelectPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);
        var before = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        await driver.PressAsync(new(1, 20, MouseButton.Primary, EventModifiers.None), CancellationToken.None);
        await driver.HoverAsync(new ViewportPoint(60, 20), CancellationToken.None);
        await driver.HoverAsync(new ViewportPoint(600, 20), CancellationToken.None);
        await driver.ReleaseAsync(new(600, 20, MouseButton.Primary, EventModifiers.None), CancellationToken.None);
        var selected = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        driver.TakeCopiedText().Should().BeNull("nothing has been copied yet");
        await driver.CopyAsync(CancellationToken.None);

        driver.TakeCopiedText().Should().Be("Hello world");
        driver.TakeCopiedText().Should().BeNull("the copy was already reported");
        selected!.Rgba.Should().NotEqual(before!.Rgba, "the picture paints the selection");
    }

    [TestMethod]
    public async Task A_paste_inserts_the_text_into_the_focused_field_without_reporting_a_copy()
    {
        var url = Page("a.html", SelectPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);
        await ClickAsync(driver, new ViewportPoint(20, 110), CancellationToken.None);

        var outline = Loaded(await driver.PasteAsync("two\nlines", CancellationToken.None));

        outline.Rows[RowOf(outline, AccessibilityRole.TextField, "Box")].FieldText.Should().Be("two lines");
        driver.TakeCopiedText().Should().BeNull();
    }

    [TestMethod]
    public async Task Two_presses_far_apart_in_time_do_not_select_a_word()
    {
        var url = Page("a.html", SelectPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        await ClickAsync(driver, new ViewportPoint(20, 20), CancellationToken.None);
        await Task.Delay(700);
        await ClickAsync(driver, new ViewportPoint(20, 20), CancellationToken.None);
        await driver.CopyAsync(CancellationToken.None);

        driver.TakeCopiedText().Should().BeNull("a slow second click only places the caret, so there is nothing to copy");
    }

    [TestMethod]
    public async Task A_click_after_scrolling_hits_what_the_picture_shows()
    {
        var url = Page("a.html", """
            <!doctype html><title>First</title>
            <style>body { margin: 0 } a { display: block; height: 100px }</style>
            <div style="height: 3000px">Top</div>
            <a href="b.html">Bottom link</a>
            """);
        Page("b.html", "<!doctype html><title>Second</title><p>B</p>");
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);
        await driver.PictureAsync(new PictureScroll.Bottom(), CancellationToken.None);

        var result = await ClickAsync(driver, new ViewportPoint(50, 750), CancellationToken.None);

        Loaded(result).Title.Should().Be("Second");
    }

    [TestMethod]
    public async Task A_click_on_empty_space_leaves_the_page_as_it_was()
    {
        var url = Page("a.html", PointerPage);
        using var driver = NewDriver();
        var before = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var result = await ClickAsync(driver, new ViewportPoint(900, 700), CancellationToken.None);

        Loaded(result).Should().BeEquivalentTo(before);
    }

    [TestMethod]
    [DataRow("", "75,90,0")]
    [DataRow("touchstart", "0,0,0")]
    [DataRow("touchmove", "0,0,0")]
    [Spec("touch-events", "https://www.w3.org/TR/touch-events/#the-touchmove-event")]
    public async Task Swipe_scrolls_the_original_container_unless_prevented(string prevent, string offsets)
    {
        using var driver = new PageDriver(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: true);
        var url = Page("swipe.html", $$"""
            <!doctype html><style>body{margin:0;height:1800px}#pad{overflow:auto;width:240px;height:180px}</style>
            <div id="pad"><div style="width:600px;height:700px"></div></div><p id="log"></p>
            <script>
              const pad = document.getElementById('pad');
              if ('{{prevent}}') pad.addEventListener('{{prevent}}', e => e.preventDefault(), {passive:false});
              pad.addEventListener('touchend', () => {
                document.getElementById('log').textContent = [pad.scrollLeft,pad.scrollTop,window.scrollY].join(',');
              });
            </script>
            """);
        var ct = CancellationToken.None;
        await driver.OpenAsync(url, ct);
        await driver.PressAsync(new(100, 130, MouseButton.Primary, EventModifiers.None), ct);
        await driver.HoverAsync(new ViewportPoint(60, 75), ct);
        var result = Loaded(await driver.ReleaseAsync(new(25, 40, MouseButton.Primary, EventModifiers.None), ct));
        result.Rows.Should().Contain(r => r.Name == offsets);
    }

    [TestMethod]
    [Spec("touch-events", "https://www.w3.org/TR/touch-events/#touchevent-interface")]
    [Spec("pointerevents", "https://www.w3.org/TR/pointerevents/#implicit-pointer-capture")]
    public async Task Touch_drag_keeps_the_start_target_and_only_a_tap_clicks()
    {
        using var driver = new PageDriver(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: true);
        var url = Page("touch.html", """
            <!doctype html><style>body {margin:0} #pad {height:60px}</style>
            <div id="pad"></div><p id="log"></p>
            <script>
              var seen = [];
              for (const type of ['pointerdown','pointermove','pointerup','touchstart','touchmove','touchend','click']) {
                document.addEventListener(type, function(e) {
                  const detail = e.pointerType || (e.touches.length + '/' + e.changedTouches.item(0).clientY);
                  seen.push((e.isTrusted ? e.target.id : 'untrusted') + ':' + type + ':' + detail);
                  document.getElementById('log').textContent = seen.join(' ');
                });
              }
            </script>
            """);
        var ct = CancellationToken.None;
        await driver.OpenAsync(url, ct);
        var start = new ViewportPoint(20, 30);
        var end = new ViewportPoint(20, 110);
        (await driver.HoverAsync(start, ct)).Should().BeNull();
        await driver.PressAsync(Primary(start), ct);
        await driver.HoverAsync(end, ct);
        var drag = Loaded(await driver.ReleaseAsync(Primary(end), ct));
        drag.Rows.Should().Contain(static r => r.Name == "pad:pointerdown:touch pad:touchstart:1/30 pad:pointermove:touch pad:touchmove:1/110 pad:pointerup:touch pad:touchend:0/110");

        var tap = Loaded(await ClickAsync(driver, start, ct));
        tap.Rows.Should().Contain(static r => r.Name.EndsWith("pad:touchend:0/30 pad:click:touch", StringComparison.Ordinal));
    }

    [TestMethod]
    [Spec("touch-events", "https://www.w3.org/TR/touch-events/#the-touchcancel-event")]
    public async Task Interrupted_and_prevented_contacts_do_not_activate_a_link()
    {
        using var driver = new PageDriver(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: true);
        var url = Page("cancel.html", """
            <!doctype html><style>a {display:block;height:80px}</style><a href="next.html">Link</a>
            <script>
              const a = document.querySelector('a');
              a.addEventListener('touchcancel', () => a.textContent = 'Cancelled');
              a.addEventListener('touchstart', e => e.preventDefault(), {passive:false});
            </script>
            """);
        Page("next.html", "<p>Next</p>");
        var ct = CancellationToken.None;
        await driver.OpenAsync(url, ct);
        var point = new ViewportPoint(30, 30);
        await driver.PressAsync(Primary(point), ct);
        var left = await driver.HoverAsync(null, ct);
        Loaded(left!).Rows.Should().Contain(static r => r.Name == "Cancelled");
        Loaded(await ClickAsync(driver, point, ct)).Url.Should().Be(url);
    }

    [TestMethod]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#useraction-pseudos")]
    public async Task Hover_and_press_repaint_css_without_script()
    {
        using var driver = NewDriver();
        var url = Page("css.html", """
            <!doctype html><style>body { margin:0 } div { height:60px }
            div:hover { background:red } div:active { background:blue }</style><div></div>
            """);
        var ct = CancellationToken.None;
        await driver.OpenAsync(url, ct);
        var point = new ViewportPoint(20, 20);
        (await driver.HoverAsync(point, ct)).Should().NotBeNull();
        ShowsRed((await driver.PictureAsync(new PictureScroll.Stay(), ct))!, 20).Should().BeTrue();
        (await driver.HoverAsync(new ViewportPoint(30, 20), ct)).Should().BeNull();
        await driver.PressAsync(Primary(point), ct);
        var pressed = (await driver.PictureAsync(new PictureScroll.Stay(), ct))!;
        pressed.Rgba.AsSpan((20 * pressed.Width + 100) * 4, 3).ToArray().Should().Equal([0, 0, 255]);
        await driver.ReleaseAsync(Primary(point), ct);
        ShowsRed((await driver.PictureAsync(new PictureScroll.Stay(), ct))!, 20).Should().BeTrue();
        (await driver.HoverAsync(new ViewportPoint(20, 100), ct)).Should().NotBeNull();
        ShowsRed((await driver.PictureAsync(new PictureScroll.Stay(), ct))!, 20).Should().BeFalse();
    }

    [TestMethod]
    public async Task Hover_reports_a_change_only_when_page_handlers_change_it()
    {
        var url = Page("a.html", PointerPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var entered = await driver.HoverAsync(new ViewportPoint(20, 310), CancellationToken.None);
        var stayed = await driver.HoverAsync(new ViewportPoint(30, 310), CancellationToken.None);

        Loaded(entered!).Rows.Should().Contain(static r => r.Name == "over");
        stayed.Should().BeNull();
    }

    private const string TrustPage = """
        <!doctype html><title>Trust</title>
        <style>
          body { margin: 0 }
          #b, #q, #h { position: absolute; left: 0; width: 200px; height: 40px; display: block; margin: 0; padding: 0; border: 0 }
          #b { top: 0 } #q { top: 100px } #h { top: 200px }
        </style>
        <button id="b">Press</button>
        <input id="q" aria-label="Query">
        <div id="h">Hover me</div>
        <p id="log"></p>
        <script>
          var seen = [];
          ['pointerover', 'mouseover', 'pointermove', 'mousemove', 'pointerdown', 'mousedown', 'pointerup', 'mouseup',
           'click', 'focus', 'beforeinput', 'input', 'change'].forEach(function (type) {
            document.addEventListener(type, function (e) {
              if (e.target.id) { seen.push(type + '@' + e.target.id + (e.isTrusted ? '' : ':untrusted')); }
              document.getElementById('log').textContent = seen.join(' ');
            }, true);
          });
        </script>
        """;

    [TestMethod]
    public async Task A_click_moves_the_pointer_then_fires_trusted_pointer_and_mouse_events_and_focuses_the_target()
    {
        var url = Page("a.html", TrustPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var result = await ClickAsync(driver, new ViewportPoint(20, 10), CancellationToken.None);

        Loaded(result).Rows.Should().Contain(static r =>
            r.Name == "pointerover@b mouseover@b pointermove@b mousemove@b pointerdown@b mousedown@b focus@b pointerup@b mouseup@b click@b");
    }

    [TestMethod]
    public async Task Activating_a_row_fires_a_trusted_click()
    {
        var url = Page("a.html", TrustPage);
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(outline, AccessibilityRole.Button, "Press"), CancellationToken.None));

        after.Rows.Should().Contain(static r => r.Name == "click@b");
    }

    [TestMethod]
    public async Task Set_text_fires_trusted_focus_input_and_change()
    {
        var url = Page("a.html", TrustPage);
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.SetTextAsync(RowOf(outline, AccessibilityRole.TextField, "Query"), "hi", CancellationToken.None));

        after.Rows.Should().Contain(static r => r.Name == "focus@q beforeinput@q input@q change@q");
    }

    [TestMethod]
    public async Task Hover_fires_trusted_pointer_and_mouse_boundary_and_move_events()
    {
        var url = Page("a.html", TrustPage);
        using var driver = NewDriver();
        await driver.OpenAsync(url, CancellationToken.None);

        var entered = await driver.HoverAsync(new ViewportPoint(20, 210), CancellationToken.None);

        Loaded(entered!).Rows.Should().Contain(static r =>
            r.Name == "pointerover@h mouseover@h pointermove@h mousemove@h");
    }

    [TestMethod]
    public async Task Removing_the_hovered_element_hovers_what_lies_beneath_the_still_pointer()
    {
        var url = Page("a.html", """
            <!doctype html><title>Beneath</title>
            <style>
              body { margin: 0 }
              #b, #h, #g { position: absolute; left: 0; width: 200px; height: 40px; margin: 0; padding: 0; border: 0 }
              #b { top: 0 } #h, #g { top: 200px }
            </style>
            <button id="b" onclick="document.getElementById('h').remove()">Remove</button>
            <div id="g">Beneath</div><div id="h">Hover me</div>
            <p id="log"></p>
            <script>
              ['mouseover', 'mouseout'].forEach(function (type) {
                document.addEventListener(type, function (e) {
                  if (e.target.id) { document.getElementById('log').textContent += ' ' + type + '@' + e.target.id; }
                }, true);
              });
            </script>
            """);
        using var driver = NewDriver();
        var outline = Loaded(await driver.OpenAsync(url, CancellationToken.None));
        await driver.HoverAsync(new ViewportPoint(20, 210), CancellationToken.None);

        var after = Loaded(await driver.ActivateAsync(RowOf(outline, AccessibilityRole.Button, "Remove"), CancellationToken.None));

        after.Rows.Should().Contain(static r => r.Name == "mouseover@h mouseover@g");
    }

    private const string WidthPage = """
        <!doctype html><title>Width</title>
        <p id="w">unset</p>
        <script>
          function show(prefix) { document.getElementById('w').textContent = prefix + ' ' + innerWidth; }
          show('load');
          addEventListener('resize', function () { show('resized'); });
        </script>
        """;

    [TestMethod]
    public async Task The_first_load_uses_the_viewport_set_before_it()
    {
        using var driver = NewDriver();
        (await driver.ResizeAsync(PageFrame.Unscaled(new ViewportSize(640, 352)), CancellationToken.None)).Should().BeNull();

        var outline = Loaded(await driver.OpenAsync(Page("w.html", WidthPage), CancellationToken.None));
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        outline.Rows.Should().Contain(static r => r.Name == "load 640");
        (picture!.Width, picture.Height).Should().Be((640, 352));
    }

    [TestMethod]
    public async Task Resize_relays_out_the_open_page_and_tells_its_scripts()
    {
        using var driver = NewDriver();
        await driver.OpenAsync(Page("w.html", WidthPage), CancellationToken.None);

        var resized = await driver.ResizeAsync(PageFrame.Unscaled(new ViewportSize(480, 320)), CancellationToken.None);
        var unchanged = await driver.ResizeAsync(PageFrame.Unscaled(new ViewportSize(480, 320)), CancellationToken.None);
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        Loaded(resized!).Rows.Should().Contain(static r => r.Name == "resized 480");
        unchanged.Should().BeNull();
        (picture!.Width, picture.Height).Should().Be((480, 320));
    }

    [TestMethod]
    public async Task A_scaled_frame_paints_exactly_the_picture_size_and_sets_the_device_pixel_ratio()
    {
        // 80x24 cells of 9x20 pixels: the page lays out 640x392 at scale 1.125, painted 720x441 and cut to 720x440.
        var frame = PictureBox.Frame(new TerminalSize(80, 24, new CellSize.Pixels(9, 20)));
        using var driver = NewDriver();
        await driver.ResizeAsync(frame, CancellationToken.None);

        var outline = Loaded(await driver.OpenAsync(Page("r.html", """
            <!doctype html><title>Ratio</title>
            <p id="r">unset</p>
            <script>document.getElementById('r').textContent = 'ratio ' + devicePixelRatio + ' ' + innerWidth + 'x' + innerHeight;</script>
            """), CancellationToken.None));
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        outline.Rows.Should().Contain(static r => r.Name == "ratio 1.125 640x392");
        (picture!.Width, picture.Height, picture.Scale).Should().Be((720, 440, 1.125));
        picture.Rgba.Should().HaveCount(720 * 440 * 4);
    }

    [TestMethod]
    public async Task A_scale_change_alone_repaints_at_the_new_scale_and_scripts_read_the_new_ratio()
    {
        using var driver = NewDriver();
        await driver.ResizeAsync(PageFrame.Unscaled(new ViewportSize(640, 352)), CancellationToken.None);
        await driver.OpenAsync(Page("r.html", """
            <!doctype html><title>Ratio</title>
            <p id="r">unset</p>
            <script>
              function show() {
                document.getElementById('r').textContent = 'ratio ' + devicePixelRatio + ' '
                  + matchMedia('(min-resolution: 2dppx)').matches;
              }
              show();
              setInterval(show, 10);
            </script>
            """), CancellationToken.None);

        var rescaled = await driver.ResizeAsync(PageFrame.Scaled(new ViewportSize(640, 352), 2, 1280, 704)!, CancellationToken.None);
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);

        Loaded(rescaled!).Rows.Should().Contain(static r => r.Name == "ratio 2 true");
        (picture!.Width, picture.Height).Should().Be((1280, 704));
        picture.Rgba.Should().HaveCount(1280 * 704 * 4);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<script>;</script>")]
    public async Task A_lazy_image_scrolled_into_the_picture_loads_and_shows(string script)
    {
        Page("red.svg", "<svg xmlns='http://www.w3.org/2000/svg' width='200' height='200'><rect width='200' height='200' fill='#f00'/></svg>");
        var url = Page("lazy.html", """
            <!doctype html><body style="margin:0">
              <div style="height:3000px"></div>
              <img loading=lazy src="red.svg" style="display:block;width:200px;height:200px">
            </body>
            """ + script);
        using var driver = NewDriver();
        Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var picture = await driver.PictureAsync(new PictureScroll.Bottom(), CancellationToken.None);
        // The image loads off the page thread. Each picture runs a frame that takes up a finished load.
        for (var i = 0; i < 100 && !ShowsRed(picture!); i++)
        {
            await Task.Delay(20);
            picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        }

        ShowsRed(picture!).Should().BeTrue();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<script>;</script>")]
    public async Task A_lazy_image_a_resize_brings_near_loads_and_shows(string script)
    {
        Page("red.svg", "<svg xmlns='http://www.w3.org/2000/svg' width='200' height='200'><rect width='200' height='200' fill='#f00'/></svg>");
        var url = Page("lazy-resize.html", """
            <!doctype html><body style="margin:0">
              <div style="height:2200px"></div>
              <img loading=lazy src="red.svg" style="display:block;width:200px;height:200px">
            </body>
            """ + script);
        using var driver = NewDriver();
        Loaded(await driver.OpenAsync(url, CancellationToken.None));

        await driver.ResizeAsync(PageFrame.Unscaled(new ViewportSize(1280, 2500)), CancellationToken.None);
        var picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        for (var i = 0; i < 100 && !ShowsRed(picture!, 2300); i++)
        {
            await Task.Delay(20);
            picture = await driver.PictureAsync(new PictureScroll.Stay(), CancellationToken.None);
        }

        ShowsRed(picture!, 2300).Should().BeTrue();
    }

    // The image fills the bottom 200 rows of the picture.
    private static bool ShowsRed(PagePicture picture) => ShowsRed(picture, picture.Height - 100);

    private static bool ShowsRed(PagePicture picture, int row)
    {
        var offset = ((row * picture.Width) + 100) * 4;
        return picture.Rgba[offset] == 255 && picture.Rgba[offset + 1] == 0 && picture.Rgba[offset + 2] == 0;
    }

    private static Engine.PointerInput Primary(ViewportPoint point) => new(point.X, point.Y, MouseButton.Primary, EventModifiers.None);

    private static async Task<DriveResult> ClickAsync(PageDriver driver, ViewportPoint point, CancellationToken ct)
    {
        var pointer = Primary(point);
        await driver.PressAsync(pointer, ct);
        return await driver.ReleaseAsync(pointer, ct);
    }

    private static PageDriver NewDriver() => new(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: false);

    private string Page(string name, string html)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, html);
        return "file://" + path.Replace('\\', '/');
    }

    private static PageOutline Loaded(DriveResult result)
    {
        result.Should().BeOfType<DriveResult.Loaded>(result is DriveResult.Failed f ? f.Message : "");
        return ((DriveResult.Loaded)result).Outline;
    }

    private static int RowOf(PageOutline outline, AccessibilityRole role, string name)
    {
        for (var i = 0; i < outline.Rows.Count; i++)
        {
            if (outline.Rows[i].Role == role && outline.Rows[i].Name == name)
            {
                return i;
            }
        }

        throw new AssertFailedException($"No {role} row named \"{name}\".");
    }
}
