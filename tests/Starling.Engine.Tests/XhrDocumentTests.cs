// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>XML documents and XMLHttpRequest responses decoded and typed as the standards require.</summary>
[TestClass]
public sealed class XhrDocumentTests
{
    private const string Report = "<title></title><script>"
        + "function show(r) { document.title = r.map(String).join('|') }"
        + "function get(url, setup) { return new Promise(done => { var x = new XMLHttpRequest(); x.open('GET', url); if (setup) setup(x); x.onloadend = () => done(x); x.send() }) }"
        + "function attempt(f) { try { return String(f()) } catch (e) { return e.name } }";

    [SpecFact]
    [Spec("xml-media-types", "https://www.rfc-editor.org/rfc/rfc7303#section-3", "3")]
    [Spec("xml", "https://www.w3.org/TR/xml/#sec-guessing", "F")]
    [DataRow(new byte[] { 0xEF, 0xBB, 0xBF }, "windows-1252", "application/xml", "UTF-8:é")]
    [DataRow(new byte[0], "windows-1252", "application/xml", "windows-1252:é")]
    [DataRow(new byte[0], "windows-1252", "application/xml; charset=utf-8", "UTF-8:�")]
    [DataRow(new byte[0], "utf-16", "application/xml", "UTF-8:�")]
    public async Task A_framed_xml_document_takes_its_encoding_from_the_bom_then_the_charset_then_its_declaration(
        byte[] prefix, string declared, string contentType, string expected)
    {
        using var site = await RecordingSite.StartAsync();
        var body = prefix.Concat((prefix.Length > 0 ? Encoding.UTF8 : Encoding.Latin1).GetBytes($"<?xml version=\"1.0\" encoding=\"{declared}\"?><r>é</r>")).ToArray();
        site.Respond("/doc.xml", "200 OK", contentType, body);
        site.Html("/", "<title></title><iframe src=/doc.xml onload=\"var d = frames[0].document; "
            + "document.title = d.characterSet + ':' + d.documentElement.textContent\"></iframe>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        (await SettleAsync(session)).Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("xml", "https://www.w3.org/TR/xml/#sec-guessing-no-ext-info", "F.1")]
    public async Task A_top_level_utf16_xml_document_without_a_bom_decodes_from_its_first_bytes()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/doc.xml", "200 OK", "application/xml",
            Encoding.Unicode.GetBytes("<?xml version=\"1.0\" encoding=\"utf-16\"?><r id=\"r\">é中</r>"));
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/doc.xml"))).IsOk.Should().BeTrue();

        (await session.QueryAsync("r")).Single().Text.Should().Be("é中");
    }

    [SpecFact]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#the-responsetype-attribute", "3.6.9")]
    public async Task ResponseType_keeps_only_enumeration_values_and_freezes_once_loading()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/t", "200 OK", "text/plain", "t");
        site.Html("/", Report + "var x = new XMLHttpRequest(), r = [];"
            + "x.responseType = 'bogus'; r.push(JSON.stringify(x.responseType));"
            + "x.responseType = 'blob'; x.responseType = 'Text'; r.push(x.responseType);"
            + "get('/t', y => y.responseType = 'arraybuffer').then(y => {"
            + " r.push(attempt(() => { y.responseType = 'text' }), y.responseType);"
            + " r.push(attempt(() => y.overrideMimeType('text/xml')));"
            + " show(r) })</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        (await SettleAsync(session)).Title.Should().Be("\"\"|blob|InvalidStateError|arraybuffer|InvalidStateError");
    }

    [SpecFact]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#the-responsexml-attribute", "3.6.13")]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#document-response", "3.6.9")]
    public async Task ResponseXML_parses_xml_responses_and_only_a_document_response_type_parses_html()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/x", "200 OK", "application/xml", "<?xml version=\"1.0\"?><feed xmlns=\"urn:f\"><e>1</e></feed>");
        site.Respond("/bad", "200 OK", "text/xml", "<a><b></a>");
        site.Respond("/h", "200 OK", "text/html; charset=utf-8", "<title>H</title><script>parent.ran = true</script><p>p</p>");
        site.Respond("/t", "200 OK", "text/plain", "<a/>");
        site.Html("/", Report + "var r = [];"
            + "get('/x').then(x => { var d = x.responseXML;"
            + " r.push(d.documentElement.localName, d.documentElement.namespaceURI, d.contentType, d.URL.endsWith('/x'), d === x.responseXML, x.response === x.responseText);"
            + " return get('/bad') })"
            + ".then(x => { r.push(x.responseXML, x.responseText); return get('/h') })"
            + ".then(x => { r.push(x.responseXML); return get('/h', y => y.responseType = 'document') })"
            + ".then(x => { var d = x.response; r.push(d.title, d.contentType, d.querySelector('p').textContent, typeof ran, attempt(() => x.responseText)); return get('/t') })"
            + ".then(x => { r.push(x.responseXML); return get('/t', y => y.overrideMimeType('text/xml')) })"
            + ".then(x => { r.push(x.responseXML.documentElement.localName); return get('/t', y => y.responseType = 'text') })"
            + ".then(x => { r.push(attempt(() => x.responseXML)); show(r) })</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        (await SettleAsync(session)).Title.Should().Be(
            "feed|urn:f|application/xml|true|true|true|null|<a><b></a>|null|H|text/html|p|undefined|InvalidStateError|null|a|InvalidStateError");
    }

    [SpecFact]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#the-response-attribute", "3.6.10")]
    public async Task A_blob_response_carries_the_final_mime_type_and_is_the_same_object_each_read()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/b", "200 OK", "image/png", new byte[] { 1, 2, 3 });
        site.Html("/", Report + "var r = [];"
            + "get('/b', y => y.responseType = 'blob').then(x => { var b = x.response;"
            + " r.push(b instanceof Blob, b.type, b.size, b === x.response, attempt(() => x.responseText));"
            + " return get('/b', y => { y.responseType = 'blob'; y.overrideMimeType('application/x-thing') }) })"
            + ".then(x => { r.push(x.response.type); return get('/missing', y => y.responseType = 'json') })"
            + ".then(x => { r.push(x.status, x.response); show(r) })</script>");
        site.Respond("/missing", "404 Not Found", "application/json", "not json");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        (await SettleAsync(session)).Title.Should().Be("true|image/png|3|true|InvalidStateError|application/x-thing|404|null");
    }

    [SpecFact]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#text-response", "3.6.9")]
    [Spec("xhr", "https://xhr.spec.whatwg.org/#dom-xmlhttprequest-overridemimetype", "3.6.8")]
    public async Task ResponseText_decodes_with_the_override_charset_then_the_response_charset()
    {
        using var site = await RecordingSite.StartAsync();
        var latin1 = Encoding.Latin1.GetBytes("café");
        site.Respond("/w", "200 OK", "text/plain; charset=windows-1252", latin1);
        site.Respond("/u", "200 OK", "text/plain", latin1);
        site.Respond("/x", "200 OK", "text/xml", Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"windows-1252\"?><a>é</a>"));
        site.Html("/", Report + "var r = [];"
            + "get('/w').then(x => { r.push(x.responseText); return get('/u') })"
            + ".then(x => { r.push(x.responseText); return get('/u', y => y.overrideMimeType('text/plain; charset=windows-1252')) })"
            + ".then(x => { r.push(x.responseText); return get('/x') })"
            + ".then(x => { r.push(x.responseText, x.responseXML.characterSet); show(r) })</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        (await SettleAsync(session)).Title.Should().Be(
            "café|caf�|café|<?xml version=\"1.0\" encoding=\"windows-1252\"?><a>é</a>|windows-1252");
    }

    private static async Task<PageState> SettleAsync(PageSession session)
    {
        for (var i = 0; i < 10; i++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return await session.GetStateAsync();
    }
}
