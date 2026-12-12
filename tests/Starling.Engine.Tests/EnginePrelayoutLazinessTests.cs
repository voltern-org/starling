using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// The engine defers the pre-script ("prelayout_for_js") layout until a script
/// actually reads geometry / computed style. A page whose scripts never touch
/// layout — the common case for analytics beacons and feature detection — must
/// skip that full layout pass entirely, while pages that do read geometry must
/// still get correct numbers from a lazily-computed layout.
/// </summary>
[TestClass]
[DoNotParallelize] // The probe counts prelayout spans across the process.
public sealed class EnginePrelayoutLazinessTests
{
    [TestMethod]
    public async Task Prelayout_is_skipped_when_no_script_reads_geometry()
    {
        // The script mutates text but never calls getBoundingClientRect /
        // offsetWidth / getComputedStyle, so the pre-script layout should never
        // run. The final render layout still produces the correct output.
        var html = @"<!doctype html><html><body>
            <p id='out'>before</p>
            <script>document.getElementById('out').textContent = 'after';</script>
            </body></html>";

        var (outcome, probe) = await RenderAsync(html);

        probe.PrelayoutCount.Should().Be(0,
            "no script read geometry or computed style, so the pre-script layout must be skipped");
        outcome.DisplayText.Should().Contain("after",
            "the script still ran and its mutation is reflected in the final render");
    }

    [TestMethod]
    public async Task Prelayout_runs_when_a_script_reads_geometry()
    {
        // Reading getBoundingClientRect forces the lazy layout to materialize,
        // and it must report the styled box dimensions.
        var html = @"<!doctype html><html>
            <head><style>#probe{display:block;width:140px;height:60px;}</style></head>
            <body>
            <div id='probe'>probe</div>
            <p id='out'>?</p>
            <script>
                var r = document.getElementById('probe').getBoundingClientRect();
                document.getElementById('out').textContent = 'w=' + Math.round(r.width);
            </script>
            </body></html>";

        var (outcome, probe) = await RenderAsync(html);

        probe.PrelayoutCount.Should().BeGreaterThanOrEqualTo(1,
            "the geometry read must trigger a lazy pre-script layout");
        outcome.DisplayText.Should().Contain("w=140");
    }

    [TestMethod]
    [DataRow("x-a:defined + .k { width: 50px; }", "<x-a></x-a><div id=k class=k></div>", DisplayName = "sibling of the upgraded element")]
    [DataRow(".p:has(x-a:defined) .k { width: 50px; }", "<div class=p><div><x-a></x-a></div><div id=k class=k></div></div>", DisplayName = "descendant of a :has() anchor")]
    [DataRow("x-a:not(:defined) .k { width: 50px; }", "<x-a><div id=k class=k></div></x-a>", DisplayName = "descendant of the upgraded element")]
    public async Task Geometry_read_after_a_custom_element_upgrade_matches_defined_rules(string rule, string body)
    {
        var expected = rule.Contains(":not(", StringComparison.Ordinal) ? 10 : 50;
        var html = $$"""
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; } {{rule}}</style></head>
            <body>{{body}}<p id='out'>?</p>
            <script>
                var k = document.getElementById('k');
                var before = k.getBoundingClientRect().width;
                customElements.define('x-a', class extends HTMLElement {});
                document.getElementById('out').textContent = 'w=' + before + ',' + k.getBoundingClientRect().width;
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain($"w={60 - expected},{expected}");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-custom", "4.16.3")]
    [DataRow("x-s:state(on) + .k { width: 50px; }", "<x-s id=s></x-s><div id=k class=k></div>", DisplayName = "sibling of the element")]
    [DataRow(".p:has(x-s:state(on)) .k { width: 50px; }", "<div class=p><div><x-s id=s></x-s></div><div id=k class=k></div></div>", DisplayName = "descendant of a :has() anchor")]
    [DataRow("x-s:state(on) .k { width: 50px; }", "<x-s id=s><div id=k class=k></div></x-s>", DisplayName = "descendant of the element")]
    public async Task Geometry_read_after_a_custom_state_change_matches_state_rules(string rule, string body)
    {
        var html = $$"""
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; } {{rule}}</style></head>
            <body>{{body}}<p id='out'>?</p>
            <script>
                customElements.define('x-s', class extends HTMLElement { constructor() { super(); this.i = this.attachInternals(); } });
                var s = document.getElementById('s');
                var k = document.getElementById('k');
                var widths = [k.getBoundingClientRect().width];
                s.i.states.add('on');
                widths.push(k.getBoundingClientRect().width);
                s.i.states.delete('on');
                widths.push(k.getBoundingClientRect().width);
                document.getElementById('out').textContent = 'w=' + widths.join(',');
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain("w=10,50,10");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-invalid", "4.16.3")]
    [DataRow("#i:invalid ~ .k { width: 50px; }", "i.value = '';", "i.value = 'x';", DisplayName = "value of the control")]
    [DataRow("form:invalid .k { width: 50px; }", "i.value = '';", "i.value = 'x';", DisplayName = "value of a control in the form")]
    [DataRow("form:invalid .k { width: 50px; }", "i.setAttribute('pattern', 'y');", "i.removeAttribute('pattern');", DisplayName = "pattern attribute of a control in the form")]
    [DataRow("form:invalid .k { width: 50px; }", "i.remove(); i.value = ''; f.prepend(i);", "i.value = 'x';", DisplayName = "insertion of a control into the form")]
    [DataRow("#i:invalid ~ .k { width: 50px; }", "i.setCustomValidity('bad');", "i.setCustomValidity('');", DisplayName = "custom validity")]
    public async Task Geometry_read_after_a_validity_change_matches_invalid_rules(string rule, string toInvalid, string toValid)
    {
        var html = $$"""
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; } {{rule}}</style></head>
            <body><form id=f><input id=i required value=x><div id=k class=k></div></form><p id='out'>?</p>
            <script>
                var f = document.getElementById('f');
                var i = document.getElementById('i');
                var k = document.getElementById('k');
                var widths = [k.getBoundingClientRect().width];
                {{toInvalid}}
                widths.push(k.getBoundingClientRect().width);
                {{toValid}}
                widths.push(k.getBoundingClientRect().width);
                document.getElementById('out').textContent = 'w=' + widths.join(',');
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain("w=10,50,10");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-popover-open", "4.16.3")]
    public async Task Geometry_read_after_showing_a_popover_matches_popover_open_rules()
    {
        var html = """
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; } #p:popover-open ~ .k { width: 50px; }</style></head>
            <body><div id=p popover>p</div><div id=k class=k></div><p id='out'>?</p>
            <script>
                var p = document.getElementById('p');
                var k = document.getElementById('k');
                var widths = [k.getBoundingClientRect().width, p.getBoundingClientRect().width > 0];
                p.showPopover();
                widths.push(k.getBoundingClientRect().width, p.getBoundingClientRect().width > 0);
                p.hidePopover();
                widths.push(k.getBoundingClientRect().width);
                document.getElementById('out').textContent = 'w=' + widths.join(',');
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain("w=10,false,50,true,10");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-modal", "4.16.3")]
    public async Task Geometry_read_after_showModal_matches_modal_rules()
    {
        var html = """
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; } #d:modal ~ .k { width: 50px; }</style></head>
            <body><dialog id=d>d</dialog><div id=k class=k></div><p id='out'>?</p>
            <script>
                var d = document.getElementById('d');
                var k = document.getElementById('k');
                var widths = [k.getBoundingClientRect().width];
                d.show();
                widths.push(k.getBoundingClientRect().width);
                d.close();
                d.showModal();
                widths.push(k.getBoundingClientRect().width);
                d.close();
                widths.push(k.getBoundingClientRect().width);
                document.getElementById('out').textContent = 'w=' + widths.join(',');
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain("w=10,10,50,10");
    }

    [TestMethod]
    [DataRow("", "var s = document.createElement('style'); s.textContent = '.k { width: 50px; }'; document.head.appendChild(s);", 50, DisplayName = "style element inserted")]
    [DataRow("", "document.styleSheets[0].insertRule('.k { width: 50px; }', 1);", 50, DisplayName = "rule inserted")]
    [DataRow("<style id=extra>.k { width: 50px; }</style>", "document.getElementById('extra').remove();", 10, DisplayName = "style element removed")]
    [DataRow("<style id=extra>.k { width: 50px; }</style>", "document.getElementById('extra').textContent = '.k { width: 30px; }';", 30, DisplayName = "style text replaced")]
    [DataRow("<style id=extra>.k { width: 50px; }</style>", "document.styleSheets[1].disabled = true;", 10, DisplayName = "sheet disabled")]
    [DataRow("", "document.getElementById('host').attachShadow({ mode: 'open' });", 0, DisplayName = "shadow root attached to the parent")]
    public async Task Geometry_read_after_a_sheet_change_matches_the_new_rules(string head, string change, int expected)
    {
        var html = $$"""
            <!doctype html><html>
            <head><style>.k { display: block; width: 10px; height: 1px; }</style>{{head}}</head>
            <body><div id=host><div id=k class=k></div></div><p id='out'>?</p>
            <script>
                var k = document.getElementById('k');
                var before = k.getBoundingClientRect().width;
                {{change}}
                document.getElementById('out').textContent = 'w=' + before + ',' + k.getBoundingClientRect().width;
            </script>
            </body></html>
            """;

        var (outcome, _) = await RenderAsync(html);

        outcome.DisplayText.Should().Contain($",{expected}");
    }

    private static async Task<(RenderOutcome Outcome, PrelayoutProbe Probe)> RenderAsync(string html)
    {
        var tempHtml = Path.Combine(Path.GetTempPath(), $"starling-prelayout-{Guid.NewGuid():N}.html");
        var tempPng = Path.Combine(Path.GetTempPath(), $"starling-prelayout-{Guid.NewGuid():N}.png");
        await File.WriteAllTextAsync(tempHtml, html, CancellationToken.None);
        using var probe = new PrelayoutProbe();
        try
        {
            var engine = new StarlingEngine(loggerFactory: NullLoggerFactory.Instance);
            var url = new Uri(tempHtml).AbsoluteUri;
            var result = await engine.RenderAsync(
                url, new RenderOptions(new ViewportSize(800, 600), 16f), tempPng, CancellationToken.None);
            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            return (result.Value, probe);
        }
        finally
        {
            TryDelete(tempHtml);
            TryDelete(tempPng);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { /* best-effort */ }
    }

    /// <summary>Counts how many times the engine opened a "prelayout_for_js" span.</summary>
    private sealed class PrelayoutProbe : IDisposable
    {
        private int _prelayoutCount;
        private readonly ActivityListener _al;

        public PrelayoutProbe()
        {
            _al = new ActivityListener
            {
                ShouldListenTo = src => src.Name == StarlingTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = a =>
                {
                    if (a.OperationName == "engine.prelayout_for_js")
                    {
                        Interlocked.Increment(ref _prelayoutCount);
                    }
                },
            };
            ActivitySource.AddActivityListener(_al);
        }

        public int PrelayoutCount => Volatile.Read(ref _prelayoutCount);

        public void Dispose() => _al.Dispose();
    }
}
