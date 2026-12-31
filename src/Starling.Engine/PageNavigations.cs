// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Js.Hosting;

namespace Starling.Engine;

/// <summary>A user-activated link or form for another tab. Pass it to the destination session to retain the
/// request body and referrer policy. A null name always opens a fresh tab.</summary>
public sealed class TabNavigation
{
    internal TabNavigation(string? name, DocumentNavigationRequest.Load load, bool background)
    {
        Name = name;
        Url = load.Url;
        Background = background;
        Request = PageNavigations.RequestOf(load);
    }

    public string? Name { get; }
    public string Url { get; }
    /// <summary>True for a modified click that leaves the source tab selected.</summary>
    public bool Background { get; }
    internal DocumentRequest.Page Request { get; }
}

/// <summary>A navigation that a page asked for, ready to load: the history it commits, the document content to show
/// and whether the user started it.</summary>
internal sealed record PlannedPageLoad(SessionHistory Pending, DocumentContent Content, bool UserActivation);

/// <summary>[HTML] "navigate" for the navigations to another document that a top-level page starts. One rule set for
/// every session: which requests a session loads, and the history entry each one commits.</summary>
internal static class PageNavigations
{
    /// <summary>The page-started navigations one session call follows. A page that keeps navigating, such as one that
    /// reloads itself from an inline script, stops there.</summary>
    public const int MaxPerCall = 20;

    /// <summary>The load for <paramref name="request"/> from the document at <paramref name="history"/>'s current
    /// entry, or why the session refuses it. <paramref name="refuseAll"/> refuses every request.</summary>
    public static Result<PlannedPageLoad, string> Plan(DocumentNavigationRequest request, SessionHistory history, bool refuseAll)
    {
        if (Refusal(request, history, refuseAll) is { } refusal)
        {
            return Result<PlannedPageLoad, string>.Err(refusal);
        }

        var pending = request.PlanHistory(history);
        switch (request)
        {
            case DocumentNavigationRequest.Load load:
                return Ok(pending, DocumentContent.Fetched.Instance, load.Initiator.UserActivation);
            case DocumentNavigationRequest.Reload reload:
                return Ok(pending, DocumentContent.Fetched.Instance, reload.UserActivation);
            case DocumentNavigationRequest.Traverse traverse:
                return Ok(pending, DocumentContent.Fetched.Instance, traverse.UserActivation);
            case DocumentNavigationRequest.JavaScriptResult result:
                return Ok(pending, new DocumentContent.JavaScriptResult(result.Html, result.Creator), userActivation: false);
            default:
                throw new InvalidOperationException($"Unknown navigation request {request}.");
        }
    }

    internal static DocumentRequest.Page RequestOf(DocumentNavigationRequest.Load load) => load.HistoryRequest();

    private static Result<PlannedPageLoad, string> Ok(SessionHistory pending, DocumentContent content, bool userActivation) =>
        Result<PlannedPageLoad, string>.Ok(new PlannedPageLoad(pending, content, userActivation));

    private static string? Refusal(DocumentNavigationRequest request, SessionHistory history, bool refuseAll)
    {
        if (refuseAll)
        {
            return "The host refuses navigations that the page starts.";
        }

        return request switch
        {
            DocumentNavigationRequest.Load load => RefusedUrl(load.Url, history.Current),
            DocumentNavigationRequest.Traverse traverse when history.EntryAt(traverse.Delta) is null
                => "No history entry in that direction.",
            _ => null,
        };
    }

    // A page may load only the document schemes the engine fetches, and only a file: page may load a file: URL.
    // Like browsers, a page may not put a data: URL in the top-level document, where it could pose as another site.
    internal static string? RefusedUrl(string url, string? source)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target))
        {
            return $"The page navigated to '{url}', which is not an absolute URL.";
        }

        var fromFile = Uri.TryCreate(source, UriKind.Absolute, out var current) && current.IsFile;
        return target.Scheme switch
        {
            "http" or "https" or "about" or "blob" => null,
            "file" when fromFile => null,
            _ => $"The page navigated to a {target.Scheme}: URL, which the session does not load from this page.",
        };
    }
}
