// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Svg;
using Starling.Html.TreeBuilder;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomParsingBindings
{
    private enum Position { Unknown, Append, Prepend, Before, After, Replace, Set }

    private delegate JsValue HtmlMethod(Node node, Position position, string? sink, JsValue[] args);

    private static readonly (string Name, Position Position)[] InsertionMethods =
    [
        ("setHTML", Position.Set), ("appendHTML", Position.Append), ("prependHTML", Position.Prepend), ("beforeHTML", Position.Before),
        ("afterHTML", Position.After), ("replaceWithHTML", Position.Replace),
    ];

    /// <summary>HTML §8.5.2 the HTML insertion methods.</summary>
    internal static void InstallPositionalHtml(JsRealm realm) =>
        InstallHtmlMethods(realm, InsertionMethods, requiredArguments: 1, (node, position, sink, args) =>
        {
            InsertHtml(realm, node, position, sink, args);
            return JsValue.Undefined;
        });

    /// <summary>HTML §4.12.3 <c>HTMLTemplateElement.htmlFor</c>, which reflects
    /// the <c>for</c> attribute of a template that patches content. The WebRef
    /// snapshot that IdlGen reads does not have the member.</summary>
    internal static void InstallTemplateFor(JsRealm realm)
    {
        var members = new DeclarativeMembers(realm, "HTMLTemplateElement");
        if (members.Interface("HTMLTemplateElement"))
        {
            members.Str("htmlFor", "for");
        }
    }

    // Each method has a safe form and an Unsafe form, which is a Trusted Types
    // sink. The methods of NonDocumentTypeChildNode use the sink name "Node".
    private static void InstallHtmlMethods(JsRealm realm, (string Name, Position Position)[] methods, int requiredArguments, HtmlMethod method)
    {
        Install<Element>("Element");
        Install<ShadowRoot>("ShadowRoot");
        Install<CharacterData>("CharacterData");

        void Install<T>(string iface) where T : Node
        {
            var prototype = IdlInterfaces.ExistingPrototype(realm, iface);
            foreach (var (name, position) in methods)
            {
                var onChildNode = position is Position.Before or Position.After or Position.Replace;
                if (onChildNode ? typeof(T) == typeof(ShadowRoot) : typeof(T) == typeof(CharacterData))
                {
                    continue;
                }

                Register(name, null);
                Register(name + "Unsafe", $"{(onChildNode ? "Node" : iface)} {name}Unsafe");

                void Register(string operation, string? sink)
                {
                    IdlInterfaces.Operation(realm, prototype, operation, requiredArguments, (receiver, args) =>
                    {
                        var node = IdlMarshal.Receiver<T>(realm, receiver, iface, operation);
                        IdlMarshal.RequireArguments(realm, args, requiredArguments, iface, operation);
                        return method(node, position, sink, args);
                    });
                }
            }
        }
    }

    // HTML §8.5.2: convert both arguments before policy callbacks, which can move the receiver.
    private static void InsertHtml(JsRealm realm, Node node, Position position, string? sink, JsValue[] args)
    {
        var safe = sink is null;
        var html = safe ? IdlMarshal.ToDomString(realm, args[0]) : null;
        var input = safe ? default : TrustedTypeSinks.ToHtmlInput(realm, args[0]);
        HtmlParserOptions options = safe
            ? HtmlParserOptions.FromSafe(realm, IdlMarshal.Argument(args, 1))
            : HtmlParserOptions.FromUnsafe(realm, IdlMarshal.Argument(args, 1));
        if (sink is not null)
        {
            (html, options) = TrustedParserOptions.CompliantInput(realm, input, options, sink);
        }

        if (InsertionParent(node, position) is not { } parent)
        {
            return;
        }

        var context = ParserContext(parent, position);
        if (safe && IsScript(context))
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
        var sanitizer = options.ParserSanitizer(realm, safe);
        using var reactions = new CustomElementReactionScope(parent);
        var fragment = HtmlTreeBuilder.ParseFragmentForInsertion(html!, context, parent.OwnerDocument ?? new Document(),
            sanitizer, runScripts: !safe && options.RunsScripts, allowDeclarativeShadowRoots: true, registryShadow: parent as ShadowRoot);
        switch (position)
        {
            case Position.Set:
                parent.ReplaceAll(fragment);
                break;
            case Position.Replace:
                parent.ReplaceChild(fragment, node);
                break;
            default:
                parent.InsertBefore(fragment, reference);
                break;
        }
    }

    // HTML "target for HTML insertion" of a container method, and the parent
    // of the receiver of a child node method. Null when the receiver has no parent.
    private static Node? InsertionParent(Node node, Position position) =>
        position is Position.Before or Position.After or Position.Replace ? node.ParentNode
        : node is HtmlTemplateElement template ? template.Content
        : node;

    // HTML "parser context element" of a valid target. Only a method that
    // replaces all children takes an html element: a fragment parsed in the
    // context of html always has a head and a body.
    private static Element ParserContext(Node parent, Position position) => parent switch
    {
        ShadowRoot shadow => shadow.Host,
        HtmlTemplateElement.TemplateContents contents => contents.Host,
        HtmlTemplateElement => throw InvalidParent(),
        Element { Namespace: Element.HtmlNamespace, LocalName: "html" } html => position == Position.Set ? html : throw InvalidParent(),
        Element element => element,
        _ => throw InvalidParent(),
    };

    private static DomException InvalidParent() =>
        DomException.Create("HierarchyRequestError", "The parent does not support HTML insertion.");

    private static bool IsScript(Element context) =>
        context is { Namespace: Element.HtmlNamespace or SvgElement.SvgNamespace, LocalName: "script" };
}
