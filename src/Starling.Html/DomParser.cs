// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Html;

/// <summary>HTML §8.5.1 <c>DOMParserSupportedType</c>.</summary>
public enum DomParserSupportedType
{
    Unknown = 0,
    TextHtml,
    TextXml,
    ApplicationXml,
    ApplicationXhtmlXml,
    ImageSvgXml,
}

/// <summary>HTML §8.5.1 <c>DOMParser</c>.</summary>
public sealed class DomParser(Document associatedDocument)
{
    /// <summary>The associated Document of the parser's relevant global object.
    /// The parsed document takes its URL from it.</summary>
    public Document AssociatedDocument { get; } = associatedDocument;

    /// <summary>Maps a <c>DOMParserSupportedType</c> keyword to its value, or
    /// <see cref="DomParserSupportedType.Unknown"/> for any other string.</summary>
    public static DomParserSupportedType ParseType(string keyword) => keyword switch
    {
        "text/html" => DomParserSupportedType.TextHtml,
        "text/xml" => DomParserSupportedType.TextXml,
        "application/xml" => DomParserSupportedType.ApplicationXml,
        "application/xhtml+xml" => DomParserSupportedType.ApplicationXhtmlXml,
        "image/svg+xml" => DomParserSupportedType.ImageSvgXml,
        _ => DomParserSupportedType.Unknown,
    };

    /// <summary>HTML §8.5.1 <c>parseFromString</c>. HTML is parsed with
    /// scripting disabled, and its scripts never run. A well-formedness error
    /// in XML gives a document whose root is a <c>parsererror</c> element. The
    /// caller sets the document's URL, which depends on the script realm.</summary>
    public static Document ParseFromString(string markup, DomParserSupportedType type)
    {
        ArgumentNullException.ThrowIfNull(markup);
        if (type == DomParserSupportedType.TextHtml)
        {
            var document = HtmlParser.Parse(markup, scriptingEnabled: false);
            foreach (var node in document.Descendants())
            {
                if (node is Element { LocalName: "script" } script)
                {
                    script.ScriptAlreadyStarted = true;
                }
            }

            document.ContentType = "text/html";
            return document;
        }

        string contentType = type switch
        {
            DomParserSupportedType.TextXml => "text/xml",
            DomParserSupportedType.ApplicationXml => "application/xml",
            DomParserSupportedType.ApplicationXhtmlXml => "application/xhtml+xml",
            DomParserSupportedType.ImageSvgXml => "image/svg+xml",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a DOMParserSupportedType."),
        };
        var xml = FrameDocumentParser.ParseXml(Common.Text.Utf16.ToWellFormed(markup), disableScripts: true);
        xml.ContentType = contentType;
        return xml;
    }
}
