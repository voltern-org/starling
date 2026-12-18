// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Trusted Types enforcement at injection sinks. Every sink that takes a
/// <c>TrustedHTML</c>, <c>TrustedScript</c> or <c>TrustedScriptURL</c>, or a
/// string in its place, gets its text here: a value of the required type gives
/// its own data, and any other value goes through "get Trusted Type compliant
/// string", which throws <c>TypeError</c> when an enforced policy refuses it.
/// </summary>
internal static class TrustedTypeSinks
{
    private static readonly ConditionalWeakTable<JsRealm, Registration> Registrations = [];

    private sealed record Registration(TrustedTypePolicyFactory Factory, Func<string, string, bool> IsEventHandler);

    /// <summary>Makes <paramref name="factory"/> the <c>trustedTypes</c> state
    /// of <paramref name="realm"/>'s global, and makes <c>eval</c> run the code
    /// of a <c>TrustedScript</c>.</summary>
    public static void Install(JsRealm realm, TrustedTypePolicyFactory factory)
    {
        Registrations.AddOrUpdate(realm, new Registration(factory, (ns, name) => EventHandlers.IsContentAttribute(realm, ns, name)));
        realm.HostGetCodeForEval = static value => IdlInterfaces.Unwrap<TrustedScript>(JsValue.Object(value))?.Data;
    }

    /// <summary>The <c>trustedTypes</c> state of <paramref name="realm"/>'s global, or null when it has none.</summary>
    public static TrustedTypePolicyFactory? FactoryOf(JsRealm realm) =>
        Registrations.TryGetValue(realm, out var registration) ? registration.Factory : null;

    /// <summary>Whether a name is an event handler content attribute in <paramref name="realm"/>.</summary>
    public static Func<string, string, bool> EventHandlerTest(JsRealm realm) =>
        Registrations.TryGetValue(realm, out var registration) ? registration.IsEventHandler : (ns, name) => EventHandlers.IsContentAttribute(realm, ns, name);

    /// <summary>A <c>(TrustedHTML or DOMString)</c> sink value.</summary>
    public static string Html(JsRealm realm, JsValue value, string sink) =>
        IdlInterfaces.Unwrap<TrustedHtml>(value) is { } trusted
            ? trusted.Data
            : Compliant(realm, TrustedTypeKind.Html, IdlMarshal.ToDomString(realm, value), sink);

    /// <summary>The IDL conversion of one <c>(TrustedHTML or DOMString)</c>
    /// value of a variadic sink, which checks the joined values once.</summary>
    public static SinkInput ToHtmlInput(JsRealm realm, JsValue value) =>
        IdlInterfaces.Unwrap<TrustedHtml>(value) is { } trusted ? SinkInput.Of(trusted) : SinkInput.Of(IdlMarshal.ToDomString(realm, value));

    /// <summary>The IDL conversion of one <c>(TrustedHTML or
    /// [LegacyNullToEmptyString] DOMString)</c> value, before the sink check.</summary>
    public static SinkInput ToHtmlInputNullAsEmpty(JsRealm realm, JsValue value) =>
        value.IsNull ? SinkInput.Of("") : ToHtmlInput(realm, value);

    /// <summary>A <c>(TrustedHTML or [LegacyNullToEmptyString] DOMString)</c> sink value.</summary>
    public static string HtmlNullAsEmpty(JsRealm realm, JsValue value, string sink) =>
        IdlInterfaces.Unwrap<TrustedHtml>(value) is { } trusted
            ? trusted.Data
            : Compliant(realm, TrustedTypeKind.Html, value.IsNull ? "" : IdlMarshal.ToDomString(realm, value), sink);

    /// <summary>A <c>(TrustedScript or DOMString)</c> sink value.</summary>
    public static string Script(JsRealm realm, JsValue value, string sink) =>
        IdlInterfaces.Unwrap<TrustedScript>(value) is { } trusted
            ? trusted.Data
            : Compliant(realm, TrustedTypeKind.Script, IdlMarshal.ToDomString(realm, value), sink);

    /// <summary>A <c>(TrustedScriptURL or USVString)</c> sink value.</summary>
    public static string ScriptUrl(JsRealm realm, JsValue value, string sink) =>
        IdlInterfaces.Unwrap<TrustedScriptUrl>(value) is { } trusted
            ? trusted.Data
            : Compliant(realm, TrustedTypeKind.ScriptUrl, IdlMarshal.ToUsvString(realm, value), sink);

    /// <summary>The sink value of an element property in the sink table, for a
    /// property whose IDL type is a plain string. With <paramref name="nullAsEmpty"/>,
    /// null converts to the empty string, as for <c>[LegacyNullToEmptyString]</c>
    /// and nullable string properties.</summary>
    public static string Property(JsRealm realm, Element element, string property, JsValue value, bool nullAsEmpty)
    {
        if (TrustedTypeSinkTable.ForProperty(element.LocalName, property, element.Namespace) is not { } sink)
        {
            throw new InvalidOperationException($"{property} is not a Trusted Types sink of {element.LocalName}.");
        }

        if (nullAsEmpty && value.IsNull)
        {
            return Compliant(realm, sink.Kind, "", sink.Name);
        }

        return sink.Kind switch
        {
            TrustedTypeKind.Html => Html(realm, value, sink.Name),
            TrustedTypeKind.Script => Script(realm, value, sink.Name),
            _ => ScriptUrl(realm, value, sink.Name),
        };
    }

    /// <summary>The text that the <c>text</c>, <c>textContent</c> or
    /// <c>innerText</c> setter of an HTML <c>script</c> element writes: checked
    /// as a <c>TrustedScript</c> sink, then kept as the element's [[ScriptText]].</summary>
    public static string ScriptText(JsRealm realm, Element script, string property, JsValue value, bool nullAsEmpty)
    {
        var text = Property(realm, script, property, value, nullAsEmpty);
        ScriptTextSlot.Set(script, text);
        return text;
    }

    /// <summary>Whether <paramref name="childText"/> is the [[ScriptText]] of
    /// <paramref name="script"/>, so it runs without a Trusted Types check.</summary>
    public static bool MatchesScriptText(Element script, string childText) =>
        string.Equals(ScriptTextSlot.Get(script), childText, StringComparison.Ordinal);

    /// <summary>Trusted Types "prepare the script text" for an inline HTML
    /// <c>script</c> about to run: the text to run, or null when it must not
    /// run. Text that differs from the element's [[ScriptText]] passes the
    /// <c>TrustedScript</c> check, so text nodes that script added cannot bypass it.</summary>
    public static string? PrepareScriptText(JsRealm realm, Element script, string childText)
    {
        if (MatchesScriptText(script, childText) || !Registrations.TryGetValue(realm, out var registration))
        {
            return childText;
        }

        string? text;
        try
        {
            text = registration.Factory.CompliantString(TrustedTypeKind.Script, childText, "HTMLScriptElement text");
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(realm, ex.Value, ex, "Uncaught");
            return null;
        }

        if (text is not null)
        {
            ScriptTextSlot.Set(script, text);
        }

        return text;
    }

    /// <summary>Trusted Types "should navigation request of type be blocked by
    /// Trusted Types?" for a <c>javascript:</c> URL: the URL to run, which the
    /// default policy may have rewritten, or null when it must not run.</summary>
    public static string? JavaScriptUrl(JsRealm realm, string url)
    {
        if (!Registrations.TryGetValue(realm, out var registration) || !registration.Factory.RequiresTrustedTypes(includeReportOnly: true))
        {
            return url;
        }

        const string Sink = "Location href";
        var source = url["javascript:".Length..];
        string? converted;
        try
        {
            converted = registration.Factory.CompliantString(TrustedTypeKind.Script, source, Sink);
        }
        catch (JsThrow)
        {
            converted = registration.Factory.MismatchedString(source, Sink);
        }

        if (converted is null)
        {
            return null;
        }

        return Url.UrlParser.Parse("javascript:" + converted) is { IsOk: true } parsed ? parsed.Value.ToString() : null;
    }

    /// <summary>The IDL conversion of a <c>(TrustedType or DOMString)</c>
    /// attribute value, before the attribute that receives it is known.</summary>
    public static SinkInput ToAttributeInput(JsRealm realm, JsValue value) =>
        IdlInterfaces.Unwrap<TrustedValue>(value) is { } trusted ? SinkInput.Of(trusted) : SinkInput.Of(IdlMarshal.ToDomString(realm, value));

    /// <summary>The IDL conversion of a <c>(DOMString or TrustedScriptURL)</c>
    /// value, before the attribute that receives it is known.</summary>
    public static SinkInput ToScriptUrlInput(JsRealm realm, JsValue value) =>
        IdlInterfaces.Unwrap<TrustedScriptUrl>(value) is { } trusted ? SinkInput.Of(trusted) : SinkInput.Of(IdlMarshal.ToDomString(realm, value));

    /// <summary>Trusted Types "get Trusted Types-compliant attribute value":
    /// the text to store in attribute <paramref name="localName"/> of
    /// <paramref name="element"/>, in <paramref name="attributeNamespace"/>,
    /// where null or empty means none. An attribute that is not a sink takes the
    /// input as it is.</summary>
    public static string AttributeValue(JsRealm realm, Element element, string localName, string? attributeNamespace, SinkInput input)
    {
        if (TrustedTypeSinkTable.ForAttribute(element.LocalName, localName, element.Namespace, attributeNamespace, EventHandlerTest(realm)) is not { } sink
            || input.Trusted?.Kind == sink.Kind)
        {
            return input.Text;
        }

        return Compliant(realm, sink.Kind, input.Text, sink.Name);
    }

    /// <summary>DOM "set an attribute" for <paramref name="attr"/> on
    /// <paramref name="element"/>: gives the attribute the value that passes the
    /// Trusted Types check of its name.</summary>
    public static void CheckAttributeNode(JsRealm realm, Element element, AttrNode attr)
    {
        var verified = AttributeValue(realm, element, attr.LocalName, attr.Namespace, SinkInput.Of(attr.Value));
        if (!ReferenceEquals(verified, attr.Value) && (attr.OwnerElement is null || ReferenceEquals(attr.OwnerElement, element)))
        {
            attr.Value = verified;
        }
    }

    /// <summary>DOM "set an existing attribute value": the value
    /// <paramref name="attr"/> takes, which passes the Trusted Types check of its
    /// name when it belongs to an element.</summary>
    public static string ExistingAttributeValue(JsRealm realm, AttrNode attr, string value) =>
        attr.OwnerElement is { } element ? AttributeValue(realm, element, attr.LocalName, attr.Namespace, SinkInput.Of(value)) : value;

    /// <summary>Trusted Types "get Trusted Type compliant string" for an input
    /// that is not of the <paramref name="expected"/> type.</summary>
    /// <exception cref="JsThrow">A <c>TypeError</c> when an enforced policy refuses the input.</exception>
    public static string Compliant(JsRealm realm, TrustedTypeKind expected, string input, string sink)
    {
        if (!Registrations.TryGetValue(realm, out var registration))
        {
            return input;
        }

        return registration.Factory.CompliantString(expected, input, sink)
            ?? throw new JsThrow(realm.NewTypeError(
                $"Failed to set '{sink}': This document requires '{TrustedTypeSinkTable.TypeName(expected)}' assignment."));
    }
}

/// <summary>The IDL value of a Trusted Types union before the sink check: a
/// trusted value and its data, or a string.</summary>
internal readonly struct SinkInput
{
    private SinkInput(TrustedValue? trusted, string text)
    {
        Trusted = trusted;
        Text = text;
    }

    /// <summary>Null for a string.</summary>
    public TrustedValue? Trusted { get; }

    public string Text { get; }

    public static SinkInput Of(TrustedValue trusted) => new(trusted, trusted.Data);

    public static SinkInput Of(string text) => new(null, text);
}
