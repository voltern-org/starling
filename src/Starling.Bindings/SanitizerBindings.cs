// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>An IDL value of type <c>(Sanitizer or SanitizerConfig or SanitizerPresets)</c>.</summary>
internal abstract record SanitizerInput
{
    private SanitizerInput()
    {
    }

    /// <summary>The <c>"default"</c> preset.</summary>
    public sealed record Preset : SanitizerInput;

    /// <summary>A <c>Sanitizer</c> object.</summary>
    public sealed record Instance(Sanitizer Sanitizer) : SanitizerInput;

    /// <summary>A <c>SanitizerConfig</c> dictionary.</summary>
    public sealed record Configuration(SanitizerConfig Config) : SanitizerInput;
}

/// <summary>HTML §8.6.2 the <c>Sanitizer</c> interface, and the IDL
/// conversions of sanitizer configurations.</summary>
internal static class SanitizerBindings
{
    private const string Interface = "Sanitizer";

    internal static void Install(JsRealm realm)
    {
        var prototype = IdlInterfaces.DefineConstructible<Sanitizer>(realm, Interface, null, 0, args =>
        {
            // The constructor takes (SanitizerConfig or SanitizerPresets): an
            // object is a dictionary, also when it is a Sanitizer.
            var value = IdlMarshal.Argument(args, 0);
            SanitizerInput input = value.IsUndefined ? new SanitizerInput.Preset()
                : value.IsObject || value.IsNull ? new SanitizerInput.Configuration(ToConfig(realm, value.IsNull ? null : value.AsObject))
                : ToPreset(realm, value);
            return () => Configure(realm, input, permissiveDefaults: true);
        });

        IdlInterfaces.Operation(realm, prototype, "get", 0, (receiver, _) => FromConfig(realm, Self(receiver, "get").Get()));
        Modifier("allowElement", (self, value) => self.AllowElement(ToElementRule(realm, value)));
        Modifier("removeElement", (self, value) => self.RemoveElement(ToName(realm, value, Element.HtmlNamespace, "SanitizerElementNamespace")));
        Modifier("replaceElementWithChildren",
            (self, value) => self.ReplaceElementWithChildren(ToName(realm, value, Element.HtmlNamespace, "SanitizerElementNamespace")));
        Modifier("allowProcessingInstruction", (self, value) => self.AllowProcessingInstruction(ToTarget(realm, value)));
        Modifier("removeProcessingInstruction", (self, value) => self.RemoveProcessingInstruction(ToTarget(realm, value)));
        Modifier("allowAttribute", (self, value) => self.AllowAttribute(ToName(realm, value, null, "SanitizerAttributeNamespace")));
        Modifier("removeAttribute", (self, value) => self.RemoveAttribute(ToName(realm, value, null, "SanitizerAttributeNamespace")));
        Modifier("setComments", (self, value) => self.SetComments(JsValue.ToBoolean(value)));
        Modifier("setDataAttributes", (self, value) => self.SetDataAttributes(JsValue.ToBoolean(value)));
        Modifier("setJavascriptURLs", (self, value) => self.SetJavascriptUrls(JsValue.ToBoolean(value)));
        IdlInterfaces.Operation(realm, prototype, "removeUnsafe", 0,
            (receiver, _) => JsValue.Boolean(Self(receiver, "removeUnsafe").RemoveUnsafe(EventHandlers.ContentAttributeNames(realm))));

        Sanitizer Self(JsValue receiver, string operation) => IdlMarshal.Receiver<Sanitizer>(realm, receiver, Interface, operation);

        void Modifier(string operation, Func<Sanitizer, JsValue, bool> modify)
        {
            IdlInterfaces.Operation(realm, prototype, operation, 1, (receiver, args) =>
            {
                var self = Self(receiver, operation);
                IdlMarshal.RequireArguments(realm, args, 1, Interface, operation);
                return JsValue.Boolean(modify(self, args[0]));
            });
        }
    }

    /// <summary>The IDL conversion of a <c>sanitizer</c> dictionary member.
    /// Null when the member does not exist.</summary>
    internal static SanitizerInput? ToInput(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return null;
        }

        if (IdlInterfaces.Unwrap<Sanitizer>(value) is { } sanitizer)
        {
            return new SanitizerInput.Instance(sanitizer);
        }

        return value.IsObject || value.IsNull
            ? new SanitizerInput.Configuration(ToConfig(realm, value.IsNull ? null : value.AsObject))
            : ToPreset(realm, value);
    }

    /// <summary>HTML "configure a sanitizer": a new sanitizer with the
    /// configuration of <paramref name="input"/>.</summary>
    /// <exception cref="JsThrow">A TypeError: the configuration is not valid.</exception>
    internal static Sanitizer Configure(JsRealm realm, SanitizerInput input, bool permissiveDefaults) => input switch
    {
        SanitizerInput.Preset => Sanitizer.Default(),
        SanitizerInput.Instance instance => instance.Sanitizer.Copy(),
        SanitizerInput.Configuration configuration => Sanitizer.TryConfigure(configuration.Config, permissiveDefaults)
            ?? throw new JsThrow(realm.NewTypeError("The sanitizer configuration is not valid.")),
        _ => throw new System.Diagnostics.UnreachableException(),
    };

    /// <summary>HTML §8.6.4 "get a sanitizer config from options", from the
    /// sanitizer that the options give. Null means the parser does not sanitize.</summary>
    /// <param name="realm">The realm of the method that parses.</param>
    /// <param name="input">The sanitizer of the options. Null when they have none.</param>
    /// <param name="safe">True for a safe method, which sanitizes with the
    /// default configuration when the options have no sanitizer, and always
    /// removes unsafe markup.</param>
    internal static ParserSanitizer? ForParser(JsRealm realm, SanitizerInput? input, bool safe)
    {
        if (input is null && !safe)
        {
            return null;
        }

        var sanitizer = Configure(realm, input ?? new SanitizerInput.Preset(), permissiveDefaults: !safe);
        if (safe)
        {
            sanitizer.RemoveUnsafe(EventHandlers.ContentAttributeNames(realm));
        }

        return sanitizer.Snapshot();
    }

    private static SanitizerInput.Preset ToPreset(JsRealm realm, JsValue value)
    {
        var preset = IdlMarshal.ToDomString(realm, value);
        return preset == "default"
            ? new SanitizerInput.Preset()
            : throw new JsThrow(realm.NewTypeError($"'{preset}' is not a valid value for enumeration SanitizerPresets."));
    }

    // Web IDL §3.2.17: SanitizerConfig, members in lexicographical order.
    private static SanitizerConfig ToConfig(JsRealm realm, JsObject? dictionary)
    {
        var config = new SanitizerConfig();
        config.Attributes = Sequence(realm, dictionary, "attributes", value => ToName(realm, value, null, "SanitizerAttributeNamespace"));
        config.Comments = OptionalBoolean(realm, dictionary, "comments");
        config.DataAttributes = OptionalBoolean(realm, dictionary, "dataAttributes");
        config.Elements = Sequence(realm, dictionary, "elements", value => ToElementRule(realm, value));
        config.JavascriptUrls = OptionalBoolean(realm, dictionary, "javascriptURLs");
        config.ProcessingInstructions = Sequence(realm, dictionary, "processingInstructions", value => ToTarget(realm, value));
        config.RemoveAttributes = Sequence(realm, dictionary, "removeAttributes", value => ToName(realm, value, null, "SanitizerAttributeNamespace"));
        config.RemoveElements = Sequence(realm, dictionary, "removeElements",
            value => ToName(realm, value, Element.HtmlNamespace, "SanitizerElementNamespace"));
        config.RemoveProcessingInstructions = Sequence(realm, dictionary, "removeProcessingInstructions", value => ToTarget(realm, value));
        config.ReplaceWithChildrenElements = Sequence(realm, dictionary, "replaceWithChildrenElements",
            value => ToName(realm, value, Element.HtmlNamespace, "SanitizerElementNamespace"));
        return config;
    }

    private static List<T>? Sequence<T>(JsRealm realm, JsObject? dictionary, string member, Func<JsValue, T> convert)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        return value.IsUndefined ? null : IdlMarshal.ToSequence(realm, value, convert);
    }

    private static bool? OptionalBoolean(JsRealm realm, JsObject? dictionary, string member)
    {
        var value = IdlMarshal.DictionaryMember(realm, dictionary, member);
        return value.IsUndefined ? null : JsValue.ToBoolean(value);
    }

    // (DOMString or SanitizerElementNamespace) and (DOMString or
    // SanitizerAttributeNamespace). An empty namespace means no namespace.
    private static SanitizerName ToName(JsRealm realm, JsValue value, string? defaultNamespace, string dictionaryType)
    {
        if (!value.IsObject && !value.IsNullish)
        {
            return new SanitizerName(IdlMarshal.ToDomString(realm, value), defaultNamespace);
        }

        var dictionary = IdlMarshal.ToDictionary(realm, value, dictionaryType);
        var name = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, dictionaryType, "name"));
        return new SanitizerName(name, ToNamespace(realm, IdlMarshal.DictionaryMember(realm, dictionary, "namespace"), defaultNamespace));
    }

    private static string? ToNamespace(JsRealm realm, JsValue value, string? defaultNamespace)
    {
        if (value.IsUndefined)
        {
            return defaultNamespace;
        }

        return value.IsNull || IdlMarshal.ToDomString(realm, value) is not { Length: > 0 } text ? null : text;
    }

    // (DOMString or SanitizerElementNamespaceWithAttributes).
    private static SanitizerElementRule ToElementRule(JsRealm realm, JsValue value)
    {
        const string DictionaryType = "SanitizerElementNamespaceWithAttributes";
        if (!value.IsObject && !value.IsNullish)
        {
            return new SanitizerElementRule(new SanitizerName(IdlMarshal.ToDomString(realm, value), Element.HtmlNamespace));
        }

        var dictionary = IdlMarshal.ToDictionary(realm, value, DictionaryType);
        var attributes = Sequence(realm, dictionary, "attributes", item => ToName(realm, item, null, "SanitizerAttributeNamespace"));
        var name = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, DictionaryType, "name"));
        var elementNamespace = ToNamespace(realm, IdlMarshal.DictionaryMember(realm, dictionary, "namespace"), Element.HtmlNamespace);
        var removeAttributes = Sequence(realm, dictionary, "removeAttributes", item => ToName(realm, item, null, "SanitizerAttributeNamespace"));
        return new SanitizerElementRule(new SanitizerName(name, elementNamespace))
        {
            Attributes = attributes,
            RemoveAttributes = removeAttributes,
        };
    }

    // (DOMString or SanitizerProcessingInstruction).
    private static string ToTarget(JsRealm realm, JsValue value)
    {
        if (!value.IsObject && !value.IsNullish)
        {
            return IdlMarshal.ToDomString(realm, value);
        }

        var dictionary = IdlMarshal.ToDictionary(realm, value, "SanitizerProcessingInstruction");
        return IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "SanitizerProcessingInstruction", "target"));
    }

    private static JsValue FromConfig(JsRealm realm, SanitizerConfig config)
    {
        var result = realm.NewOrdinaryObject();
        SetList(result, "attributes", config.Attributes, name => FromName(realm, name));
        SetBoolean(result, "comments", config.Comments);
        SetBoolean(result, "dataAttributes", config.DataAttributes);
        SetList(result, "elements", config.Elements, rule =>
        {
            var element = realm.NewOrdinaryObject();
            SetList(element, "attributes", rule.Attributes, name => FromName(realm, name));
            element.Set("name", JsValue.String(rule.Name.Name));
            element.Set("namespace", IdlMarshal.WrapString(rule.Name.Namespace));
            SetList(element, "removeAttributes", rule.RemoveAttributes, name => FromName(realm, name));
            return JsValue.Object(element);
        });
        SetBoolean(result, "javascriptURLs", config.JavascriptUrls);
        SetList(result, "processingInstructions", config.ProcessingInstructions, target => FromTarget(realm, target));
        SetList(result, "removeAttributes", config.RemoveAttributes, name => FromName(realm, name));
        SetList(result, "removeElements", config.RemoveElements, name => FromName(realm, name));
        SetList(result, "removeProcessingInstructions", config.RemoveProcessingInstructions, target => FromTarget(realm, target));
        SetList(result, "replaceWithChildrenElements", config.ReplaceWithChildrenElements, name => FromName(realm, name));
        return JsValue.Object(result);

        void SetList<T>(JsObject target, string member, List<T>? items, Func<T, JsValue> convert)
        {
            if (items is not null)
            {
                target.Set(member, NodeBindings.MakeArray(realm, items.ConvertAll(item => convert(item))));
            }
        }

        static void SetBoolean(JsObject target, string member, bool? value)
        {
            if (value is { } known)
            {
                target.Set(member, JsValue.Boolean(known));
            }
        }
    }

    private static JsValue FromName(JsRealm realm, SanitizerName name)
    {
        var result = realm.NewOrdinaryObject();
        result.Set("name", JsValue.String(name.Name));
        result.Set("namespace", IdlMarshal.WrapString(name.Namespace));
        return JsValue.Object(result);
    }

    private static JsValue FromTarget(JsRealm realm, string target)
    {
        var result = realm.NewOrdinaryObject();
        result.Set("target", JsValue.String(target));
        return JsValue.Object(result);
    }
}
