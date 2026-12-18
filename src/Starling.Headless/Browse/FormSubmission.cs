// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Dom;
using Starling.Engine;
using Starling.Js.Hosting;
using Starling.Url;

namespace Starling.Headless.Browse;

/// <summary>Where submitting a form leads, following the HTML form submission algorithm.</summary>
internal abstract record FormSubmission
{
    private const string UrlEncoded = "application/x-www-form-urlencoded";
    private const string Multipart = "multipart/form-data";
    private const string PlainText = "text/plain";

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

        // A dialog-method submission closes its dialog in Starling DOM and never reaches here.
        var post = string.Equals(Attribute(submitter, form, "formmethod", "method"), "post", StringComparison.OrdinalIgnoreCase);
        if (HtmlFormControls.ConstructFormDataEntries(form, submitter) is not { } entries)
        {
            return new Refused("the form is already building its entries.");
        }

        return actionUri.Scheme switch
        {
            "http" or "https" when post => new Post(action, Encode(entries, Attribute(submitter, form, "formenctype", "enctype"))),
            "http" or "https" or "file" when !post => new Navigate(WithQuery(actionUri, HtmlFormControls.ToNameValuePairs(entries))),
            "file" => new Navigate(action),
            _ => new Refused($"cannot submit to {actionUri.Scheme}: URLs."),
        };
    }

    private static string? Attribute(Element submitter, Element form, string submitterName, string formName) =>
        submitter.HasAttribute(submitterName) ? submitter.GetAttribute(submitterName) : form.GetAttribute(formName);

    private static string WithQuery(Uri action, IReadOnlyList<FormEntry> entries) =>
        new UriBuilder(action) { Query = UrlEncode(entries) }.Uri.AbsoluteUri;

    private static FormPost Encode(IReadOnlyList<FormDataEntry> formData, string? enctype)
    {
        switch (enctype?.ToLowerInvariant())
        {
            case Multipart:
                var body = WebFormFile.ToFormData(formData).SerializeMultipart(out var contentType);
                return new FormPost(body, contentType);
            case PlainText:
                var text = new StringBuilder();
                foreach (var entry in HtmlFormControls.ToNameValuePairs(formData))
                {
                    text.Append(entry.Name).Append('=').Append(entry.Value).Append("\r\n");
                }

                return new FormPost(Encoding.UTF8.GetBytes(text.ToString()), PlainText);
            default:
                return new FormPost(Encoding.UTF8.GetBytes(UrlEncode(HtmlFormControls.ToNameValuePairs(formData))), UrlEncoded);
        }
    }

    private static string UrlEncode(IReadOnlyList<FormEntry> entries)
    {
        var parameters = new UrlSearchParams("");
        foreach (var entry in entries)
        {
            parameters.Append(entry.Name, entry.Value);
        }

        return parameters.Stringify();
    }
}
