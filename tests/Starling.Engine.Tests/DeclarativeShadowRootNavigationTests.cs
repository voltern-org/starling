// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A document loaded by navigation allows declarative shadow roots, so its
/// <c>template shadowrootmode</c> elements attach shadow roots while it parses.</summary>
[TestClass]
public sealed class DeclarativeShadowRootNavigationTests
{
    private const string TemplateStartTag = "https://html.spec.whatwg.org/multipage/parsing.html#parsing-main-inhead";
    private const string CreateDocument = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#initialise-the-document-object";

    [SpecFact]
    [Spec("html", TemplateStartTag, "13.2.6.4.4")]
    [Spec("html", CreateDocument, "7.5.1")]
    public async Task A_navigated_document_attaches_declarative_shadow_roots_and_renders_slotted_content()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/dsd.html", """
            <div id="host"><template shadowrootmode="open" shadowrootdelegatesfocus shadowrootclonable shadowrootserializable>
                <div id="banner" style="height: 40px">banner</div><slot></slot>
            </template><span id="light">light</span></div>
            <div id="closed"><template shadowrootmode="closed"><b>hidden</b></template></div>
            <p id="out"></p>
            <script>
                var host = document.getElementById('host');
                var root = host.shadowRoot;
                var light = document.getElementById('light');
                var banner = root && root.getElementById('banner');
                document.getElementById('out').textContent = [
                    root ? root.mode : 'none',
                    root && root.delegatesFocus,
                    root && root.clonable,
                    root && root.serializable,
                    host.querySelector('template') === null,
                    light.assignedSlot !== null,
                    banner !== null && light.getBoundingClientRect().top >= banner.getBoundingClientRect().bottom,
                    document.getElementById('closed').shadowRoot === null,
                    document.getElementById('closed').querySelector('template') === null,
                ].join(',');
            </script>
            """);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#out")).Single().Text.Should().Be("open,true,true,true,true,true,true,true,true");
    }

    [SpecFact]
    [Spec("html", TemplateStartTag, "13.2.6.4.4")]
    public async Task Document_write_into_a_navigated_document_attaches_declarative_shadow_roots()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/write.html", """
            <script>
                document.write('<div id="host"><template shadowrootmode="open"><i>shadow</i><slot></slot></template><span>light</span></div>');
            </script>
            <p id="out"></p>
            <script>
                var root = document.getElementById('host').shadowRoot;
                document.getElementById('out').textContent = root ? root.mode + ':' + root.textContent : 'none';
            </script>
            """);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#out")).Single().Text.Should().Be("open:shadow");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dynamic-markup-insertion.html#dom-domparser-parsefromstring", "8.5.1")]
    public async Task DOMParser_and_innerHTML_keep_declarative_shadow_root_templates_as_templates()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/parsers.html", """
            <p id="out"></p>
            <script>
                var markup = '<div id="host"><template shadowrootmode="open"><i>shadow</i></template></div>';
                var parsed = new DOMParser().parseFromString(markup, 'text/html').getElementById('host');
                var holder = document.createElement('div');
                holder.innerHTML = markup;
                var inner = holder.firstChild;
                document.getElementById('out').textContent = [
                    parsed.shadowRoot === null && parsed.querySelector('template') !== null,
                    inner.shadowRoot === null && inner.querySelector('template') !== null,
                ].join(',');
            </script>
            """);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#out")).Single().Text.Should().Be("true,true");
    }
}
