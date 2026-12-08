// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Input-method compositions through <see cref="PageSession"/>, in text controls and
/// editing hosts.</summary>
[TestClass]
public sealed class CompositionSessionTests
{
    private const string Log = """
        <p id=log></p>
        <script>
        var log = [];
        ['keydown', 'keyup', 'beforeinput', 'input', 'compositionstart', 'compositionupdate', 'compositionend'].forEach(function (type) {
          document.addEventListener(type, function (e) {
            var entry = type;
            if (e.key !== undefined) { entry += ':' + e.key + ':' + e.keyCode + ':' + e.isComposing; }
            else if (e.inputType !== undefined) { entry += ':' + e.inputType + ':' + e.data + ':' + e.isComposing + ':' + e.cancelable; }
            else { entry += ':' + e.data; }
            log.push(entry);
            document.getElementById('log').textContent = log.join(' ');
          });
        });
        </script>
        """;

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#events-composition-key-events", "4.7.5")]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task A_composition_in_a_text_input_fires_events_in_order()
    {
        await using var session = await Open("<input id=field value=ab>");
        await session.FocusAsync("#field");

        await session.UpdateCompositionAsync("k");
        await session.UpdateCompositionAsync("か");
        await session.CommitCompositionAsync("課");

        (await session.QueryAsync("#field")).Single().Value.Should().Be("ab課");
        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "keydown:Process:229:false compositionstart: compositionupdate:k",
            "beforeinput:insertCompositionText:k:true:false input:insertCompositionText:k:true:false keyup:Process:229:true",
            "keydown:Process:229:true compositionupdate:か",
            "beforeinput:insertCompositionText:か:true:false input:insertCompositionText:か:true:false keyup:Process:229:true",
            "keydown:Process:229:true compositionupdate:課",
            "beforeinput:insertCompositionText:課:true:false input:insertCompositionText:課:true:false compositionend:課",
            "keyup:Process:229:false"));
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#events-compositionevents", "4.7")]
    public async Task A_composition_in_an_editing_host_replaces_its_own_text()
    {
        await using var session = await Open("<div id=host contenteditable>ab</div>");
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");

        await session.UpdateCompositionAsync("n");
        await session.UpdateCompositionAsync("ni");
        await session.CommitCompositionAsync("に");
        await session.TypeTextAsync("c");

        (await session.QueryAsync("#host")).Single().Html.Should().Be("<div id=\"host\" contenteditable=\"\">abにc</div>");
        (await session.QueryAsync("#log")).Single().Text.Should().Contain(
            "compositionupdate:に beforeinput:insertCompositionText:に:true:false input:insertCompositionText:に:true:false compositionend:に");
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#events-compositionevents", "4.7")]
    public async Task A_cancelled_composition_removes_the_composed_text()
    {
        await using var session = await Open("<div id=host contenteditable>ab</div>");
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");
        await session.UpdateCompositionAsync("xy");

        await session.CancelCompositionAsync();

        (await session.QueryAsync("#host")).Single().Html.Should().Be("<div id=\"host\" contenteditable=\"\">ab</div>");
        (await session.QueryAsync("#log")).Single().Text.Should().EndWith(
            "compositionupdate: beforeinput:insertCompositionText::true:false input:insertCompositionText::true:false compositionend:");
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#events-compositionevents", "4.7")]
    public async Task Commit_without_a_composition_throws()
    {
        await using var session = await Open("<input id=field>");
        await session.FocusAsync("#field");

        var commit = () => session.CommitCompositionAsync("x");

        await commit.Should().ThrowAsync<InvalidOperationException>();
    }

    [SpecFact]
    [Spec("execcommand", "https://w3c.github.io/editing/docs/execCommand/#the-undo-command", "9")]
    public async Task Undo_removes_a_committed_composition_in_one_step()
    {
        await using var session = await Open("<div id=host contenteditable>ab</div>");
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");
        await session.UpdateCompositionAsync("c");
        await session.UpdateCompositionAsync("cd");
        await session.CommitCompositionAsync("cde");

        await session.PressKeyAsync("z", ctrl: true);

        (await session.QueryAsync("#host")).Single().Html.Should().Be("<div id=\"host\" contenteditable=\"\">ab</div>");
    }

    private static async Task<PageSession> Open(string body)
    {
        var directory = Path.Combine(Path.GetTempPath(), "starling-composition-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "page.html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + body + Log + "</body></html>");
        var session = new PageSession();
        (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        return session;
    }
}
