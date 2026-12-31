// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Dom;

/// <summary>DOM §4.9 custom element state of an element.</summary>
public enum CustomElementState : byte
{
    Uncustomized,
    Undefined,
    Failed,
    Precustomized,
    Custom,
}

// Resolve the common global registry lazily. HTML parsing can precede the
// window's installation. A scoped registry instead stays with its node.
internal readonly record struct CustomElementRegistryMode
{
    private static readonly object NoRegistry = new();
    private static readonly object PreserveNull = new();
    private readonly object? _value;

    private CustomElementRegistryMode(object value) => _value = value;

    public static CustomElementRegistryMode Global => default;
    public static CustomElementRegistryMode Null => new(NoRegistry);
    public static CustomElementRegistryMode KeepNull => new(PreserveNull);

    public ICustomElementHost? Scoped => _value as ICustomElementHost;

    public static CustomElementRegistryMode For(ICustomElementHost? host) =>
        host is { IsScoped: true } ? new(host) : Global;

    public ICustomElementHost? Resolve(Document? document) =>
        _value is null && document?.CustomElementHost is { IsScoped: false } global ? global : Scoped;

    public CustomElementRegistryMode ForClone(Document? source, CustomElementRegistryMode? fallback = null)
    {
        if (this == KeepNull || Scoped is not null)
        {
            return this;
        }

        return Resolve(source) is null ? fallback ?? Null : Global;
    }
}

internal static class CustomElementRegistries
{
    internal static CustomElementRegistryMode Inherited(Node? parent)
    {
        var mode = parent switch
        {
            Element element => element.RegistryMode,
            ShadowRoot shadow => shadow.RegistryMode,
            Document document => CustomElementRegistryMode.For(document.CustomElementHost),
            _ => CustomElementRegistryMode.Global,
        };
        return mode == CustomElementRegistryMode.KeepNull ? CustomElementRegistryMode.Null : mode;
    }

    internal static ICustomElementHost? Of(Node node) => Inherited(node).Resolve(node.OwnerDocument ?? node as Document);

    internal static CustomElementRegistryMode ForParser(Node parent) =>
        parent is HtmlTemplateElement or HtmlTemplateElement.TemplateContents
            ? CustomElementRegistryMode.Null : Inherited(parent);

    // Fragment parsing creates elements with the synchronous flag unset. The
    // DOM operation that requested the fragment invokes these reactions even
    // when the insertion target itself is disconnected.
    internal static void QueueFragmentUpgrades(DocumentFragment fragment)
    {
        if (fragment.OwnerDocument?.CustomElementReactionHost is not { HasDefinitions: true } host)
        {
            return;
        }

        using var scope = new CustomElementReactionScope(host);
        foreach (var node in fragment.ShadowIncludingDescendants())
        {
            if (node is Element { CustomElementState: CustomElementState.Undefined } element)
            {
                host.Created(element);
            }
        }
    }
}

/// <summary>
/// The custom element registry and reaction queues of a document's realm
/// (HTML §4.13). The bindings layer implements it; the DOM reports the tree
/// and attribute changes that queue reactions.
/// </summary>
/// <remarks>
/// <see cref="Connected"/> receives custom and undefined elements, so it can
/// queue a connectedCallback or try to upgrade. The other notifications receive
/// custom elements only.
/// </remarks>
internal interface ICustomElementHost
{
    bool IsScoped { get; }

    void Associate(Document document);

    bool NeedsConnectionSteps { get; }

    /// <summary>False until the first definition. Without one no element is
    /// custom or upgradable, so the tree walks are skipped.</summary>
    bool HasDefinitions { get; }

    /// <summary>Opens a [CEReactions] scope. Nested scopes share one element
    /// queue, so the reactions of a composite operation run once, when the
    /// outermost scope ends.</summary>
    void EnterReactionScope();

    /// <summary>Closes a scope and, at the outermost one, invokes the queued
    /// reactions.</summary>
    void LeaveReactionScope();

    void Connected(Element element);

    void Disconnected(Element element);

    void Adopted(Element element, Document oldDocument, Document newDocument);

    void AttributeChanged(Element element, AttrNode attribute, string? oldValue, string? newValue);

    /// <summary>An element was created without running its constructor. Queue its
    /// upgrade when a definition exists.</summary>
    void Created(Element element);

    /// <summary>DOM "move" step 22: a custom element moved within its tree.</summary>
    void Moved(Element element);

    /// <summary>Runs <paramref name="action"/> on a new element queue, so the
    /// reactions it causes run before it returns, even inside an outer
    /// [CEReactions] scope.</summary>
    void RunIsolated(Action action);

    /// <summary>True when "look up a custom element definition" finds a
    /// definition for the element's namespace, local name and is value.</summary>
    bool HasDefinitionFor(Element element);

    /// <summary>Runs a parser-created element's constructor before token
    /// attributes and insertion. Returns null if no definition applies.</summary>
    Element? TryConstructParserElement(Element element);

    /// <summary>True when the definition that applies to the element disables
    /// shadow roots.</summary>
    bool DisablesShadow(Element element);

    /// <summary>Queues formAssociatedCallback with the new form owner.</summary>
    void FormAssociated(Element element, Element? form);

    /// <summary>Queues formDisabledCallback with the new disabled state.</summary>
    void FormDisabled(Element element, bool disabled);

    /// <summary>Queues formResetCallback.</summary>
    void FormReset(Element element);
}

/// <summary>A [CEReactions] scope on the custom element host of a node's
/// document. A no-op when the document has no host.</summary>
internal readonly struct CustomElementReactionScope : IDisposable
{
    private readonly ICustomElementHost? _host;

    public CustomElementReactionScope(Node node)
    {
        _host = (node.OwnerDocument ?? node as Document)?.CustomElementReactionHost;
        _host?.EnterReactionScope();
    }

    public CustomElementReactionScope(ICustomElementHost host)
    {
        _host = host;
        _host?.EnterReactionScope();
    }

    public void Dispose() => _host?.LeaveReactionScope();
}

public static class CustomElementNames
{
    private static readonly FrozenSet<string> Reserved = FrozenSet.ToFrozenSet(
    [
        "annotation-xml", "color-profile", "font-face", "font-face-src",
        "font-face-uri", "font-face-format", "font-face-name", "missing-glyph",
    ], StringComparer.Ordinal);

    /// <summary>HTML §4.13.3 valid custom element name.</summary>
    public static bool IsValid(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name[0] is < 'a' or > 'z' || !name.Contains('-'))
        {
            return false;
        }

#if STARLING_BLOOD_ENGINE
        var verdict = Starling.Codecs.BloodNative.HtmlCustomName(name);
        if (verdict != 0)
        {
            return verdict == 1;
        }
#endif

        // DOM §1.4 valid element local name, branch for an ASCII alpha first
        // code point, plus "no ASCII upper alpha".
        foreach (var c in name)
        {
            if (c is (>= 'A' and <= 'Z') or '\0' or '/' or '>' or ' ' or '\t' or '\n' or '\f' or '\r')
            {
                return false;
            }
        }

        return !Reserved.Contains(name);
    }
}
