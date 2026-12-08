// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;

namespace Starling.Engine.Tests;

/// <summary><c>field-sizing: content</c> sizes a text control to the text it shows, plus room for the
/// caret, in place of <c>size</c>, <c>cols</c> and <c>rows</c>.</summary>
[TestClass]
public sealed class FieldSizingTests
{
    [TestMethod]
    [DataRow("<input id=c value='a wide value' size=2>", "a wide value")]
    [DataRow("<input id=c placeholder='the hint' size=40>", "the hint")]
    [DataRow("<input id=c type=password value=abc>", "•••")]
    [DataRow("<input id=c style='display: block' value='block value'>", "block value")]
    [DataRow("<textarea id=c cols=2 rows=9>short\na longer line</textarea>", "a longer line")]
    [DataRow("<textarea id=c cols=40 placeholder='hint'></textarea>", "hint")]
    public async Task A_control_sized_to_its_content_is_as_wide_as_its_widest_line_and_the_caret(string control, string widest)
    {
        var results = await Measure(control, $"<span id=w style='white-space: pre'>{widest}</span>");
        results["width"].Should().BeApproximately(results["text"] + 1, 0.01);
    }

    [TestMethod]
    [DataRow("<textarea id=c rows=9>one\ntwo\nthree</textarea>", 3)]
    [DataRow("<textarea id=c rows=9></textarea>", 1)]
    [DataRow("<textarea id=c rows=1 placeholder='one&#10;two'></textarea>", 2)]
    [DataRow("<textarea id=c style='width: 45px' rows=1>one two three</textarea>", 3)]
    public async Task A_textarea_sized_to_its_content_is_as_tall_as_its_lines(string control, int lines)
    {
        var results = await Measure(control, "<span id=w>x</span>");
        results["height"].Should().Be(lines * 20);
    }

    [TestMethod]
    public async Task The_property_parses_and_computes()
    {
        var results = await Measure("<input id=c>", "<span id=w>x</span>",
            "out.supported = CSS.supports('field-sizing', 'content') && !CSS.supports('field-sizing', 'auto') ? 1 : 0;"
            + "out.fixed = getComputedStyle(document.body).fieldSizing === 'fixed' ? 1 : 0;");
        results["supported"].Should().Be(1);
        results["fixed"].Should().Be(1);
    }

    private static async Task<Dictionary<string, double>> Measure(string control, string reference, string extra = "")
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-field-sizing-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, $$"""
            <!doctype html><html><body>
            <style>
            body { margin: 0; font: 16px/20px sans-serif }
            input, textarea { field-sizing: content; padding: 0; border: 0; font: 16px/20px sans-serif; overflow-wrap: break-word }
            </style>
            {{control}}<br>{{reference}}<i id=out></i>
            <script>
            var out = {};
            var c = document.getElementById('c');
            out.width = c.getBoundingClientRect().width;
            out.height = c.getBoundingClientRect().height;
            out.text = document.getElementById('w').getBoundingClientRect().width;
            {{extra}}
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

        var json = (await session.QueryAsync("#out")).Single().Text;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, double>>(json)!;
    }
}
