// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Script geometry reads see top-layer elements where a frame lays them out, whatever layout the
/// script read before the top layer changed.</summary>
[TestClass]
public sealed class TopLayerScriptLayoutTests
{
    [SpecFact]
    [Spec("css-position-4", "https://drafts.csswg.org/css-position-4/#top-layer", "3")]
    [DataRow("d.showModal()")]
    [DataRow("p.showPopover()")]
    [DataRow("d.showModal(); d.querySelector('span').textContent = 'longer text inside'")]
    [DataRow("d.showModal(); document.body.className = 'wide'")]
    public async Task A_geometry_read_after_a_top_layer_change_matches_a_read_without_an_earlier_layout(string change)
    {
        var warm = await Read("document.body.offsetWidth; " + change);
        var cold = await Read(change);

        warm.Should().Be(cold);
    }

    private static async Task<string> Read(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-top-layer-script-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, $$"""
            <!doctype html><style>body { margin: 0; font: 16px/20px sans-serif } .wide { padding-left: 40px }</style>
            <p>behind</p><div><dialog id=d><span>in</span></dialog><div id=p popover>pop</div></div><i id=out></i>
            <script>
            var d = document.getElementById('d'), p = document.getElementById('p');
            {{script}};
            function rect(e) { var r = e.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(' '); }
            document.getElementById('out').textContent = rect(d) + ' | ' + rect(p) + ' | ' + rect(d.querySelector('span'));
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

        return (await session.QueryAsync("#out")).Single().Text;
    }
}
