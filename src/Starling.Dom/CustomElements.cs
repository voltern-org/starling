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

// The parser's customelementregistry attribute keeps a null registry even
// when importing into a document with a global registry.
internal enum CustomElementRegistryMode : byte { Global, Null, KeepNull }

internal static class CustomElementRegistries
{
    internal static CustomElementRegistryMode Inherited(Node? parent) => parent is
        Element { RegistryMode: not CustomElementRegistryMode.Global }
        or ShadowRoot { RegistryMode: not CustomElementRegistryMode.Global }
            ? CustomElementRegistryMode.Null
            : CustomElementRegistryMode.Global;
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

    /// <summary>A clone was created without running its constructor; queue its
    /// upgrade when a definition exists.</summary>
    void Cloned(Element clone);

    /// <summary>DOM "move" step 22: a custom element moved within its tree.</summary>
    void Moved(Element element);

    /// <summary>Runs <paramref name="action"/> on a new element queue, so the
    /// reactions it causes run before it returns, even inside an outer
    /// [CEReactions] scope.</summary>
    void RunIsolated(Action action);

    /// <summary>True when "look up a custom element definition" finds a
    /// definition for the element's namespace, local name and is value.</summary>
    bool HasDefinitionFor(Element element);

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
        _host = (node.OwnerDocument ?? node as Document)?.CustomElementHost;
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
