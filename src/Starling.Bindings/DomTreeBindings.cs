// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomTreeBindings
{
    internal static void InstallTreeAccess(JsRealm realm)
    {
        realm.NodePrototype = IdlInterfaces.Define<Node>(realm, "Node", null);
        realm.ElementPrototype = IdlInterfaces.Define<Element>(realm, "Element", "Node");
        realm.DocumentPrototype = IdlInterfaces.Define<Document>(realm, "Document", "Node");
        InstallNode(realm);
        InstallElement(realm);
        InstallDocument(realm);
    }

    private static partial JsValue ElementGetElementsByTagName(JsRealm realm, Element self, JsObject wrapper, string qualifiedName)
    {
        // Adoption changes the document, but not an existing collection's case rules.
        var htmlDocument = self.OwnerDocument?.IsHtml != false;
        return NodeBindings.BuildHtmlCollection(realm, self, () => self.GetElementsByTagName(qualifiedName, htmlDocument));
    }

    // DOM §4.9 setAttribute(): the value goes through the Trusted Types check of
    // the attribute it lands in, once the name is known.
    private static partial JsValue ElementSetAttribute(JsRealm realm, Element self, JsValue[] args)
    {
        var qualifiedName = IdlMarshal.ToDomString(realm, args[0]);
        var input = TrustedTypeSinks.ToAttributeInput(realm, args[1]);
        DocumentFactories.ValidateAttributeName(qualifiedName);
        var name = self.AttributeName(qualifiedName);
        var value = TrustedTypeSinks.AttributeValue(realm, self, name, null, input);
        self.SetAttribute(name, value);

        return JsValue.Undefined;
    }

    private static partial JsValue ElementSetAttributeNS(JsRealm realm, Element self, JsValue[] args)
    {
        var ns = args[0].IsNullish ? null : IdlMarshal.ToDomString(realm, args[0]);
        var qualifiedName = IdlMarshal.ToDomString(realm, args[1]);
        var input = TrustedTypeSinks.ToAttributeInput(realm, args[2]);
        DocumentFactories.ValidateQualifiedName(ns, qualifiedName, NodeKind.Attribute);
        self.SetAttributeNS(ns, qualifiedName, TrustedTypeSinks.AttributeValue(realm, self, NamedNodeMap.LocalNameOf(qualifiedName), ns, input));
        return JsValue.Undefined;
    }

    private static partial JsValue GetNodeNodeValue(JsRealm realm, Node self, JsObject wrapper) => IdlMarshal.WrapString(self.NodeValue);

    private static partial JsValue ElementCustomElementRegistry(JsRealm realm, Element self, JsObject wrapper) =>
        CustomElementsBinding.RegistryOf(self);

    private static partial JsValue DocumentCustomElementRegistry(JsRealm realm, Document self, JsObject wrapper) =>
        CustomElementsBinding.RegistryOf(self);

    // An Attr's value goes through "set an existing attribute value".
    private static partial void SetNodeNodeValue(JsRealm realm, Node self, JsObject wrapper, JsValue value)
    {
        var text = value.IsNullish ? null : IdlMarshal.ToDomString(realm, value);
        self.NodeValue = self is AttrNode attr ? TrustedTypeSinks.ExistingAttributeValue(realm, attr, text ?? "") : text;
    }

    private static partial JsValue GetNodeTextContent(JsRealm realm, Node self, JsObject wrapper) => IdlMarshal.WrapString(self.DomTextContent);

    // An Attr's value goes through "set an existing attribute value", and an
    // HTML script's text through the TrustedScript check of its textContent.
    private static partial void SetNodeTextContent(JsRealm realm, Node self, JsObject wrapper, JsValue value)
    {
        if (self is Element { LocalName: "script", Namespace: Element.HtmlNamespace } script)
        {
            script.DomTextContent = TrustedTypeSinks.ScriptText(realm, script, "textContent", value.IsUndefined ? JsValue.Null : value, nullAsEmpty: true);
            return;
        }

        var text = value.IsNullish ? null : IdlMarshal.ToDomString(realm, value);
        self.DomTextContent = self is AttrNode attr ? TrustedTypeSinks.ExistingAttributeValue(realm, attr, text ?? "") : text;
    }

    private static partial JsValue GetAttrValue(JsRealm realm, AttrNode self, JsObject wrapper) => IdlMarshal.WrapString(self.Value);

    private static partial void SetAttrValue(JsRealm realm, AttrNode self, JsObject wrapper, JsValue value) =>
        self.Value = TrustedTypeSinks.ExistingAttributeValue(realm, self, IdlMarshal.ToDomString(realm, value));

    // ShadowRootInit has enumeration members and a default that is not false,
    // which the generator does not convert. Web IDL reads dictionary members
    // in lexicographical order.
    private static partial JsValue ElementAttachShadow(JsRealm realm, Element self, JsValue[] args)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ShadowRootInit");
        var clonable = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "clonable"));
        var registry = CustomElementsBinding.RegistryOption(realm, self.OwnerDocument,
            IdlMarshal.DictionaryMember(realm, dictionary, "customElementRegistry"));
        var delegatesFocus = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "delegatesFocus"));
        var mode = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "ShadowRootInit", "mode")) switch
        {
            "open" => ShadowRootMode.Open,
            "closed" => ShadowRootMode.Closed,
            var other => throw new JsThrow(realm.NewTypeError(
                $"Failed to read the 'mode' property from 'ShadowRootInit': '{other}' is not a valid enum value of type ShadowRootMode.")),
        };
        var serializable = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "serializable"));
        var slotAssignmentValue = IdlMarshal.DictionaryMember(realm, dictionary, "slotAssignment");
        var slotAssignment = slotAssignmentValue.IsUndefined
            ? SlotAssignmentMode.Named
            : IdlMarshal.ToDomString(realm, slotAssignmentValue) switch
            {
                "named" => SlotAssignmentMode.Named,
                "manual" => SlotAssignmentMode.Manual,
                var other => throw new JsThrow(realm.NewTypeError(
                    $"Failed to read the 'slotAssignment' property from 'ShadowRootInit': '{other}' is not a valid enum value of type SlotAssignmentMode.")),
            };

        return IdlMarshal.Wrap(realm, self.AttachShadow(new ShadowRootInit
        {
            Mode = mode,
            RegistryMode = registry,
            DelegatesFocus = delegatesFocus,
            SlotAssignment = slotAssignment,
            Clonable = clonable,
            Serializable = serializable,
        }));
    }

    /// <summary>CSS Shadow Parts §4.3 <c>Element.part</c>. Its setter is
    /// [PutForwards=value], which the generator does not emit.</summary>
    internal static void InstallPart(JsRealm realm)
    {
        var prototype = IdlInterfaces.ExistingPrototype(realm, "Element");
        IdlInterfaces.Accessor(realm, prototype, "part",
            thisValue => IdlInterfaces.Wrap(realm, IdlMarshal.Receiver<Element>(realm, thisValue, "Element", "part").Part),
            (thisValue, value) =>
            {
                var part = IdlInterfaces.Wrap(realm, IdlMarshal.Receiver<Element>(realm, thisValue, "Element", "part").Part);
                AbstractOperations.Set(realm.ActiveVm, part.AsObject, "value", value);
            });
    }

    private static partial JsValue ElementAssignedSlot(JsRealm realm, Element self, JsObject wrapper) =>
        IdlMarshal.Wrap(realm, self.AssignedSlot);

    private static partial JsValue TextAssignedSlot(JsRealm realm, Text self, JsObject wrapper) =>
        IdlMarshal.Wrap(realm, self.AssignedSlot);
}
