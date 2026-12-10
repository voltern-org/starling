// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary><c>select</c> and <c>selectionchange</c> at text controls.</summary>
[TestClass]
public sealed class PageSessionTextSelectionEventTests
{
    // Logs select and selectionchange at #f, and selectionchange that bubbles to the document from #f. Each
    // F2 press closes a group; events inside a group are sorted, since their task order is not pinned.
    private const string Log = """
        <p id=log></p>
        <script>
        var f = document.getElementById('f');
        var group = [];
        var groups = [];
        ['select', 'selectionchange'].forEach(function (type) {
          f.addEventListener(type, function (e) { group.push(type + (e.bubbles ? '' : ':nobubble') + (e.isTrusted ? '' : ':untrusted')); });
        });
        document.addEventListener('selectionchange', function (e) { if (e.target === f) { group.push('document'); } });
        document.addEventListener('keydown', function (e) {
          if (e.key === 'F2') {
            groups.push(group.sort().join(','));
            group = [];
            document.getElementById('log').textContent = groups.join(' | ');
          }
        });
        </script>
        """;

    private static async Task<string> Text(PageSession session) => (await session.QueryAsync("#log")).Single().Text;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#set-the-selection-range", "4.10.6")]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#scheduling-selectionchange-event")]
    public async Task Selection_api_changes_fire_select_and_one_selectionchange_that_bubbles()
    {
        using var files = new Pages();
        var url = files.Write("api.html", """
            <input id=f value=hello>
            """ + Log + """
            <script>
            document.addEventListener('keydown', function (e) {
              if (e.key === 'F3') { f.setSelectionRange(1, 3); f.setSelectionRange(1, 3); f.selectionEnd = 4; }
              if (e.key === 'F4') { f.setSelectionRange(1, 4); }
              if (e.key === 'F5') { f.select(); }
              if (e.key === 'F6') { f.setRangeText('XY', 0, 1, 'select'); }
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        foreach (var key in new[] { "F3", "F4", "F5", "F6" })
        {
            await session.PressKeyAsync(key);
            await session.AdvanceAsync(clock, 10);
            await session.PressKeyAsync("F2");
        }

        (await Text(session)).Should().Be(
            "document,select,select,selectionchange |  | document,select,selectionchange | document,select,selectionchange");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/indices.html#event-select", "Events")]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#scheduling-selectionchange-event")]
    public async Task User_caret_moves_fire_selectionchange_and_user_selections_also_fire_select()
    {
        using var files = new Pages();
        var url = files.Write("user.html", "<textarea id=f>ab</textarea>" + Log);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#f");
        await session.AdvanceAsync(clock, 10);
        await session.PressKeyAsync("F2");

        await session.PressKeyAsync("ArrowLeft");
        await session.AdvanceAsync(clock, 10);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("ArrowLeft", shift: true);
        await session.AdvanceAsync(clock, 10);
        await session.PressKeyAsync("F2");
        await session.TypeTextAsync("x");
        await session.AdvanceAsync(clock, 10);
        await session.PressKeyAsync("F2");

        (await Text(session)).Should().Be(
            "document,selectionchange | document,selectionchange | document,select,selectionchange | document,selectionchange");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-select-" + Guid.NewGuid());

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
