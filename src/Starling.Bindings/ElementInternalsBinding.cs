// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;

namespace Starling.Bindings;

/// <summary>The members of HTML §4.13.7 <c>ElementInternals</c> and
/// <c>CustomStateSet</c> that need script values.</summary>
internal static partial class ElementInternalsBindings
{
    // Web IDL setlike: the methods read and write a backing Set, so iteration
    // sees changes made while it runs. The Dom set mirrors it for :state().
    private static readonly ConditionalWeakTable<CustomStateSet, JsSet> BackingSets = new();

    private static partial JsValue HTMLElementAttachInternals(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, CustomElementsBinding.AttachInternals(realm, self));

    private static partial JsValue ElementInternalsSetFormValue(JsRealm realm, ElementInternals self, JsValue[] args)
    {
        var value = ToFormValue(realm, args[0]);
        var state = IdlMarshal.Argument(args, 1);
        if (state.IsUndefined)
        {
            self.SetFormValue(value);
        }
        else
        {
            self.SetFormValue(value, ToFormValue(realm, state));
        }

        return JsValue.Undefined;
    }

    private static partial JsValue ElementInternalsLabels(JsRealm realm, ElementInternals self, JsObject wrapper)
    {
        _ = self.Labels;
        return FormCollectionBindings.SameObject(realm, self.Target, "labels",
            () => NodeBindings.BuildNodeList(realm, () => self.Target.IsFormAssociatedCustomElement ? self.Labels : []));
    }

    /// <summary>Converts <c>(File or USVString or FormData)?</c>. An entry list
    /// is copied, so later changes to the FormData do not reach the element.</summary>
    private static FormValue? ToFormValue(JsRealm realm, JsValue value)
    {
        if (value.IsNullish)
        {
            return null;
        }

        if (IdlInterfaces.Unwrap<WebFile>(value) is { } file)
        {
            return new FormValue.File(new WebFormFile(file, file.Name));
        }

        if (IdlInterfaces.Unwrap<WebFormData>(value) is { } formData)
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

            return new FormValue.Entries(entries);
        }

        return new FormValue.Text(IdlMarshal.ToUsvString(realm, value));
    }

    private static partial void InstallCustomStateSetSetlike(JsRealm realm, JsObject prototype)
    {
        CustomStateSet Self(JsValue thisV, string name) => IdlMarshal.Receiver<CustomStateSet>(realm, thisV, "CustomStateSet", name);

        JsSet Backing(CustomStateSet set) => BackingSets.GetValue(set, _ =>
        {
            // The Set intrinsics install on first use; the iterators need them.
            (realm.GlobalObject as JsGlobalObject)?.EnsureInstalled("Set");
            var backing = new JsSet(realm);
            foreach (var state in set.Values)
            {
                backing.Add(JsValue.String(state));
            }

            return backing;
        });

        IdlInterfaces.Getter(realm, prototype, "size", thisV => JsValue.Number(Self(thisV, "size").Count));

        IdlInterfaces.Operation(realm, prototype, "has", 1, (thisV, args) =>
        {
            var self = Self(thisV, "has");
            IdlMarshal.RequireArguments(realm, args, 1, "CustomStateSet", "has");
            return JsValue.Boolean(self.Contains(IdlMarshal.ToDomString(realm, args[0])));
        });
        IdlInterfaces.Operation(realm, prototype, "add", 1, (thisV, args) =>
        {
            var self = Self(thisV, "add");
            IdlMarshal.RequireArguments(realm, args, 1, "CustomStateSet", "add");
            var state = IdlMarshal.ToDomString(realm, args[0]);
            var backing = Backing(self);
            if (self.Add(state))
            {
                backing.Add(JsValue.String(state));
            }

            return thisV;
        });
        IdlInterfaces.Operation(realm, prototype, "delete", 1, (thisV, args) =>
        {
            var self = Self(thisV, "delete");
            IdlMarshal.RequireArguments(realm, args, 1, "CustomStateSet", "delete");
            var state = IdlMarshal.ToDomString(realm, args[0]);
            var backing = Backing(self);
            if (!self.Remove(state))
            {
                return JsValue.False;
            }

            backing.Delete(JsValue.String(state));
            return JsValue.True;
        });
        IdlInterfaces.Operation(realm, prototype, "clear", 0, (thisV, _) =>
        {
            var self = Self(thisV, "clear");
            var backing = Backing(self);
            self.Clear();
            backing.Clear();
            return JsValue.Undefined;
        });
        IdlInterfaces.Operation(realm, prototype, "forEach", 1, (thisV, args) =>
        {
            var self = Self(thisV, "forEach");
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("Failed to execute 'forEach' on 'CustomStateSet': parameter 1 is not a function."));
            }

            var thisArg = IdlMarshal.Argument(args, 1);
            foreach (var value in Backing(self).LiveValues())
            {
                AbstractOperations.Call(realm.ActiveVm, callback, thisArg, [value, value, thisV]);
            }

            return JsValue.Undefined;
        });

        IdlInterfaces.Operation(realm, prototype, "values", 0, (thisV, _) =>
            JsValue.Object(new JsSetIterator(realm, Backing(Self(thisV, "values")), SetIteratorKind.Value)));
        var values = prototype.Get("values");
        prototype.DefineOwnProperty("keys", PropertyDescriptor.Data(values, writable: true, enumerable: true, configurable: true));
        IdlInterfaces.Operation(realm, prototype, "entries", 0, (thisV, _) =>
            JsValue.Object(new JsSetIterator(realm, Backing(Self(thisV, "entries")), SetIteratorKind.KeyAndValue)));
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.Data(values, writable: true, enumerable: false, configurable: true));

    }
}
