// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Common.Encoding;

namespace Starling.Dom;

public static partial class HtmlFormControls
{
    internal static SubmissionData? PrepareSubmission(Element form, Element submitter, bool fromSubmitMethod)
    {
        var encoding = SubmissionEncoding(form);
        var entries = ConstructFormDataEntries(form, ReferenceEquals(submitter, form) ? null : submitter, encoding);
        return entries is null ? null : new SubmissionData(submitter, fromSubmitMethod, encoding, entries);
    }

    internal static string SubmissionEncoding(Element form)
    {
        if (!form.HasAttribute("accept-charset"))
        {
            return WhatwgEncoder.OutputEncoding(form.OwnerDocument?.CharacterSet ?? WhatwgEncodingLabels.Canonical.Utf8);
        }

        foreach (var label in form.TokenListFor("accept-charset"))
        {
            if (WhatwgEncodingLabels.TryGetCanonicalName(label) is { } name)
            {
                return WhatwgEncoder.OutputEncoding(name);
            }
        }

        return WhatwgEncodingLabels.Canonical.Utf8;
    }

    // Shared with starling_html_form_entry. Image coordinates and custom
    // entry lists can contribute fields without a control name.
    private enum EntryKind
    {
        None, Value, Directional, Hidden, Submit, Checkable, File, Image, Textarea, Select, Custom, Button,
    }

    [Flags]
    private enum EntryFlags
    {
        None = 0, Excluded = 1, Named = 2, Submitter = 4, Checked = 8, Charset = 16, Dirname = 32,
    }

    private enum EntryAction
    {
        Skip = 1, Value, Checkable, Files, Coordinates, Options, Encoding, Custom,
    }

    private const int AppendDirection = 16;

    private static EntryKind KindOfEntry(Element control) => control.FormAssociated is not null
        ? EntryKind.Custom : control.LocalName switch
        {
            "input" => InputType(control) switch
            {
                "button" or "reset" => EntryKind.None,
                "text" or "search" or "tel" or "url" or "email" or "password" => EntryKind.Directional,
                "hidden" => EntryKind.Hidden,
                "submit" => EntryKind.Submit,
                "checkbox" or "radio" => EntryKind.Checkable,
                "file" => EntryKind.File,
                "image" => EntryKind.Image,
                _ => EntryKind.Value,
            },
            "button" when InputType(control) == "submit" => EntryKind.Button,
            "textarea" => EntryKind.Textarea,
            "select" => EntryKind.Select,
            _ => EntryKind.None,
        };

    private static int EntryPlan(EntryKind kind, EntryFlags flags)
    {
#if STARLING_BLOOD_ENGINE
        var plan = Starling.Codecs.BloodNative.HtmlFormEntry((int)kind, (int)flags);
        if (plan != 0)
        {
            return plan;
        }
#endif
        if (kind == EntryKind.None || (flags & EntryFlags.Excluded) != 0
            || kind is EntryKind.Submit or EntryKind.Image or EntryKind.Button && (flags & EntryFlags.Submitter) == 0)
        {
            return (int)EntryAction.Skip;
        }

        var action = kind switch
        {
            EntryKind.Image => EntryAction.Coordinates,
            EntryKind.Custom => EntryAction.Custom,
            _ when (flags & EntryFlags.Named) == 0 => EntryAction.Skip,
            EntryKind.Checkable => (flags & EntryFlags.Checked) == 0 ? EntryAction.Skip : EntryAction.Checkable,
            EntryKind.File => EntryAction.Files,
            EntryKind.Select => EntryAction.Options,
            EntryKind.Hidden when (flags & EntryFlags.Charset) != 0 => EntryAction.Encoding,
            _ => EntryAction.Value,
        };
        return (flags & EntryFlags.Dirname) != 0 && action != EntryAction.Skip
            && kind is EntryKind.Directional or EntryKind.Hidden or EntryKind.Submit or EntryKind.Textarea
            ? (int)action | AppendDirection : (int)action;
    }

    // HTML §4.10.22.4 constructing the entry list.
    private static void AppendEntries(List<FormDataEntry> entries, Element control, Element? submitter, string encoding)
    {
        var kind = KindOfEntry(control);
        var name = control.GetAttributeNS(null, "name") ?? "";
        var dirname = control.GetAttributeNS(null, "dirname");
        var flags = EntryFlags.None;
        if (IsActuallyDisabled(control) || HasDatalistAncestor(control))
        {
            flags |= EntryFlags.Excluded;
        }
        if (name.Length != 0)
        {
            flags |= EntryFlags.Named;
        }
        if (ReferenceEquals(control, submitter))
        {
            flags |= EntryFlags.Submitter;
        }
        if (kind == EntryKind.Checkable && Checked(control))
        {
            flags |= EntryFlags.Checked;
        }
        if (kind == EntryKind.Hidden && Ascii.EqualsIgnoreCase(name, "_charset_"))
        {
            flags |= EntryFlags.Charset;
        }
        if (!string.IsNullOrEmpty(dirname))
        {
            flags |= EntryFlags.Dirname;
        }

        var plan = EntryPlan(kind, flags);
        switch ((EntryAction)(plan & ~AppendDirection))
        {
            case EntryAction.Custom:
                AppendFormAssociatedEntries(entries, control, control.FormAssociated!.SubmissionValue);
                return;
            case EntryAction.Coordinates:
                var (x, y) = control.FormStateIfAny?.ImageCoordinates ?? default;
                var prefix = name.Length == 0 ? "" : name + ".";
                entries.Add(new FormDataEntry.Text(prefix + "x", x.ToString(CultureInfo.InvariantCulture)));
                entries.Add(new FormDataEntry.Text(prefix + "y", y.ToString(CultureInfo.InvariantCulture)));
                return;
            case EntryAction.Files:
                var start = entries.Count;
                if (control.FormStateIfAny?.SelectedFiles is { } selected)
                {
                    foreach (var file in selected.Files)
                    {
                        entries.Add(new FormDataEntry.File(name, file));
                    }
                }
                if (entries.Count == start)
                {
                    entries.Add(new FormDataEntry.File(name, FormFile.Empty));
                }
                return;
            case EntryAction.Options:
                foreach (var option in SelectedOptions(control))
                {
                    if (!IsOptionDisabled(option))
                    {
                        entries.Add(new FormDataEntry.Text(name, OptionValue(option)));
                    }
                }
                return;
            case EntryAction.Checkable:
                entries.Add(new FormDataEntry.Text(name, control.GetAttributeNS(null, "value") ?? "on"));
                return;
            case EntryAction.Encoding:
                entries.Add(new FormDataEntry.Text(name, encoding));
                break;
            case EntryAction.Value:
                var value = kind switch
                {
                    EntryKind.Button => control.GetAttributeNS(null, "value") ?? "",
                    EntryKind.Textarea => TextareaWrappedValue(control),
                    _ => Value(control),
                };
                entries.Add(new FormDataEntry.Text(name, value));
                break;
            default:
                return;
        }

        if ((plan & AppendDirection) != 0)
        {
            entries.Add(new FormDataEntry.Text(dirname!, HtmlDirectionality.IsRightToLeft(control) ? "rtl" : "ltr"));
        }
    }
}
