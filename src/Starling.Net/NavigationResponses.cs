// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Common.Encoding;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Net;

/// <summary>What a navigation response leads to, for a top-level document and a frame alike.</summary>
public abstract record NavigationResponseOutcome
{
    private NavigationResponseOutcome()
    {
    }

    /// <summary>The response becomes a new document.</summary>
    public sealed record Document(NavigationContent Content) : NavigationResponseOutcome;

    /// <summary>A 204 or 205 response: the current document stays.</summary>
    public sealed record NoContent(int Status) : NavigationResponseOutcome;

    /// <summary>A download of the computed MIME type <paramref name="MimeType"/>: the current document stays.</summary>
    public sealed record Download(string MimeType) : NavigationResponseOutcome;
}

/// <summary>HTML "attempt to populate the history entry's document" and "loading a document": sorts a
/// navigation response into the document it becomes, no content, or a download.</summary>
public static class NavigationResponses
{
    // Only stream a type that no byte in the response can turn into a download.
    internal static string? StreamedDocumentType(HttpHeaders headers)
    {
        var type = headers.GetLast("Content-Type");
        return type is null ? null : MimeTypeRecord.Parse(type)?.Essence switch
        {
            "text/html" => "text/html",
            "text/plain" when !MimeSniffing.NeedsBinaryCheck(type) || FetchHeaderRules.HasNoSniff(headers) => "text/plain",
            _ => null,
        };
    }

    /// <summary>Classifies a response. 204 and 205 keep the current document, an attachment downloads,
    /// and the computed MIME type, which honours <c>X-Content-Type-Options: nosniff</c>, picks the document.</summary>
    /// <param name="status">The HTTP status, or null for a response that did not come over HTTP.</param>
    /// <param name="headers">The response headers. A missing <c>Content-Type</c> makes the type sniffed.</param>
    /// <param name="body">The response body.</param>
    /// <param name="rendersImage">Whether the engine renders an image of a MIME type, given its essence.</param>
    /// <param name="parentEncoding">The encoding an HTML document in a frame inherits from its container, or null.</param>
    public static NavigationResponseOutcome Classify(int? status, HttpHeaders headers, byte[] body, Func<string, bool> rendersImage, string? parentEncoding)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(rendersImage);
        if (status is 204 or 205)
        {
            return new NavigationResponseOutcome.NoContent(status.Value);
        }

        var contentType = headers.GetLast("Content-Type");
        var type = MimeSniffing.ComputedType(contentType, FetchHeaderRules.HasNoSniff(headers), body);
        if (ContentDisposition.IsAttachment(headers.GetFirst("Content-Disposition")))
        {
            return new NavigationResponseOutcome.Download(type.Essence);
        }

        NavigationContent? content = type switch
        {
            _ when MimeSniffing.IsHtml(type) => new NavigationContent.Html(HtmlDecoding.Decode(contentType, body, parentEncoding)),
            _ when MimeSniffing.IsXml(type) => new NavigationContent.Xml(HtmlEncodingSniffer.DecodeXml(contentType, body), type.Essence),
            _ when MimeSniffing.IsJavaScript(type) || MimeSniffing.IsJson(type) || type.Essence is "text/css" or "text/plain" or "text/vtt"
                => new NavigationContent.Text(HtmlEncodingSniffer.DecodeText(contentType, body), type.Essence),
            // SVG is an XML MIME type, so it loads as an XML document before this check.
            _ when rendersImage(type.Essence) => new NavigationContent.Image(body, type.Essence),
            _ when MimeSniffing.IsSupportedMedia(type) => type.Type == "audio"
                ? new NavigationContent.Audio(body, type.Essence)
                : new NavigationContent.Video(body, type.Essence),
            _ => null,
        };
        return content is null ? new NavigationResponseOutcome.Download(type.Essence) : new NavigationResponseOutcome.Document(content);
    }
}
