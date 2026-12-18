// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Engine;
using Starling.Js.Hosting;

namespace Starling.Headless.Browse;

/// <summary>Where submitting a form leads, following the HTML form submission algorithm.</summary>
internal abstract record FormSubmission
{
    private FormSubmission()
    {
    }

    internal sealed record Navigate(string Url) : FormSubmission;

    internal sealed record Post(string Url, FormPost Body) : FormSubmission;

    internal sealed record Refused(string Reason) : FormSubmission;

    /// <summary>
    /// Builds the submission of <paramref name="form"/> by <paramref name="submitter"/>.
    /// The submitter's <c>formaction</c>, <c>formmethod</c> and <c>formenctype</c>
    /// override the form's attributes. An empty action is the form document's URL;
    /// any other action resolves against the submitter's document base URL.
    /// </summary>
    public static FormSubmission Build(Element form, Element submitter)
    {
        var actionText = Attribute(submitter, form, "formaction", "action");
        var action = string.IsNullOrEmpty(actionText) ? form.OwnerDocument?.Url.ToString() : submitter.OwnerDocument?.ResolveUrl(actionText)?.ToString();
        if (action is null || !Uri.TryCreate(action, UriKind.Absolute, out var actionUri))
        {
            return new Refused($"cannot resolve the form action \"{actionText}\".");
        }

        // The CLI follows a file: POST without a body, but still dispatches formdata.
        if (actionUri.Scheme == "file" && string.Equals(Attribute(submitter, form, "formmethod", "method"), "post", StringComparison.OrdinalIgnoreCase))
        {
            return HtmlFormControls.ConstructFormDataEntries(form, submitter, FormNavigation.SubmissionEncoding(form)) is null
                ? new Refused("the form is already building its entries.")
                : new Navigate(action);
        }

        var target = FormNavigation.Build(form, submitter);
        if (actionUri.Scheme is not ("http" or "https" or "file"))
        {
            return new Refused($"cannot submit to {actionUri.Scheme}: URLs.");
        }

        return target switch
        {
            { Post: { } post } => new Post(target.Url, new FormPost(post.Body, post.ContentType)),
            { } => new Navigate(target.Url),
            null => new Refused("the form is already building its entries."),
        };
    }

    private static string? Attribute(Element submitter, Element form, string submitterName, string formName) =>
        submitter.HasAttribute(submitterName) ? submitter.GetAttribute(submitterName) : form.GetAttribute(formName);
}
