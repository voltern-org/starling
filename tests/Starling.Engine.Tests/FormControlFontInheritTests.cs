// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;
using AwesomeAssertions;

namespace Starling.Engine.Tests;

/// <summary>An author <c>font: inherit</c>, the declaration in most CSS resets, replaces the user-agent
/// font of every form control: its computed font and the width of its text follow the parent.</summary>
[TestClass]
public sealed class FormControlFontInheritTests
{
    [TestMethod]
    [DataRow("input, textarea, button, select { font: inherit }")]
    [DataRow("input, textarea, button, select { font-family: inherit; font-size: inherit; font-weight: inherit; font-style: inherit; line-height: inherit }")]
    public async Task A_control_with_inherited_font_computes_and_renders_its_parents_font(string reset)
    {
        var results = await Measure($$"""
            <style>
            body { margin: 0 }
            #p { font: italic 700 22px/31px serif }
            {{reset}}
            input, textarea, button, select { padding: 0; border: 0 }
            input { field-sizing: content }
            </style>
            <div id=p>
            <span class=t>Hello wide</span><br>
            <input class=c value='Hello wide'><br>
            <textarea class=c rows=1>Hello wide</textarea><br>
            <button class=c>Hello wide</button><br>
            <select class=c><option>Hello wide</option></select>
            </div>
            """);

        var expected = results["span"];
        foreach (var control in new[] { "input", "textarea", "button", "select" })
        {
            var actual = results[control];
            actual.Family.Should().Be(expected.Family, control);
            actual.Size.Should().Be(expected.Size, control);
            actual.Weight.Should().Be(expected.Weight, control);
            actual.Style.Should().Be(expected.Style, control);
            actual.LineHeight.Should().Be(expected.LineHeight, control);
        }

        results["input"].Width.Should().BeApproximately(expected.Width + 1, 0.01, "the input is as wide as its text and the caret");
        results["button"].Width.Should().BeApproximately(expected.Width, 0.01, "the button is as wide as its label");
        results["textarea"].Height.Should().Be(31, "the textarea is one line of the parent's line height");
    }

    [TestMethod]
    [DataRow("font-family: inherit", "Family")]
    [DataRow("font-size: inherit", "Size")]
    public async Task One_inherited_font_longhand_follows_the_parent(string declaration, string property)
    {
        var results = await Measure($$"""
            <style>#p { font: italic 700 22px/31px serif } input, textarea, button, select { {{declaration}} }</style>
            <div id=p><span class=t>x</span><input class=c><textarea class=c></textarea><button class=c>x</button><select class=c></select></div>
            """);

        foreach (var control in new[] { "input", "textarea", "button", "select" })
        {
            var actual = results[control];
            (property == "Family" ? actual.Family : actual.Size).Should().Be(
                property == "Family" ? results["span"].Family : results["span"].Size, control);
        }
    }

    private sealed record Font(string Family, string Size, string Weight, string Style, string LineHeight, double Width, double Height);

    private static async Task<Dictionary<string, Font>> Measure(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-control-font-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + body + """
            <i id=out></i>
            <script>
            var out = {};
            for (var el of document.querySelectorAll('.t, .c')) {
              var s = getComputedStyle(el);
              var r = el.getBoundingClientRect();
              out[el.className === 't' ? 'span' : el.localName] = { Family: s.fontFamily, Size: s.fontSize, Weight: s.fontWeight,
                Style: s.fontStyle, LineHeight: s.lineHeight, Width: r.width, Height: r.height };
            }
            document.getElementById('out').textContent = JSON.stringify(out);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(400, 300), 16));
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        return JsonSerializer.Deserialize<Dictionary<string, Font>>((await session.QueryAsync("#out")).Single().Text)!;
    }
}
