// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Typed text that is not yet a valid value: the control shows it, and <c>value</c> is sanitized.</summary>
[TestClass]
public sealed class PageSessionTypedTextTests
{
    // Reports value, badInput and valueMissing of #f into #log after each input event and on demand.
    private const string Report = """
        <p id=log></p>
        <script>
        var f = document.getElementById('f');
        function report() {
          document.getElementById('log').textContent = JSON.stringify(f.value) + ' ' + f.validity.badInput + ' '
            + f.validity.valueMissing + ' ' + f.matches(':placeholder-shown');
        }
        f.addEventListener('input', report);
        document.addEventListener('keydown', function (e) { if (e.key === 'F2') { report(); } });
        </script>
        """;

    private static async Task<string> Log(PageSession session) => (await session.QueryAsync("#log")).Single().Text;

    private static async Task<PageSession> Open(Pages files, string control)
    {
        var url = files.Write("typed.html", control + Report);
        var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#f");
        return session;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#number-state-(type=number)", "4.10.5.1.13")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#dom-validitystate-badinput", "4.10.20.3")]
    public async Task A_number_input_keeps_intermediate_text_while_its_value_is_empty()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f type=number required placeholder=n>");

        await session.TypeTextAsync("-");

        (await Log(session)).Should().Be("\"\" true false false");

        await session.TypeTextAsync("1.");

        (await Log(session)).Should().Be("\"\" true false false");

        await session.TypeTextAsync("5");

        (await Log(session)).Should().Be("\"-1.5\" false false false");
        (await session.QueryAsync("#f")).Single().Value.Should().Be("-1.5");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#number-state-(type=number)", "4.10.5.1.13")]
    public async Task Backspace_edits_the_typed_text_not_the_sanitized_value()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f type=number>");

        await session.TypeTextAsync("1e");
        await session.PressKeyAsync("Backspace");

        (await Log(session)).Should().Be("\"1\" false false false");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#dom-input-value-value", "4.10.5.4")]
    public async Task Setting_value_from_script_discards_the_typed_text()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <input id=f type=number placeholder=n>
            <script>
            document.addEventListener('keydown', function (e) { if (e.key === 'F3') { document.getElementById('f').value = ''; } });
            </script>
            """);
        await session.TypeTextAsync("1.");

        await session.PressKeyAsync("F3");
        await session.PressKeyAsync("F2");

        (await Log(session)).Should().Be("\"\" false false true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#email-state-(type=email)", "4.10.5.1.5")]
    public async Task An_email_input_shows_surrounding_spaces_and_strips_them_from_its_value()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f type=email>");

        await session.TypeTextAsync(" a@b.c");

        (await Log(session)).Should().Be("\"a@b.c\" false false false");

        await session.PressKeyAsync("Home");
        await session.TypeTextAsync("x");

        (await Log(session)).Should().Be("\"x a@b.c\" false false false");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#dom-validitystate-badinput", "4.10.20.3")]
    public async Task A_form_reset_discards_typed_text_and_clears_bad_input()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <form id=form><input id=f type=number value=3></form>
            <script>
            document.addEventListener('keydown', function (e) { if (e.key === 'F3') { document.getElementById('form').reset(); } });
            </script>
            """);
        await session.PressKeyAsync("Backspace");
        await session.TypeTextAsync("-");

        (await Log(session)).Should().Be("\"\" true false false");

        await session.PressKeyAsync("F3");
        await session.PressKeyAsync("F2");

        (await Log(session)).Should().Be("\"3\" false false false");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-typed-" + Guid.NewGuid());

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
