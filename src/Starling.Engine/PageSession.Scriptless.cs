// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Hosting;

namespace Starling.Engine;

// A document with no script, event handler attribute or frame loads without a script realm. Until it has one, its
// links and forms run here, with the steps of HTML "navigate" that script cannot observe: no navigate, popstate or
// hashchange event can have a listener. A javascript: URL starts the realm, which then follows every link and form.
public sealed partial class PageSession
{
    private void StartScriptlessNavigation()
    {
        var page = RequirePage();
        if (page.Scripting is not { HasRealm: false } scripting)
        {
            return;
        }

        var document = page.Document;
        HtmlActivation.SetHyperlinkHandler(document, (anchor, href, userInvolved) =>
            ReferenceEquals(_page?.Document, document)
            && (scripting.FollowInRealm(anchor, href, userInvolved) || FollowHyperlinkWithoutScript(anchor, href, userInvolved)));
        HtmlActivation.SetFormSubmissionHandler(document, (form, submitter, userInvolved) =>
            ReferenceEquals(_page?.Document, document)
            && (scripting.SubmitInRealm(form, submitter, userInvolved) || SubmitFormWithoutScript(form, submitter, userInvolved)));
    }

    // HTML "follow the hyperlink". Frames give a document a script session, so the only navigable a target can
    // choose here is this one; _blank and any other name choose none.
    private bool FollowHyperlinkWithoutScript(Element anchor, string href, bool userInvolved)
    {
        if (anchor.OwnerDocument?.ResolveUrl(href) is not { } resolved)
        {
            return false;
        }

        if (NavigationTargets.ChoosesTopLevelSelf(NavigationTargets.Of(anchor, "target")))
        {
            NavigateWithoutScript(resolved.ToString(), anchor, userInvolved, post: null);
        }

        return true;
    }

    // HTML "form submission algorithm" from the target choice on. The document has completely loaded before any
    // input reaches it, so the navigation replaces the entry only when "navigate" says so.
    private bool SubmitFormWithoutScript(Element form, Element submitter, bool userInvolved)
    {
        if (!NavigationTargets.ChoosesTopLevelSelf(NavigationTargets.OfSubmission(form, submitter)))
        {
            return true;
        }

        if (FormNavigation.Build(form, submitter) is not { } target)
        {
            return false;
        }

        if (Url.UrlParser.Parse(target.Url) is { IsOk: true } action
            && !Bindings.DocumentDirectives.AllowsFormAction(RequirePage().Document, action.Value))
        {
            return true;
        }

        NavigateWithoutScript(target.Url, submitter, userInvolved, target.Post);
        return true;
    }

    // HTML "navigate" for a navigation this document starts.
    private void NavigateWithoutScript(string url, Element source, bool userInvolved, FormPostBody? post)
    {
        if (post is null && RequirePage().Scripting!.TryNavigateToFragment(url))
        {
            return;
        }

        if (!NavigationTargets.IsFetchScheme(url))
        {
            return;
        }

        var page = RequirePage();
        _scriptNavigation = new DocumentNavigationRequest.Load(url, MustReplace(url))
        {
            Post = post,
            Initiator = page.InitiatorFor(source) with { UserActivation = userInvolved },
        };
    }

    // HTML "navigate": a navigation from or to about:blank replaces the entry, as does one to the current URL.
    private bool MustReplace(string url) =>
        url == _history.Reload() || url.StartsWith("about:blank", StringComparison.Ordinal)
            || _history.Reload().StartsWith("about:blank", StringComparison.Ordinal);
}
