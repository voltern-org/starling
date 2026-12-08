// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary><c>execCommand</c> and the undo keys in a focused text control.</summary>
[TestClass]
public sealed class TextControlCommandSessionTests
{
    // Logs input events as type:inputType:data, and each command's result with the value and selection after it.
    private const string Log = """
        <p id=log></p>
        <script>
        var log = [];
        function note(text) { log.push(text); document.getElementById('log').textContent = log.join(' | '); }
        ['beforeinput', 'input'].forEach(function (type) {
          document.addEventListener(type, function (e) { note(type + ':' + e.inputType + ':' + e.data); });
        });
        function run(command, value) {
          var field = document.getElementById('field');
          var result = document.execCommand(command, false, value);
          note(command + '=' + result + ' "' + field.value + '" ' + field.selectionStart + '-' + field.selectionEnd);
        }
        </script>
        """;

    [SpecFact]
    [Spec("execcommand", "https://w3c.github.io/editing/docs/execCommand/#methods-to-query-and-execute-commands", "4")]
    public async Task ExecCommand_edits_the_value_and_selection_of_the_focused_text_control_with_a_shared_history()
    {
        var log = await Run("<input id=field value=ab>" + Log + """
            <script>
            var field = document.getElementById('field');
            field.focus();
            field.setSelectionRange(2, 2);
            run('insertText', 'cd');
            run('delete');
            run('selectAll');
            run('forwardDelete');
            run('undo');
            run('undo');
            run('redo');
            </script>
            """, session => Task.CompletedTask);

        log.Should().Be(string.Join(" | ",
            "input:insertText:cd", "insertText=true \"abcd\" 4-4",
            "input:deleteContentBackward:null", "delete=true \"abc\" 3-3",
            "selectAll=true \"abc\" 0-3",
            "input:deleteContentForward:null", "forwardDelete=true \"\" 0-0",
            "input:historyUndo:null", "undo=true \"abc\" 0-3",
            "input:historyUndo:null", "undo=true \"abcd\" 4-4",
            "input:historyRedo:null", "redo=true \"abc\" 3-3") + " => abc");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Control_Z_undoes_typing_in_a_text_control_and_Control_Shift_Z_redoes_it()
    {
        var log = await Run("<input id=field>" + Log, async session =>
        {
            await session.ClickAsync("#field");
            await session.TypeTextAsync("ab");
            await session.PressKeyAsync("z", ctrl: true);
            await session.PressKeyAsync("Z", shift: true, ctrl: true);
        });

        log.Should().EndWith(string.Join(" | ",
            "input:insertText:b", "beforeinput:historyUndo:null", "input:historyUndo:null",
            "beforeinput:historyRedo:null", "input:historyRedo:null") + " => ab");
        log.Should().Contain("insertText:a | input:insertText:a | beforeinput:insertText:b");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task A_committed_composition_in_a_text_control_is_one_undo_step()
    {
        var log = await Run("<input id=field>" + Log, async session =>
        {
            await session.ClickAsync("#field");
            await session.TypeTextAsync("a");
            await session.StartCompositionAsync();
            await session.UpdateCompositionAsync("k");
            await session.UpdateCompositionAsync("ka");
            await session.CommitCompositionAsync("\u304b");
            await session.PressKeyAsync("z", ctrl: true);
        });

        log.Should().EndWith("beforeinput:historyUndo:null | input:historyUndo:null => a");
    }

    [SpecFact]
    [Spec("uax29", "https://www.unicode.org/reports/tr29/#Grapheme_Cluster_Boundaries", "3")]
    public async Task Character_deletion_and_caret_moves_in_a_text_control_take_whole_grapheme_clusters()
    {
        var log = await Run("<input id=field>" + Log + """
            <script>
            var field = document.getElementById('field');
            field.value = 'a\u0915\u094D\u0937\uD83D\uDC69\u200D\uD83D\uDC67\uD83C\uDDEF\uD83C\uDDF5';
            field.focus();
            field.setSelectionRange(field.value.length, field.value.length);
            run('delete');
            run('delete');
            field.setSelectionRange(1, 1);
            run('forwardDelete');
            </script>
            """, session => Task.CompletedTask);

        log.Should().Contain("delete=true \"a\u0915\u094D\u0937\uD83D\uDC69\u200D\uD83D\uDC67\" 9-9");
        log.Should().Contain("delete=true \"a\u0915\u094D\u0937\" 4-4");
        log.Should().EndWith("forwardDelete=true \"a\" 1-1 => a");
    }

    private static async Task<string> Run(string body, Func<PageSession, Task> steps)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-control-command-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + body + "</body></html>");
        try
        {
            await using var session = new PageSession();
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
            await steps(session);
            return (await session.QueryAsync("#log")).Single().Text + " => " + (await session.QueryAsync("#field")).Single().Value;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
