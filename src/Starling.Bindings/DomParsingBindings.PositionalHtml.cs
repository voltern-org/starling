// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Dom.Svg;
using Starling.Html.TreeBuilder;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomParsingBindings
{
    private enum Position { Unknown, Append, Prepend, Before, After, Replace }

    private static readonly string[] UnsupportedFilters =
    [
        "attributes", "comments", "dataAttributes", "elements", "javascriptURLs", "processingInstructions",
        "removeAttributes", "removeProcessingInstructions", "replaceWithChildrenElements",
    ];

    internal static void InstallPositionalHtml(JsRealm realm)
    {
        Install<Element>("Element");
        Install<ShadowRoot>("ShadowRoot");
        Install<CharacterData>("CharacterData");

        void Install<T>(string iface) where T : Node
        {
            var prototype = IdlInterfaces.ExistingPrototype(realm, iface);
            if (typeof(T) != typeof(CharacterData))
            {
                Pair("appendHTML", Position.Append, iface);
                Pair("prependHTML", Position.Prepend, iface);
            }

            if (typeof(T) != typeof(ShadowRoot))
            {
                Pair("beforeHTML", Position.Before, "Node");
                Pair("afterHTML", Position.After, "Node");
                Pair("replaceWithHTML", Position.Replace, "Node");
            }

            void Pair(string name, Position position, string sinkInterface)
            {
                Register(name, null);
                Register(name + "Unsafe", $"{sinkInterface} {name}Unsafe");

                void Register(string operation, string? sink)
                {
                    IdlInterfaces.Operation(realm, prototype, operation, 1, (receiver, args) =>
                    {
                        var node = IdlMarshal.Receiver<T>(realm, receiver, iface, operation);
                        IdlMarshal.RequireArguments(realm, args, 1, iface, operation);
                        InsertHtml(realm, node, position, sink, args);
                        return JsValue.Undefined;
                    });
                }
            }
        }
    }

    // HTML §8.5.2: convert both arguments before policy callbacks, which can move the receiver.
    private static void InsertHtml(JsRealm realm, Node node, Position position, string? sink, JsValue[] args)
    {
        var input = sink is null ? SinkInput.Of(IdlMarshal.ToDomString(realm, args[0])) : TrustedTypeSinks.ToHtmlInput(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), sink is null ? "SetHTMLOptions" : "SetHTMLUnsafeOptions");
        var runScripts = sink is not null && JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "runScripts"));
        var sanitizer = IdlMarshal.DictionaryMember(realm, options, "sanitizer");
        var remove = RemovedElements(realm, sanitizer);
        var html = sink is not null && input.Trusted is null
            ? TrustedTypeSinks.Compliant(realm, TrustedTypeKind.Html, input.Text, sink)
            : input.Text;

        var parent = position is Position.Append or Position.Prepend
            ? node is HtmlTemplateElement template ? template.Content : node
            : node.ParentNode;
        if (parent is null)
        {
            return;
        }

        var context = parent switch
        {
            ShadowRoot shadow => shadow.Host,
            HtmlTemplateElement.TemplateContents contents => contents.Host,
            Element element and not HtmlTemplateElement and not { Namespace: Element.HtmlNamespace, LocalName: "html" } => element,
            _ => throw DomException.Create("HierarchyRequestError", "The parent does not support positional HTML insertion."),
        };
        if (sink is null && context is { Namespace: Element.HtmlNamespace or SvgElement.SvgNamespace, LocalName: "script" })
        {
            return;
        }

        var reference = position switch
        {
            Position.Append => null,
            Position.Prepend => parent.FirstChild,
            Position.After => node.NextSibling,
            _ => node,
        };
        using var reactions = new CustomElementReactionScope(parent);
        // The filters below run after the parser. A template they remove must not patch the fragment first.
        var sanitizes = sink is null || (!sanitizer.IsUndefined && !sanitizer.IsObject);
        var removesTemplates = sanitizes || remove?.Contains((Element.HtmlNamespace, "template")) == true;

        // A declarative root can attach directly to the live context before a post-parse filter sees it.
        var fragment = HtmlTreeBuilder.ParseFragment(html, context, parent.OwnerDocument ?? new Document(),
            scriptingEnabled: false, allowDeclarativeShadowRoots: sink is not null && sanitizer.IsUndefined,
            allowContentPatching: !removesTemplates);
        if (remove is not null)
        {
            FilterChildren(fragment, remove);
        }

        if (sanitizes)
        {
            PasteSanitizer.Sanitize(fragment);
        }

        // Without trusted parser options, never authorize script execution under enforcement.
        if (!runScripts || TrustedTypeSinks.FactoryOf(realm)?.RequiresTrustedTypes(includeReportOnly: false) == true)
        {
            foreach (var descendant in fragment.ShadowIncludingDescendants())
            {
                if (descendant is Element { LocalName: "script" } script)
                {
                    script.ScriptAlreadyStarted = true;
                }
            }
        }

        if (position == Position.Replace)
        {
            parent.ReplaceChild(fragment, node);
        }
        else
        {
            parent.InsertBefore(fragment, reference);
        }
    }

    private static HashSet<(string Namespace, string Name)>? RemovedElements(JsRealm realm, JsValue sanitizer)
    {
        if (!sanitizer.IsObject)
        {
            if (!sanitizer.IsUndefined && IdlMarshal.ToDomString(realm, sanitizer) != "default")
            {
                throw new JsThrow(realm.NewTypeError("Invalid sanitizer preset."));
            }

            return null;
        }

        var config = sanitizer.AsObject;
        // Never silently discard a requested restriction on an unsafe sink.
        foreach (var member in UnsupportedFilters)
        {
            if (!IdlMarshal.DictionaryMember(realm, config, member).IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError($"Unsupported sanitizer option '{member}'."));
            }
        }

        var names = IdlMarshal.DictionaryMember(realm, config, "removeElements");
        if (names.IsUndefined)
        {
            return null;
        }

        var elements = IdlMarshal.ToSequence(realm, names, value =>
        {
            if (!value.IsObject)
            {
                return (Element.HtmlNamespace, IdlMarshal.ToDomString(realm, value));
            }

            var name = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, value.AsObject, "SanitizerElementNamespace", "name"));
            var ns = IdlMarshal.DictionaryMember(realm, value.AsObject, "namespace");
            return (ns.IsUndefined ? Element.HtmlNamespace : ns.IsNull ? "" : IdlMarshal.ToDomString(realm, ns), name);
        });
        return [.. elements];
    }

    private static void FilterChildren(Node parent, HashSet<(string Namespace, string Name)> remove)
    {
        var child = parent.FirstChild;
        while (child is not null)
        {
            var next = child.NextSibling;
            if (child is Element element && remove.Contains((element.Namespace, element.LocalName)))
            {
                parent.RemoveChild(child);
            }
            else if (child is Element)
            {
                FilterChildren(child is HtmlTemplateElement template ? template.Content : child, remove);
            }

            child = next;
        }
    }
}
