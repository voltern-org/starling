// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Encoding;
using Starling.Dom;

namespace Starling.Html;

/// <summary>HTML "loading a document": builds the document a navigation response becomes, for a
/// top-level document and a frame alike.</summary>
public static class NavigatedDocuments
{
    /// <summary>Parses buffered HTML up to the first blocking script. The host resumes
    /// with <see cref="DynamicMarkupInsertion.ContinuePageParser"/> after each script.</summary>
    public static Document ParseScriptedHtml(DecodedHtml html, bool isIframeSrcdoc)
    {
        ArgumentNullException.ThrowIfNull(html);
        var document = new Document
        {
            AllowDeclarativeShadowRoots = true,
            IsIframeSrcdocDocument = isIframeSrcdoc,
            CharacterSet = html.EncodingName,
        };
        DynamicMarkupInsertion.For(document).FeedPageParser(html.Text, final: true);
        return document;
    }

    /// <summary>Builds the document for <paramref name="content"/> at <paramref name="url"/>.</summary>
    /// <param name="content">The kind of document and its decoded body.</param>
    /// <param name="url">The document's URL, which an image or media document's element loads.</param>
    /// <param name="scriptingEnabled">Whether the document runs script. HTML then parses <c>noscript</c> as raw text.</param>
    public static Document Create(NavigationContent content, string url, bool scriptingEnabled)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(url);
        switch (content)
        {
            case NavigationContent.Html html:
                {
                    var document = HtmlParser.ParseNavigatedDocument(html.Body.Text, scriptingEnabled);
                    document.CharacterSet = html.Body.EncodingName;
                    return document;
                }

            case NavigationContent.Xml xml:
                {
                    var document = FrameDocumentParser.ParseXml(xml.Body.Text);
                    document.ContentType = xml.ContentType;
                    document.CharacterSet = xml.Body.EncodingName;
                    return document;
                }

            case NavigationContent.Text text:
                {
                    // HTML §7.5.3: the parser starts in PLAINTEXT state after inserting a pre element.
                    var document = HtmlParser.Parse("<pre>", scriptingEnabled);
                    document.Mode = QuirksMode.NoQuirks;
                    document.ContentType = text.ContentType;
                    document.CharacterSet = text.Body.EncodingName;
                    // The parser consumed the synthetic LF after <pre>. Preserve
                    // the response's leading LF and normalize the input stream.
                    if (text.Body.Text.Length != 0)
                    {
                        var contents = HtmlDocumentMembers.NormalizePlainText(text.Body.Text);
                        document.Body!.FirstElementChild!.AppendChild(document.CreateTextNode(contents));
                    }

                    return document;
                }

            case NavigationContent.Image image:
                return MediaDocument(image.ContentType, "img", url, scriptingEnabled);

            case NavigationContent.Video video:
                return MediaDocument(video.ContentType, "video", url, scriptingEnabled);

            case NavigationContent.Audio audio:
                return MediaDocument(audio.ContentType, "audio", url, scriptingEnabled);

            default:
                throw new InvalidOperationException($"Unknown navigation content {content}.");
        }
    }

    // HTML §7.5.4 "load a media document": a no-quirks document whose body holds one element with the
    // document's URL as its src. Like browsers, a video or audio element gets controls and autoplays.
    private static Document MediaDocument(string contentType, string localName, string url, bool scriptingEnabled)
    {
        var document = HtmlParser.Parse("", scriptingEnabled);
        document.Mode = QuirksMode.NoQuirks;
        document.ContentType = contentType;
        var host = document.CreateElement(localName);
        host.SetAttribute("src", url);
        if (localName != "img")
        {
            host.SetAttribute("controls", "");
            host.SetAttribute("autoplay", "");
        }

        document.Body!.AppendChild(host);
        return document;
    }
}
