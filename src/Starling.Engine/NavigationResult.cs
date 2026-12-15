// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Fetch;

namespace Starling.Engine;

/// <summary>What the last navigation of a session call did with its response.</summary>
public abstract record NavigationResult
{
    private NavigationResult()
    {
    }

    /// <summary>The response became the shown document. <see cref="PageState.HttpStatus"/> holds its status.</summary>
    public sealed record Displayed : NavigationResult;

    /// <summary>A 204 or 205 response. The previous document stays and history does not change.</summary>
    public sealed record NoContent(int Status) : NavigationResult;

    /// <summary>A response the session does not display: an attachment, or a type that is not a document.
    /// The previous document stays and history does not change.</summary>
    public sealed record Download(DownloadResponse Response) : NavigationResult;

    /// <summary>A navigation the page started reached an HTTP(S) URL outside <see cref="RenderOptions.TopLevelSite"/>.
    /// The session made no request there. The previous document stays and history does not change. A host may load
    /// <see cref="Navigation"/> in a session bound to its site.</summary>
    public sealed record CrossSite(CrossSiteNavigation Navigation) : NavigationResult;
}

/// <summary>A navigation response that the host may save.</summary>
/// <param name="Url">The response URL, after redirects.</param>
/// <param name="MimeType">The computed MIME type's essence, such as <c>application/pdf</c>.</param>
/// <param name="SuggestedFilename">The <c>Content-Disposition</c> filename, else the last URL path segment,
/// else <c>download</c>. It has no directory part.</param>
/// <param name="Content">The body bytes.</param>
public sealed record DownloadResponse(string Url, string MimeType, string SuggestedFilename, ReadOnlyMemory<byte> Content);
