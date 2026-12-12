// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Engine.Accessibility;
using Starling.Headless.Browse;

namespace Starling.Headless.Tests;

[TestClass]
public sealed class FormSubmissionTests
{
    private string _dir = "";

    [TestInitialize]
    public void CreateFixtureDirectory()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"starling-forms-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void DeleteFixtureDirectory() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public async Task A_get_form_opens_its_action_with_the_entries_as_the_query()
    {
        var results = Page("results.html", "<!doctype html><title>Results</title><p>Found</p>");
        var url = Page("a.html", """
            <!doctype html><title>Search</title>
            <form action="results.html#top">
              <input name="q" aria-label="Query" value="café au lait">
              <input type="checkbox" name="remember" aria-label="Remember" checked>
              <input type="checkbox" name="skip" aria-label="Skip">
              <button name="go" value="search">Search</button>
            </form>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Search"), CancellationToken.None));

        after.Title.Should().Be("Results");
        after.Url.Should().Be(results + "?q=caf%C3%A9+au+lait&remember=on&go=search#top");
    }

    [TestMethod]
    public async Task A_post_form_sends_its_entries_url_encoded()
    {
        using var server = EchoHttpServer.Start();
        var outline = await SubmitAsync($"""
            <form method="post" action="{server.Url("/save")}">
              <input name="q" aria-label="Query" value="café">
              <input type="checkbox" name="remember" aria-label="Remember" checked>
              <button>Send</button>
            </form>
            """);

        Paragraphs(outline).Should().Equal("POST /save", "application/x-www-form-urlencoded", "q=caf%C3%A9&remember=on");
    }

    [TestMethod]
    public async Task A_multipart_form_sends_each_entry_as_a_part()
    {
        using var server = EchoHttpServer.Start();
        var outline = await SubmitAsync($"""
            <form method="post" enctype="multipart/form-data" action="{server.Url("/upload")}">
              <input name="q" aria-label="Query" value="cats">
              <button>Send</button>
            </form>
            """);

        var paragraphs = Paragraphs(outline);
        paragraphs[0].Should().Be("POST /upload");
        paragraphs[1].Should().StartWith("multipart/form-data; boundary=");
        var boundary = paragraphs[1]["multipart/form-data; boundary=".Length..];
        paragraphs[2].Should().Be($"--{boundary} Content-Disposition: form-data; name=\"q\" cats --{boundary}--");
    }

    [TestMethod]
    public async Task A_text_plain_form_sends_one_line_per_entry()
    {
        using var server = EchoHttpServer.Start();
        var outline = await SubmitAsync($"""
            <form method="post" enctype="text/plain" action="{server.Url("/note")}">
              <input name="a" aria-label="A" value="1">
              <input name="b" aria-label="B" value="2">
              <button>Send</button>
            </form>
            """);

        Paragraphs(outline).Should().Equal("POST /note", "text/plain", "a=1 b=2");
    }

    [TestMethod]
    public async Task The_submitter_overrides_the_form_action_method_and_encoding()
    {
        using var server = EchoHttpServer.Start();
        var outline = await SubmitAsync($"""
            <form action="{server.Url("/form")}">
              <input name="q" aria-label="Query" value="x">
              <button formmethod="post" formaction="{server.Url("/button")}" formenctype="text/plain">Send</button>
            </form>
            """);

        Paragraphs(outline).Should().Equal("POST /button", "text/plain", "q=x");
    }

    [TestMethod]
    public async Task A_novalidate_form_is_sent_with_an_empty_required_field()
    {
        using var server = EchoHttpServer.Start();
        var outline = await SubmitAsync($"""
            <form novalidate action="{server.Url("/find")}">
              <input name="q" aria-label="Query" required>
              <button>Send</button>
            </form>
            """);

        Paragraphs(outline).Should().Equal("GET /find?q=", "-", "");
    }

    [TestMethod]
    public async Task Dialog_forms_and_mailto_actions_are_not_sent()
    {
        using var driver = NewDriver();
        var dialog = Loaded(await driver.OpenAsync(Page("d.html", Form("<form method='dialog'><button>Close</button></form>")), CancellationToken.None));
        var dialogResult = await driver.ActivateAsync(RowOf(dialog, AccessibilityRole.Button, "Close"), CancellationToken.None);
        var mail = Loaded(await driver.OpenAsync(Page("m.html", Form("<form action='mailto:a@b.test'><button>Mail</button></form>")), CancellationToken.None));
        var mailResult = await driver.ActivateAsync(RowOf(mail, AccessibilityRole.Button, "Mail"), CancellationToken.None);

        dialogResult.Should().Be(new DriveResult.Failed("Form not sent: the form has no dialog to close."));
        mailResult.Should().Be(new DriveResult.Failed("Form not sent: cannot submit to mailto: URLs."));
    }

    [TestMethod]
    public async Task A_formdata_listener_changes_the_submitted_entries()
    {
        var results = Page("results.html", "<!doctype html><title>Results</title>");
        var url = Page("f.html", """
            <!doctype html><title>Search</title>
            <form id=f action="results.html">
              <input name="q" aria-label="Query" value="cats">
              <input name="drop" aria-label="Drop" value="x">
              <button>Search</button>
            </form>
            <script>
            document.getElementById('f').addEventListener('formdata', function (e) {
              e.formData.delete('drop');
              e.formData.append('extra', '1');
            });
            </script>
            """);
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(url, CancellationToken.None));

        var after = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Search"), CancellationToken.None));

        after.Url.Should().Be(results + "?q=cats&extra=1");
    }

    [TestMethod]
    public async Task A_dialog_form_inside_an_open_dialog_closes_it_with_the_submitter_value()
    {
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(Page("o.html", Form("""
            <dialog id=d open><form method=dialog><button value=yes>Close</button></form></dialog>
            <p id=out>none</p>
            <script>
            var d = document.getElementById('d');
            d.addEventListener('close', function () { document.getElementById('out').textContent = 'closed:' + d.returnValue; });
            </script>
            """)), CancellationToken.None));

        var closed = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Close"), CancellationToken.None));

        closed.Rows.Should().NotContain(r => r.Role == AccessibilityRole.Button && r.Name == "Close");
        Paragraphs(closed).Should().Equal("closed:yes");
    }

    [TestMethod]
    public async Task A_post_from_a_served_page_sends_its_origin_and_referrer()
    {
        var form = Form("<form method='post' action='/save'><input name='q' aria-label='Query' value='x'><button>Send</button></form>");
        using var server = EchoHttpServer.Start(new Dictionary<string, string> { ["/form"] = form });
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(server.Url("/form"), CancellationToken.None));

        var sent = Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Send"), CancellationToken.None));

        Paragraphs(sent)[0].Should().Be("POST /save");
        sent.Title.Should().Be($"Origin http://localhost:{server.Port} Referer {server.Url("/form")}");
    }

    private async Task<PageOutline> SubmitAsync(string form)
    {
        using var driver = NewDriver();
        var first = Loaded(await driver.OpenAsync(Page("a.html", Form(form)), CancellationToken.None));
        return Loaded(await driver.ActivateAsync(RowOf(first, AccessibilityRole.Button, "Send"), CancellationToken.None));
    }

    private static string Form(string form) => "<!doctype html><title>Form</title>" + form;

    private static List<string> Paragraphs(PageOutline outline) =>
        [.. outline.Rows.Where(static r => r.Role == AccessibilityRole.Paragraph).Select(static r => r.Name)];

    private string Page(string name, string html)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, html);
        return "file://" + path.Replace('\\', '/');
    }

    private static PageDriver NewDriver() => new(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: false);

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
