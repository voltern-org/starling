// SPDX-License-Identifier: Apache-2.0
using System.Text;
using System.Xml;
using Starling.Html.Tokenizer;

namespace Starling.Html;

// HTML §14.2 maps these public identifiers to the HTML named character references.
// All other external subsets and entities are skipped without accessing their URLs.
internal sealed class HtmlEntityResolver : XmlResolver
{
    public static HtmlEntityResolver Instance { get; } = new();
    private static readonly Uri EntityTable = new("urn:starling:html-entities");
    private static readonly Uri Ignored = new("urn:starling:empty-entity");
    private static readonly Lazy<byte[]> Declarations = new(BuildDeclarations);

    public override Uri ResolveUri(Uri? baseUri, string? relativeUri) => relativeUri switch
    {
        "-//W3C//DTD XHTML 1.0 Transitional//EN" or "-//W3C//DTD XHTML 1.0 Strict//EN"
        or "-//W3C//DTD XHTML 1.0 Frameset//EN" or "-//W3C//DTD XHTML Basic 1.0//EN"
        or "-//W3C//DTD XHTML 1.1//EN" or "-//W3C//DTD XHTML 1.1 plus MathML 2.0//EN"
        or "-//W3C//DTD XHTML 1.1 plus MathML 2.0 plus SVG 1.1//EN" or "-//W3C//DTD MathML 2.0//EN"
        or "-//WAPFORUM//DTD XHTML Mobile 1.0//EN" or "-//WAPFORUM//DTD XHTML Mobile 1.1//EN"
        or "-//WAPFORUM//DTD XHTML Mobile 1.2//EN" => EntityTable,
        _ => Ignored,
    };

    public override object GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn) =>
        absoluteUri == EntityTable ? new MemoryStream(Declarations.Value, writable: false) : Stream.Null;

    private static byte[] BuildDeclarations()
    {
        var dtd = new StringBuilder();
        foreach (var (name, first, second) in NamedCharacterReferences.Entries)
        {
            if (name[^1] != ';' || name is "amp;" or "lt;" or "gt;" or "apos;" or "quot;")
            {
                continue;
            }

            // Escape the ampersand once for the declaration and once for the replacement.
            dtd.Append("<!ENTITY ").Append(name.AsSpan(0, name.Length - 1)).Append(" '&#38;#").Append(first).Append(';');
            if (second is int next)
            {
                dtd.Append("&#38;#").Append(next).Append(';');
            }
            dtd.Append("'>\n");
        }
        return Encoding.UTF8.GetBytes(dtd.ToString());
    }
}
