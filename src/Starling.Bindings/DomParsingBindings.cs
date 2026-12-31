// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomParsingBindings
{
    private static partial JsValue DOMParserParseFromString(JsRealm realm, DomParser self, JsValue[] args)
    {
        var markup = TrustedTypeSinks.Html(realm, args[0], "DOMParser parseFromString");
        var keyword = IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 1));
        var type = DomParser.ParseType(keyword);
        if (type == DomParserSupportedType.Unknown)
        {
            throw new JsThrow(realm.NewTypeError($"'{keyword}' is not a valid value for enumeration DOMParserSupportedType."));
        }

        var document = DomParser.ParseFromString(markup, type);

        // The URL comes from the parser's relevant global, which can differ
        // from the realm of the method being called.
        var associated = self.AssociatedDocument;
        HtmlDetails.InheritTasks(document, associated);
        var parserRealm = WindowBinding.ActiveRealm(realm, associated) ?? realm;
        WindowBinding.SetParsedDocumentUrl(document, WindowBinding.UrlFor(parserRealm, associated));

        return JsValue.Object(DomWrappers.Wrap(realm, document));
    }

    // Web IDL overload resolution picks open(url, name, features) for three or
    // more arguments and open(unused1, unused2) otherwise.
    private static partial JsValue DocumentOpen(JsRealm realm, Document self, JsValue[] args)
    {
        if (args.Length < 3)
        {
            return IdlMarshal.Wrap(realm, self.Open());
        }

        IdlMarshal.ToUsvString(realm, args[0]);
        IdlMarshal.ToDomString(realm, args[1]);
        IdlMarshal.ToDomString(realm, args[2]);

        // HTML §8.4.1: a document that is not fully active throws. Otherwise
        // the window open steps run; Starling opens no new browsing contexts,
        // which the rules for choosing a navigable allow, so they return null.
        if (WindowBinding.ActiveRealm(realm, self) is null)
        {
            throw DomException.Create("InvalidAccessError", "The document is not fully active.");
        }

        return JsValue.Null;
    }

    private static partial JsValue DocumentWrite(JsRealm realm, Document self, JsValue[] args)
    {
        self.Write([WrittenMarkup(realm, args, "Document write")], lineFeed: false);
        return JsValue.Undefined;
    }

    private static partial JsValue DocumentWriteln(JsRealm realm, Document self, JsValue[] args)
    {
        self.Write([WrittenMarkup(realm, args, "Document writeln")], lineFeed: true);
        return JsValue.Undefined;
    }

    // HTML "document write steps": the arguments join into one string, which
    // the Trusted Types check sees whole unless every argument is a TrustedHTML.
    private static string WrittenMarkup(JsRealm realm, JsValue[] args, string sink)
    {
        var markup = new System.Text.StringBuilder();
        var allTrusted = true;
        foreach (var arg in args)
        {
            var input = TrustedTypeSinks.ToHtmlInput(realm, arg);
            allTrusted &= input.Trusted is not null;
            markup.Append(input.Text);
        }

        return allTrusted ? markup.ToString() : TrustedTypeSinks.Compliant(realm, Js.Hosting.TrustedTypeKind.Html, markup.ToString(), sink);
    }

    private static partial JsValue ElementGetHTML(JsRealm realm, Element self, JsValue[] args) =>
        JsValue.String(self.GetHTML(ToShadowRootSelection(realm, IdlMarshal.Argument(args, 0))));

    private static partial JsValue ShadowRootGetHTML(JsRealm realm, ShadowRoot self, JsValue[] args) =>
        JsValue.String(self.GetHTML(ToShadowRootSelection(realm, IdlMarshal.Argument(args, 0))));

    // Web IDL §3.2.17: GetHTMLOptions, members in lexicographic order.
    private static ShadowRootSelection ToShadowRootSelection(JsRealm realm, JsValue value)
    {
        var options = IdlMarshal.ToDictionary(realm, value, "GetHTMLOptions");
        var serializable = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "serializableShadowRoots"));
        var rootsValue = IdlMarshal.DictionaryMember(realm, options, "shadowRoots");
        var roots = new HashSet<ShadowRoot>(ReferenceEqualityComparer.Instance);
        if (!rootsValue.IsUndefined)
        {
            if (!rootsValue.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Failed to read the 'shadowRoots' property from 'GetHTMLOptions': The value is not iterable."));
            }

            var vm = realm.ActiveVm;
            var record = AbstractOperations.GetIterator(realm, vm, rootsValue);
            while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
            {
                roots.Add(DomWrappers.UnwrapNode(AbstractOperations.IteratorValue(vm, step)) as ShadowRoot
                    ?? throw new JsThrow(realm.NewTypeError("Failed to read the 'shadowRoots' property from 'GetHTMLOptions': A member is not of type 'ShadowRoot'.")));
            }
        }

        return new ShadowRootSelection(serializable, roots);
    }

    /// <summary>HTML §8.5.2 static <c>Document.parseHTML()</c> and
    /// <c>Document.parseHTMLUnsafe()</c>. Generated extensions add no static
    /// operations, so this installs them on the Document interface object.</summary>
    internal static void InstallParseHtml(JsRealm realm)
    {
        var documentInterface = IdlInterfaces.InterfaceObject(realm, "Document");
        IdlInterfaces.Operation(realm, documentInterface, "parseHTML", 1, (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "Document", "parseHTML");
            var html = IdlMarshal.ToDomString(realm, args[0]);
            var options = HtmlParserOptions.FromSafe(realm, IdlMarshal.Argument(args, 1));
            return ParsedDocument(realm, html, options.ParserSanitizer(realm, safe: true));
        });
        IdlInterfaces.Operation(realm, documentInterface, "parseHTMLUnsafe", 1, (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "Document", "parseHTMLUnsafe");
            var input = TrustedTypeSinks.ToHtmlInput(realm, args[0]);
            var options = HtmlParserOptions.FromParseUnsafe(realm, IdlMarshal.Argument(args, 1));
            var (html, compliant) = TrustedParserOptions.CompliantInput(realm, input, options, "Document parseHTMLUnsafe");
            return ParsedDocument(realm, html, compliant.ParserSanitizer(realm, safe: false));
        });
    }

    private static JsValue ParsedDocument(JsRealm realm, string html, Html.Sanitization.ParserSanitizer? sanitizer)
    {
        var document = Document.ParseHTML(html, sanitizer);

        // A new Document's URL is about:blank. Its origin is that of the
        // current global's associated Document.
        WindowBinding.SetParsedDocumentUrl(document, "about:blank");
        return JsValue.Object(DomWrappers.Wrap(realm, document));
    }
}
