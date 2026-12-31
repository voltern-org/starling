// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>HTML NavigationHistoryBehavior.</summary>
internal enum NavigationHistoryBehavior
{
    Auto = 0,
    Push,
    Replace,
}

internal enum FormActionMode
{
    Unsupported = -1,
    MutateQuery = 1,
    SubmitBody = 2,
    GetActionUrl = 3,
}

// HTML §7.4.2. Both URLs must already be serialized by the URL parser.
internal readonly record struct HtmlNavigation(int Flags)
{
    public bool Replace => (Flags & 2) != 0;
    public bool MustReplace => (Flags & 4) != 0;
    public bool IsFragment => (Flags & 8) != 0;
    public bool HashChanged => (Flags & 16) != 0;
    public bool IsJavaScript => (Flags & 32) != 0;

    // HTML "matches about:blank" permits a query and fragment, but no authority.
    internal static bool MatchesAboutBlank(Url.Url url)
        => url.Scheme.Equals("about", StringComparison.OrdinalIgnoreCase) && url.Path == "blank" && url.Host is null
            && string.IsNullOrEmpty(url.Username) && string.IsNullOrEmpty(url.Password);

    internal static bool InheritsFrameEnvironment(string url)
    {
        const string blank = "about:blank";
        return url == "about:srcdoc" || (url.StartsWith(blank, StringComparison.Ordinal)
            && (url.Length == blank.Length || url[blank.Length] is '?' or '#'));
    }

    // HTML §4.10.22.3 leaves unlisted schemes to the UA. A blank document
    // follows the data: rules and never accepts a request body.
    internal static FormActionMode SubmissionMode(Url.Url action, bool post)
    {
        bool blank = MatchesAboutBlank(action);
#if STARLING_BLOOD_ENGINE
        var mode = Codecs.BloodNative.HtmlFormAction(action.Scheme, (post ? 1 : 0) | (blank ? 2 : 0));
        if (mode != 0)
        {
            return (FormActionMode)mode;
        }
#endif
        return action.Scheme switch
        {
            "http" or "https" => post ? FormActionMode.SubmitBody : FormActionMode.MutateQuery,
            "data" or "about" when action.Scheme == "data" || blank => post ? FormActionMode.GetActionUrl : FormActionMode.MutateQuery,
            "javascript" => FormActionMode.GetActionUrl,
            "file" when !post => FormActionMode.MutateQuery,
            _ => FormActionMode.Unsupported,
        };
    }

    public static HtmlNavigation Plan(string current, string target,
        NavigationHistoryBehavior history = NavigationHistoryBehavior.Auto, bool initial = false,
        bool replaceSameUrl = true, bool post = false)
    {
#if STARLING_BLOOD_ENGINE
        var options = (int)history | (initial ? 4 : 0) | (replaceSameUrl ? 8 : 0) | (post ? 16 : 0);
        if (Codecs.BloodNative.HtmlNavigation(current, target, options) is { } flags)
        {
            return new HtmlNavigation(flags);
        }
#endif
        var script = target.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase);
        var forced = script || initial;
        var hash = target.IndexOf('#');
        var oldHash = current.IndexOf('#');
        var sameBase = current.AsSpan(0, oldHash < 0 ? current.Length : oldHash)
            .SequenceEqual(target.AsSpan(0, hash < 0 ? target.Length : hash));
        var replace = forced || history == NavigationHistoryBehavior.Replace
            || (history == NavigationHistoryBehavior.Auto && replaceSameUrl && current == target);
        return new HtmlNavigation((replace ? 2 : 1) | (forced ? 4 : 0)
            | (!post && sameBase && hash >= 0 ? 8 : 0)
            | (sameBase && current != target ? 16 : 0) | (script ? 32 : 0));
    }
}
