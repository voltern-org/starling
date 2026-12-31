// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// Form control members of HTML §4.10 that the generator cannot express.
internal static partial class HtmlDomBindings
{
    private static partial Func<SubmitEvent> ConstructSubmitEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "SubmitEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.Argument(args, 1);
        if (!init.IsNullish && !init.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'SubmitEvent': The provided value is not of type 'SubmitEventInit'."));
        }

        var eventInit = EventTargetBinding.ReadInit(init);
        var submitterValue = init.IsObject ? init.AsObject.Get("submitter") : JsValue.Undefined;
        var submitter = IdlMarshal.ToNullableInterface<Element>(realm, submitterValue, "HTMLElement");
        if (submitter is not null && !ElementInterfaces.Implements(submitter, "HTMLElement"))
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'SubmitEvent': The submitter is not of type 'HTMLElement'."));
        }

        return () => new SubmitEvent(type, eventInit) { Submitter = submitter };
    }

    private static JsValue Labels(JsRealm realm, Element self) =>
        HtmlFormControls.Labels(self) is null
            ? JsValue.Null
            : FormCollectionBindings.SameObject(realm, self, "labels",
                () => NodeBindings.BuildNodeList(realm, () => HtmlFormControls.Labels(self) ?? []));

    private static partial JsValue HTMLInputElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLButtonElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLSelectElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLTextAreaElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLOutputElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLProgressElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);
    private static partial JsValue HTMLMeterElementLabels(JsRealm realm, Element self, JsObject wrapper) => Labels(realm, self);

    private static partial JsValue GetHTMLInputElementValueAsDate(JsRealm realm, Element self, JsObject wrapper) =>
        HtmlFormControls.ValueAsDate(self) is { } time ? JsValue.Object(new JsDate(realm, time)) : JsValue.Null;

    private static partial void SetHTMLInputElementValueAsDate(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        if (value.IsNullish)
        {
            HtmlFormControls.SetValueAsDate(self, null);
            return;
        }

        if (!value.IsObject || value.AsObject is not JsDate date)
        {
            throw new JsThrow(realm.NewTypeError("Failed to set 'valueAsDate' on 'HTMLInputElement': The value is not a Date object."));
        }

        HtmlFormControls.SetValueAsDate(self, date.TimeValueMs);
    }

    private static partial JsValue GetHTMLInputElementValueAsNumber(JsRealm realm, Element self, JsObject wrapper) =>
        JsValue.Number(HtmlFormControls.ValueAsNumber(self));

    private static partial void SetHTMLInputElementValueAsNumber(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (double.IsInfinity(number))
        {
            throw new JsThrow(realm.NewTypeError("Failed to set 'valueAsNumber' on 'HTMLInputElement': The value is infinite."));
        }

        HtmlFormControls.SetValueAsNumber(self, number);
    }

    private static partial JsValue HTMLInputElementSetRangeText(JsRealm realm, Element self, JsValue[] args) => SetRangeText(realm, self, args);
    private static partial JsValue HTMLTextAreaElementSetRangeText(JsRealm realm, Element self, JsValue[] args) => SetRangeText(realm, self, args);

    // setRangeText(replacement) or setRangeText(replacement, start, end, selectionMode).
    private static JsValue SetRangeText(JsRealm realm, Element self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, null, "setRangeText");
        if (args.Length == 2)
        {
            IdlMarshal.RequireArguments(realm, args, 3, null, "setRangeText");
        }

        var replacement = IdlMarshal.ToDomString(realm, args[0]);
        if (args.Length == 1)
        {
            HtmlFormControls.SetRangeText(self, replacement, null, null, SelectionMode.Preserve);
            return JsValue.Undefined;
        }

        var start = unchecked((uint)IdlMarshal.ToUnsignedLong(realm, args[1]));
        var end = unchecked((uint)IdlMarshal.ToUnsignedLong(realm, args[2]));
        var modeValue = IdlMarshal.Argument(args, 3);
        var mode = modeValue.IsUndefined ? SelectionMode.Preserve : IdlMarshal.ToDomString(realm, modeValue) switch
        {
            "select" => SelectionMode.Select,
            "start" => SelectionMode.Start,
            "end" => SelectionMode.End,
            "preserve" => SelectionMode.Preserve,
            _ => throw new JsThrow(realm.NewTypeError("Failed to execute 'setRangeText': The provided value is not a valid SelectionMode.")),
        };
        HtmlFormControls.SetRangeText(self, replacement, start, end, mode);
        return JsValue.Undefined;
    }

    private static partial JsValue HTMLInputElementShowPicker(JsRealm realm, Element self, JsObject wrapper)
    {
        var elementRealm = RelevantRealm(realm, self);
        RequirePickerAllowed(elementRealm, self);
        // HTML §4.10.5.4 consumes activation before checking whether there is a picker.
        WindowBinding.ConsumeActivation(elementRealm);
        return JsValue.Undefined;
    }

    private static partial JsValue HTMLSelectElementShowPicker(JsRealm realm, Element self, JsObject wrapper)
    {
        var elementRealm = RelevantRealm(realm, self);
        RequirePickerAllowed(elementRealm, self);
        if (!CssomViewQueries.CheckVisibility(WindowBinding.LayoutHostForRealm(elementRealm), self, PickerVisibility))
        {
            throw DomExceptionBinding.Throw(elementRealm, "NotSupportedError", "Failed to execute 'showPicker': the select is not being rendered.");
        }

        WindowBinding.ConsumeActivation(elementRealm);
        HtmlSelectPicker.Show(self);
        return JsValue.Undefined;
    }

    private static readonly CheckVisibilityOptions PickerVisibility = new(false, false, false, false, false);

    private static void RequirePickerAllowed(JsRealm realm, Element self)
    {
        if (!HtmlFormControls.IsMutable(self))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Failed to execute 'showPicker': the element is not mutable.");
        }

        var top = WindowProxies.TopOf(realm);
        if (!ReferenceEquals(top, realm) && !WindowProxies.SameOrigin(realm, top)
            && (self.LocalName == "select" || !HtmlInputTypes.ShowsPickerOnClick(HtmlFormControls.InputType(self))))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "Failed to execute 'showPicker': the document is cross-origin with the top-level document.");
        }

        if (!WindowBinding.HasTransientActivation(realm))
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "Failed to execute 'showPicker': it requires a user gesture.");
        }
    }

    private static JsRealm RelevantRealm(JsRealm realm, Element self) =>
        self.OwnerDocument is { } document ? IFrameBinding.RealmForDocument(realm, document) ?? realm : realm;

    private static partial JsValue HTMLSelectElementOptions(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, HtmlOptionsCollection.For(self));

    private static partial JsValue HTMLSelectElementAdd(JsRealm realm, Element self, JsValue[] args)
    {
        FormCollectionBindings.Add(realm, HtmlOptionsCollection.For(self), args);
        return JsValue.Undefined;
    }

    // remove() is ChildNode's and removes the select. remove(index) removes an option.
    private static partial JsValue HTMLSelectElementRemove(JsRealm realm, Element self, JsValue[] args)
    {
        if (args.Length == 0)
        {
            self.RemoveFromParent();
        }
        else
        {
            HtmlOptionsCollection.For(self).Remove(AbstractOperations.ToInt32(realm, args[0]));
        }

        return JsValue.Undefined;
    }

    private static partial JsValue HTMLSelectElementSelectedOptions(JsRealm realm, Element self, JsObject wrapper) =>
        FormCollectionBindings.SameObject(realm, self, "selectedOptions",
            () => NodeBindings.BuildHtmlCollection(realm, () => HtmlFormControls.SelectedOptions(self)));

    private static partial JsValue HTMLFormElementElements(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, HtmlFormControlsCollection.For(self));

    private static partial JsValue HTMLFormElementRequestSubmit(JsRealm realm, Element self, JsObject wrapper, Element? submitter)
    {
        if (submitter is not null && !HtmlFormControls.IsSubmitButton(submitter))
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'requestSubmit' on 'HTMLFormElement': The submitter is not a submit button."));
        }

        self.RequestSubmit(submitter);
        return JsValue.Undefined;
    }

    private static partial JsValue HTMLFieldSetElementElements(JsRealm realm, Element self, JsObject wrapper) =>
        FormCollectionBindings.SameObject(realm, self, "elements",
            () => NodeBindings.BuildHtmlCollection(realm, self, () => HtmlFormControls.FieldsetElements(self)));

    private static partial JsValue HTMLDataListElementOptions(JsRealm realm, Element self, JsObject wrapper) =>
        FormCollectionBindings.SameObject(realm, self, "options",
            () => NodeBindings.BuildHtmlCollection(realm, self, () => HtmlFormControls.DatalistOptions(self)));
}
