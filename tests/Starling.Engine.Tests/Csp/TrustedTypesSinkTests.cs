// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests.Csp;

/// <summary>With <c>require-trusted-types-for 'script'</c>, an injection sink
/// refuses a plain string unless the default policy converts it.</summary>
[TestClass]
public sealed class TrustedTypesSinkTests
{
    private const string Spec = "trusted-types";
    private const string CompliantUrl = "https://w3c.github.io/trusted-types/dist/spec/#get-trusted-type-compliant-string-algorithm";
    private const string CompliantSection = "4.1.3 Get Trusted Type compliant string";
    private const string AttributeUrl = "https://w3c.github.io/trusted-types/dist/spec/#get-trusted-types-compliant-attribute-value";
    private const string AttributeSection = "4.1.6 Get Trusted Types-compliant attribute value";
    private const string Require = "require-trusted-types-for 'script'";

    private static readonly RenderOptions Options = new(new ViewportSize(800, 600), 16f);

    // Each row assigns markup with an element of id x to one sink, then says
    // whether that element reached the tree or fragment the sink writes to.
    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    [DataRow("Element innerHTML", "host.innerHTML = '<b id=x></b>'", "document.getElementById('x') !== null")]
    [DataRow("Element outerHTML", "child.outerHTML = '<b id=x></b>'", "document.getElementById('x') !== null")]
    [DataRow("Element insertAdjacentHTML", "host.insertAdjacentHTML('beforeend', '<b id=x></b>')", "document.getElementById('x') !== null")]
    [DataRow("Element setHTMLUnsafe", "host.setHTMLUnsafe('<b id=x></b>')", "document.getElementById('x') !== null")]
    [DataRow("ShadowRoot innerHTML", "shadow.innerHTML = '<b id=x></b>'", "shadow.getElementById('x') !== null")]
    [DataRow("ShadowRoot setHTMLUnsafe", "shadow.setHTMLUnsafe('<b id=x></b>')", "shadow.getElementById('x') !== null")]
    [DataRow("Range createContextualFragment", "window.made = range.createContextualFragment('<b id=x></b>')", "!!window.made && window.made.querySelector('#x') !== null")]
    public async Task A_markup_sink_refuses_a_plain_string(string sink, string assign, string inserted)
    {
        var body = await RunAsync(Require, Probe(assign, inserted));

        body.Should().Equal(("out", "TypeError|false"), ("sample", sink + "|<b id=x></b>"));
    }

    [SpecFact]
    [Spec(Spec, AttributeUrl, AttributeSection)]
    [DataRow("Element onclick", "host.setAttribute('onclick', 'document.body.dataset.ran = 1'); host.click()", "host.getAttribute('onclick') !== '' || !!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("HTMLIFrameElement srcdoc", "frame.setAttribute('SRCDOC', '<b>x</b>')", "frame.hasAttribute('srcdoc')", "<b>x</b>")]
    [DataRow("HTMLScriptElement src", "script.setAttribute('src', 'data:,1')", "script.hasAttribute('src')", "data:,1")]
    [DataRow("SVGScriptElement href", "svgScript.setAttribute('href', 'data:,1')", "svgScript.hasAttribute('href')", "data:,1")]
    [DataRow("SVGScriptElement href", "svgScript.setAttributeNS('http://www.w3.org/1999/xlink', 'xlink:href', 'data:,1')", "svgScript.hasAttribute('xlink:href')", "data:,1")]
    [DataRow("Element onclick", "host.setAttributeNS(null, 'onclick', 'document.body.dataset.ran = 1'); host.click()", "host.getAttribute('onclick') !== '' || !!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    public async Task An_attribute_sink_refuses_a_plain_string(string sink, string assign, string inserted, string value)
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline'", Probe(assign, inserted));

        body.Should().Equal(("out", "TypeError|false"), ("sample", sink + "|" + value));
    }

    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    [DataRow("Document write", "document.write('<b id=x></b>')", "document.getElementById('x') !== null", "<b id=x></b>")]
    [DataRow("Document writeln", "document.writeln('<b id=x>', '</b>')", "document.getElementById('x') !== null", "<b id=x></b>")]
    [DataRow("DOMParser parseFromString", "window.made = new DOMParser().parseFromString('<b id=x></b>', 'text/html')", "!!window.made && window.made.getElementById('x') !== null", "<b id=x></b>")]
    [DataRow("Document parseHTMLUnsafe", "window.made = Document.parseHTMLUnsafe('<b id=x></b>')", "!!window.made && window.made.getElementById('x') !== null", "<b id=x></b>")]
    [DataRow("HTMLIFrameElement srcdoc", "frame.srcdoc = '<b>x</b>'", "frame.hasAttribute('srcdoc')", "<b>x</b>")]
    [DataRow("HTMLScriptElement src", "script.src = 'data:,1'", "script.hasAttribute('src')", "data:,1")]
    [DataRow("HTMLScriptElement text", "script.text = 'document.body.dataset.ran = 1'; document.body.appendChild(script)", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("HTMLScriptElement textContent", "script.textContent = 'document.body.dataset.ran = 1'; document.body.appendChild(script)", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("HTMLScriptElement innerText", "script.innerText = 'document.body.dataset.ran = 1'; document.body.appendChild(script)", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("SVGScriptElement href", "svgScript.href.baseVal = 'data:,1'", "svgScript.hasAttribute('href')", "data:,1")]
    [DataRow("Element onclick", "host.getAttributeNode('onclick').value = 'document.body.dataset.ran = 1'; host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "host.getAttributeNode('onclick').nodeValue = 'document.body.dataset.ran = 1'; host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "host.getAttributeNode('onclick').textContent = 'document.body.dataset.ran = 1'; host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "var a = document.createAttribute('onclick'); a.value = 'document.body.dataset.ran = 1'; host.setAttributeNode(a); host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "var a = document.createAttribute('onclick'); a.value = 'document.body.dataset.ran = 1'; host.attributes.setNamedItem(a); host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "var a = document.createAttributeNS(null, 'onclick'); a.value = 'document.body.dataset.ran = 1'; host.setAttributeNodeNS(a); host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Element onclick", "var a = document.createAttributeNS(null, 'onclick'); a.value = 'document.body.dataset.ran = 1'; host.attributes.setNamedItemNS(a); host.click()", "!!document.body.dataset.ran", "document.body.dataset.ran = 1")]
    [DataRow("Worker constructor", "window.made = new Worker('data:text/javascript,1')", "!!window.made", "data:text/javascript,1")]
    [DataRow("Document execCommand", "host.contentEditable = 'true'; host.focus(); document.execCommand('insertHTML', false, '<b id=x></b>')", "document.getElementById('x') !== null", "<b id=x></b>")]
    [DataRow("Document execCommand", "host.contentEditable = 'plaintext-only'; host.focus(); document.execCommand('InsertHTML', false, '<b id=x>y</b>')", "host.textContent.indexOf('y') >= 0", "<b id=x>y</b>")]
    public async Task A_hand_bound_sink_refuses_a_plain_string(string sink, string assign, string inserted, string value)
    {
        var body = await RunAsync(Require, Probe(assign, inserted));

        body.Should().Equal(("out", "TypeError|false"), ("sample", sink + "|" + value));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#prepare-script-text", "4.5.1 Prepare the script text")]
    public async Task A_script_whose_text_came_from_a_text_node_does_not_run()
    {
        var body = await RunAsync(Require, Probe(
            "var s = document.createElement('script'); s.appendChild(document.createTextNode('document.body.dataset.ran = 1')); document.body.appendChild(s)",
            "!!document.body.dataset.ran"));

        body.Should().Equal(("out", "ok|false"), ("sample", "HTMLScriptElement text|document.body.dataset.ran = 1"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#prepare-script-text", "4.5.1 Prepare the script text")]
    public async Task A_script_runs_text_that_passed_the_check_or_that_the_default_policy_rewrote()
    {
        var body = await RunAsync(Require, """
            <script>
            var p = trustedTypes.createPolicy('p', { createScript: function (s) { return s; } });
            var checked = document.createElement('script');
            checked.text = p.createScript('document.body.dataset.checked = 1');
            document.body.appendChild(checked);
            trustedTypes.createPolicy('default', { createScript: function (s, type, sink) { return s.replace('evil', 'rewritten') + '; document.body.dataset.sink = ' + JSON.stringify(sink); } });
            var added = document.createElement('script');
            added.appendChild(document.createTextNode('document.body.dataset.evil = 1'));
            document.body.appendChild(added);
            </script>
            """);

        body.Should().Equal(("checked", "1"), ("rewritten", "1"), ("sink", "HTMLScriptElement text"));
    }

    [SpecFact]
    [Spec(Spec, AttributeUrl, AttributeSection)]
    public async Task An_attribute_sink_takes_its_own_trusted_type_and_other_attributes_take_strings()
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline'", """
            <div id=host></div>
            <script>
            var p = trustedTypes.createPolicy('p', { createHTML: function (s) { return s; }, createScript: function (s) { return s; } });
            var host = document.getElementById('host');
            function attempt(f) { try { f(); return 'ok'; } catch (e) { return e.name; } }
            document.body.dataset.out = [
                attempt(function () { host.setAttribute('onclick', p.createScript('document.body.dataset.ran = 1')); host.click(); }),
                attempt(function () { host.setAttribute('onmouseover', p.createHTML('1')); }),
                attempt(function () { host.setAttribute('title', '<b>'); }),
                attempt(function () { host.setAttribute('data-x', p.createHTML('<i>')); }),
                host.getAttribute('title'), host.getAttribute('data-x'), host.hasAttribute('onmouseover')].join('|');
            </script>
            """);

        body.Should().Equal(("out", "ok|TypeError|ok|ok|<b>|<i>|false"), ("ran", "1"));
    }

    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    public async Task A_markup_sink_takes_the_string_when_no_policy_requires_trusted_types()
    {
        var body = await RunAsync("script-src 'unsafe-inline'", Probe("host.innerHTML = '<b id=x></b>'", "document.getElementById('x') !== null"));

        body.Should().Equal(("out", "ok|true"));
    }

    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    public async Task A_markup_sink_takes_a_TrustedHTML_value()
    {
        var body = await RunAsync(Require, Probe(
            "host.innerHTML = trustedTypes.createPolicy('p', { createHTML: function (s) { return s; } }).createHTML('<b id=x></b>')",
            "document.getElementById('x') !== null"));

        body.Should().Equal(("out", "ok|true"));
    }

    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#execCommand", "6.10.1")]
    public async Task ExecCommand_insertHTML_takes_a_TrustedHTML_value_and_other_commands_take_strings()
    {
        var body = await RunAsync(Require, Probe(
            "var html = trustedTypes.createPolicy('p', { createHTML: function (s) { return s; } }).createHTML('<b id=x></b>'); html.toString = function () { return 'x'; }; host.contentEditable = 'true'; host.focus(); document.execCommand('insertHTML', false, html); document.execCommand('insertText', false, '<i>')",
            "document.getElementById('x') !== null && host.textContent === '<i>'"));

        body.Should().Equal(("out", "ok|true"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#process-value-with-a-default-policy-algorithm", "4.1.4 Process value with a default policy")]
    public async Task The_default_policy_converts_a_plain_string_and_null_refuses_it()
    {
        var body = await RunAsync(Require, """
            <div id=host></div>
            <script>
            var seen = [];
            trustedTypes.createPolicy('default', { createHTML: function (s, type, sink) {
                seen.push(type + '/' + sink);
                return s.indexOf('bad') >= 0 ? null : s.replace('<i>', '<em>');
            } });
            var host = document.getElementById('host');
            host.innerHTML = '<i>a</i>';
            var refused;
            try { host.innerHTML = 'bad'; refused = 'no'; } catch (e) { refused = e.name; }
            document.body.dataset.out = [host.innerHTML, refused, seen.join(',')].join('|');
            </script>
            """);

        body.Should().Equal(("out", "<em>a</em>|TypeError|TrustedHTML/Element innerHTML,TrustedHTML/Element innerHTML"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#process-value-with-a-default-policy-algorithm", "4.1.4 Process value with a default policy")]
    public async Task A_default_policy_without_the_callback_refuses_and_a_throwing_one_propagates()
    {
        var body = await RunAsync(Require, """
            <div id=host></div>
            <script>
            trustedTypes.createPolicy('default', { createScript: function (s) { return s; } });
            var host = document.getElementById('host');
            function attempt(f) { try { f(); return 'ok'; } catch (e) { return e.name; } }
            document.body.dataset.out = [attempt(function () { host.innerHTML = '<b></b>'; }), host.childNodes.length].join('|');
            </script>
            """);

        body.Should().Equal(("out", "TypeError|0"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#process-value-with-a-default-policy-algorithm", "4.1.4 Process value with a default policy")]
    public async Task An_exception_from_the_default_policy_reaches_the_caller()
    {
        var body = await RunAsync(Require, """
            <div id=host></div>
            <script>
            trustedTypes.createPolicy('default', { createHTML: function () { throw new RangeError('no'); } });
            var host = document.getElementById('host');
            var out;
            try { host.innerHTML = '<b></b>'; out = 'ok'; } catch (e) { out = e.name; }
            document.body.dataset.out = out + '|' + host.childNodes.length;
            </script>
            """);

        body.Should().Equal(("out", "RangeError|0"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#process-value-with-a-default-policy-algorithm", "4.1.4 Process value with a default policy")]
    public async Task A_default_policy_that_writes_to_a_sink_gets_a_catchable_error()
    {
        var body = await RunAsync(Require, """
            <div id=host></div>
            <script>
            var host = document.getElementById('host');
            var inner = 'none';
            trustedTypes.createPolicy('default', { createHTML: function (s) {
                try { host.innerHTML = s; inner = 'ok'; } catch (e) { inner = e.name; }
                return s;
            } });
            host.innerHTML = '<b>x</b>';
            document.body.dataset.out = [inner, host.innerHTML].join('|');
            </script>
            """);

        body.Should().Equal(("out", "TypeError|<b>x</b>"));
    }

    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#should-block-sink-type-mismatch", "4.2.5 Should sink type mismatch violation be blocked by Content Security Policy?")]
    public async Task A_refused_sink_reports_a_violation_with_a_short_sample()
    {
        var body = await RunAsync(Require, """
            <div id=host></div>
            <script>
            document.addEventListener('securitypolicyviolation', function (e) {
                document.body.dataset.seen = [e.effectiveDirective, e.violatedDirective, e.blockedURI, e.sample, e.disposition].join('|');
            });
            try { document.getElementById('host').innerHTML = '0123456789012345678901234567890123456789TAIL'; } catch (e) {}
            </script>
            """);

        body.Should().Equal(("seen", "require-trusted-types-for|require-trusted-types-for|trusted-types-sink|Element innerHTML|0123456789012345678901234567890123456789|enforce"));
    }

    [SpecFact]
    [Spec(Spec, CompliantUrl, CompliantSection)]
    public async Task A_report_only_policy_reports_and_lets_the_string_through()
    {
        await using var server = CspTestServer.Start();
        server.Page("/", """
            <!doctype html><head></head><body><div id=host></div>
            <script>
            document.addEventListener('securitypolicyviolation', function (e) {
                document.body.dataset.seen = [e.effectiveDirective, e.disposition].join('|');
            });
            document.getElementById('host').innerHTML = '<b id=x></b>';
            document.body.dataset.out = String(document.getElementById('x') !== null);
            </script>
            """,
            ("Content-Security-Policy-Report-Only", Require));

        var body = await LoadAsync(server);

        body.Should().Equal(("out", "true"), ("seen", "require-trusted-types-for|report"));
    }

    private const string EvalUrl = "https://w3c.github.io/webappsec-csp/#can-compile-strings";
    private const string EvalSection = "4.4.1 EnsureCSPDoesNotBlockStringCompilation";

    [SpecFact]
    [Spec("csp", EvalUrl, EvalSection)]
    [DataRow("eval('1')", "eval|1")]
    [DataRow("(0, eval)('1')", "eval|1")]
    [DataRow("new Function('a', 'return a')", "Function|(a\n) {\nreturn a\n}")]
    [DataRow("new (Object.getPrototypeOf(async function () {}).constructor)('return 1')", "Function|(\n) {\nreturn 1\n}")]
    public async Task String_compilation_refuses_a_plain_string(string compile, string sample)
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline' 'unsafe-eval'", Probe(compile, "true"));

        body.Should().Equal(("out", "EvalError|true"), ("sample", sample));
    }

    [SpecFact]
    [Spec("csp", EvalUrl, EvalSection)]
    public async Task String_compilation_takes_TrustedScript_arguments_and_a_default_policy_that_keeps_the_string()
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline' 'unsafe-eval'", """
            <script>
            var p = trustedTypes.createPolicy('p', { createScript: function (s) { return s; } });
            function attempt(f) { try { return String(f()); } catch (e) { return e.name; } }
            var results = [
                attempt(function () { return eval(p.createScript('1 + 1')); }),
                attempt(function () { return new Function(p.createScript('a'), p.createScript('return a * 3'))(2); }),
                attempt(function () { return new Function('a', p.createScript('return a'))(1); }),
            ];
            trustedTypes.createPolicy('default', { createScript: function (s, type, sink) {
                return s.indexOf('rewrite') >= 0 ? s + ';' : s;
            } });
            results.push(attempt(function () { return eval('4'); }), attempt(function () { return eval('"rewrite"'); }));
            document.body.dataset.out = results.join('|');
            </script>
            """);

        body.Should().Equal(("out", "2|6|EvalError|4|EvalError"));
    }

    [SpecFact]
    [Spec("csp", EvalUrl, EvalSection)]
    public async Task Trusted_types_eval_allows_only_trusted_scripts_while_trusted_types_are_enforced()
    {
        var enforced = await RunAsync(Require + "; script-src 'unsafe-inline' 'trusted-types-eval'", """
            <script>
            var p = trustedTypes.createPolicy('p', { createScript: function (s) { return s; } });
            function attempt(f) { try { return String(f()); } catch (e) { return e.name; } }
            document.body.dataset.out = [attempt(function () { return eval(p.createScript('5')); }), attempt(function () { return eval('5'); })].join('|');
            </script>
            """);
        var unenforced = await RunAsync("script-src 'unsafe-inline' 'trusted-types-eval'", """
            <script>
            try { eval('5'); document.body.dataset.out = 'ok'; } catch (e) { document.body.dataset.out = e.name; }
            </script>
            """);

        enforced.Should().Equal(("out", "5|EvalError"));
        unenforced.Should().Equal(("out", "EvalError"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timer-initialisation-steps", "8.6 Timers")]
    [DataRow("setTimeout('document.body.dataset.ran = 1')", "Window setTimeout|document.body.dataset.ran = 1")]
    [DataRow("setInterval('document.body.dataset.ran = 1')", "Window setInterval|document.body.dataset.ran = 1")]
    public async Task A_string_timer_refuses_a_plain_string_when_it_starts(string start, string sample)
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline' 'unsafe-eval'", Probe(start, "true"));

        body.Should().Equal(("out", "TypeError|true"), ("sample", sample));
    }

    private const string NavigationUrl = "https://w3c.github.io/trusted-types/dist/spec/#should-block-navigation-request";
    private const string NavigationSection = "4.6.4 Should navigation request of type be blocked by Trusted Types?";

    [SpecFact]
    [Spec(Spec, NavigationUrl, NavigationSection)]
    public async Task A_javascript_url_does_not_run_without_a_default_policy()
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline'", """
            <script>
            document.addEventListener('securitypolicyviolation', function (e) {
                document.body.dataset.sample = e.sample;
            });
            location.href = 'javascript:document.body.dataset.ran=1';
            </script>
            """);

        body.Should().Equal(("sample", "Location href|document.body.dataset.ran=1"));
    }

    [SpecFact]
    [Spec(Spec, NavigationUrl, NavigationSection)]
    public async Task A_javascript_url_runs_the_source_the_default_policy_returns()
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline'", """
            <script>
            trustedTypes.createPolicy('default', { createScript: function (s, type, sink) {
                document.body.dataset.sink = sink;
                return s.replace('ran', 'rewritten');
            } });
            location.href = 'javascript:document.body.dataset.ran=1';
            </script>
            """);

        body.Should().Equal(("rewritten", "1"), ("sink", "Location href"));
    }

    private const string PolicyUrl = "https://w3c.github.io/trusted-types/dist/spec/#should-block-create-policy";
    private const string PolicySection = "4.2.3 Should Trusted Type policy creation be blocked by Content Security Policy?";

    // Each row creates the named policies in order and records "ok" or the error name for each.
    [SpecFact]
    [Spec(Spec, PolicyUrl, PolicySection)]
    [DataRow("trusted-types a", "a,b,a", "ok|TypeError|TypeError")]
    [DataRow("trusted-types a 'allow-duplicates'", "a,a", "ok|ok")]
    [DataRow("trusted-types 'none'", "a,default", "TypeError|TypeError")]
    [DataRow("trusted-types", "a", "TypeError")]
    [DataRow("trusted-types *", "a,b,default,a", "ok|ok|ok|TypeError")]
    [DataRow("trusted-types * 'allow-duplicates'", "default,default,a,a", "ok|TypeError|ok|ok")]
    [DataRow("trusted-types a", "default", "TypeError")]
    [DataRow("trusted-types a b, trusted-types b c", "a,b,c", "TypeError|ok|TypeError")]
    [DataRow("img-src 'none'", "a,a,default,default", "ok|ok|ok|TypeError")]
    public async Task Policy_creation_follows_the_trusted_types_directive(string policy, string names, string outcomes)
    {
        var body = await RunAsync(policy + "; script-src 'unsafe-inline'", $$"""
            <script>
            document.body.dataset.out = '{{names}}'.split(',').map(function (name) {
                try { trustedTypes.createPolicy(name, {}); return 'ok'; } catch (e) { return e.name; }
            }).join('|');
            </script>
            """);

        body.Should().Equal(("out", outcomes));
    }

    [SpecFact]
    [Spec(Spec, PolicyUrl, PolicySection)]
    public async Task A_refused_policy_name_reports_a_violation_and_report_only_creates_the_policy()
    {
        await using var server = CspTestServer.Start();
        server.Page("/", """
            <!doctype html><head></head><body>
            <script>
            var seen = [];
            document.addEventListener('securitypolicyviolation', function (e) {
                seen.push([e.effectiveDirective, e.blockedURI, e.sample, e.disposition].join(' '));
            });
            var outcomes = ['a', 'b'].map(function (name) {
                try { trustedTypes.createPolicy(name, {}); return 'ok'; } catch (e) { return e.name; }
            });
            document.body.dataset.out = outcomes.join('|');
            setTimeout(function () { document.body.dataset.seen = seen.join(','); });
            </script>
            """,
            ("Content-Security-Policy", "trusted-types a"),
            ("Content-Security-Policy-Report-Only", "trusted-types 'none'"));

        var body = await LoadAsync(server);

        body.Should().Equal(
            ("out", "ok|TypeError"),
            ("seen", "trusted-types trusted-types-policy a report,trusted-types trusted-types-policy b enforce,trusted-types trusted-types-policy b report"));
    }

    // Each case lists "type|outcome", where type is what getPropertyType or
    // getAttributeType reports and outcome is how a plain string assignment ends.
    [SpecFact]
    [Spec(Spec, "https://w3c.github.io/trusted-types/dist/spec/#dom-trustedtypepolicyfactory-getattributetype", "2.3.2 TrustedTypePolicyFactory")]
    public async Task The_reported_type_of_a_property_or_attribute_matches_its_enforcement()
    {
        var body = await RunAsync(Require + "; script-src 'unsafe-inline'", """
            <div id=host></div>
            <script>
            var HTML = 'http://www.w3.org/1999/xhtml', SVG = 'http://www.w3.org/2000/svg', MATH = 'http://www.w3.org/1998/Math/MathML';
            var XLINK = 'http://www.w3.org/1999/xlink';
            var host = document.getElementById('host');
            function make(ns, tag) { var e = document.createElementNS(ns, tag); host.appendChild(e); return e; }
            function attempt(f) { try { f(); return 'ok'; } catch (e) { return e.name; } }
            var results = [];
            [[HTML, 'iframe', 'srcdoc'], [HTML, 'script', 'src'], [HTML, 'script', 'text'], [HTML, 'script', 'textContent'],
             [HTML, 'script', 'innerText'], [HTML, 'div', 'innerHTML'], [HTML, 'div', 'outerHTML'], [SVG, 'g', 'innerHTML'],
             [HTML, 'div', 'title'], [HTML, 'iframe', 'src'], [HTML, 'div', 'textContent']].forEach(function (c) {
                var type = trustedTypes.getPropertyType(c[1], c[2], c[0]);
                var e = make(c[0], c[1]);
                results.push(c[1] + '.' + c[2] + ':' + type + '|' + attempt(function () { e[c[2]] = 'x'; }));
            });
            [[HTML, 'iframe', null, 'srcdoc'], [HTML, 'script', null, 'src'], [SVG, 'script', null, 'href'], [SVG, 'script', XLINK, 'href'],
             [HTML, 'div', null, 'onclick'], [SVG, 'g', null, 'onclick'], [MATH, 'mi', null, 'onclick'], [HTML, 'div', null, 'title'],
             [HTML, 'iframe', null, 'src'], [SVG, 'a', null, 'href'], [HTML, 'script', XLINK, 'href'], [HTML, 'div', null, 'onfoo']].forEach(function (c) {
                var type = trustedTypes.getAttributeType(c[1], c[3], c[0], c[2]);
                var e = make(c[0], c[1]);
                results.push(c[1] + '@' + c[3] + ':' + type + '|' + attempt(function () { e.setAttributeNS(c[2], c[3], 'x'); }));
            });
            document.body.dataset.out = results.join(',');
            </script>
            """);

        body.Should().Equal(("out", string.Join(',',
            "iframe.srcdoc:TrustedHTML|TypeError", "script.src:TrustedScriptURL|TypeError", "script.text:TrustedScript|TypeError",
            "script.textContent:TrustedScript|TypeError", "script.innerText:TrustedScript|TypeError", "div.innerHTML:TrustedHTML|TypeError",
            "div.outerHTML:TrustedHTML|TypeError", "g.innerHTML:TrustedHTML|TypeError", "div.title:null|ok", "iframe.src:null|ok",
            "div.textContent:null|ok",
            "iframe@srcdoc:TrustedHTML|TypeError", "script@src:TrustedScriptURL|TypeError", "script@href:TrustedScriptURL|TypeError",
            "script@href:TrustedScriptURL|TypeError", "div@onclick:TrustedScript|TypeError", "g@onclick:TrustedScript|TypeError",
            "mi@onclick:TrustedScript|TypeError", "div@title:null|ok", "iframe@src:null|ok", "a@href:null|ok", "script@href:null|ok",
            "div@onfoo:null|ok")));
    }

    // A page script that tries one assignment and records the error name, whether
    // the element arrived, and the sample of the first violation.
    private static string Probe(string assign, string inserted) => $$"""
        <div id=host onclick=""><p id=child></p></div><div id=shadowHost></div>
        <iframe id=frame></iframe><svg><script id=svgScript></script></svg>
        <script>
        document.addEventListener('securitypolicyviolation', function (e) {
            if (!document.body.dataset.sample) { document.body.dataset.sample = e.sample; }
        });
        var host = document.getElementById('host');
        var child = document.getElementById('child');
        var shadow = document.getElementById('shadowHost').attachShadow({ mode: 'open' });
        var range = document.createRange();
        range.selectNodeContents(host);
        var frame = document.getElementById('frame');
        var script = document.createElement('script');
        var svgScript = document.getElementById('svgScript');
        var out;
        try { {{assign}}; out = 'ok'; } catch (e) { out = e.name; }
        document.body.dataset.out = out + '|' + ({{inserted}});
        </script>
        """;

    // Loads the page under the header policy and returns the body's data attributes in name order.
    private static async Task<(string Name, string Value)[]> RunAsync(string policy, string bodyHtml)
    {
        await using var server = CspTestServer.Start();
        server.Page("/", "<!doctype html><head></head><body>" + bodyHtml, ("Content-Security-Policy", policy));
        return await LoadAsync(server);
    }

    private static async Task<(string Name, string Value)[]> LoadAsync(CspTestServer server)
    {
        var result = await new StarlingEngine().LayoutPageAsync(server.Origin + "/", Options, CancellationToken.None);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        using var page = result.Value;
        return page.Document.Body!.Attributes
            .Where(a => a.Name.StartsWith("data-", StringComparison.Ordinal))
            .Select(a => (a.Name["data-".Length..], a.Value))
            .OrderBy(a => a.Item1, StringComparer.Ordinal)
            .ToArray();
    }
}
