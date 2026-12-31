// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net;

namespace Starling.Bindings;

/// <summary>HTML §4.10.21.7 <c>FormDataEvent</c>: the formdata event, whose
/// FormData listeners change to change the form's entry list.</summary>
internal sealed class FormDataEvent(string type, EventInit init, WebFormData formData) : Event(type, init)
{
    public WebFormData FormData { get; } = formData;
}

internal static partial class FormDataEventBindings
{
    /// <summary>Fires formdata at each form of <paramref name="document"/>
    /// when its entry list is constructed.</summary>
    internal static void InstallHandler(Document document, JsRealm realm)
        => HtmlFormControls.SetFormDataHandler(document, (form, entries) =>
        {
            var formData = WebFormFile.ToFormData(entries, realm.TimeProvider);
            form.DispatchEvent(new FormDataEvent("formdata", new EventInit(Bubbles: true), formData) { IsTrusted = true });
            return Entries(formData);
        });

    private static List<FormDataEntry> Entries(WebFormData formData)
    {
        var entries = new List<FormDataEntry>(formData.Entries.Count);
        foreach (var entry in formData.Entries)
        {
            entries.Add(entry switch
            {
                WebFormData.Entry.Text text => new FormDataEntry.Text(text.Name, text.Value),
                WebFormData.Entry.Binary binary => new FormDataEntry.File(binary.Name, new WebFormFile(binary.Value, binary.FileName)),
                _ => throw new InvalidOperationException("Unknown FormData entry."),
            });
        }

        return entries;
    }

    private static partial Func<FormDataEvent> ConstructFormDataEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "FormDataEvent", "FormDataEventInit");
        var eventInit = init.EventInit();
        var member = init.Get("formData");
        if (member.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'FormDataEvent': required member formData is undefined."));
        }

        var formData = IdlInterfaces.Unwrap<WebFormData>(member)
            ?? throw new JsThrow(realm.NewTypeError("Failed to construct 'FormDataEvent': formData is not of type 'FormData'."));
        return () => new FormDataEvent(type, eventInit, formData);
    }

    private static partial JsValue FormDataEventFormData(JsRealm realm, FormDataEvent self, JsObject wrapper)
        => IdlInterfaces.Wrap(realm, self.FormData);
}
