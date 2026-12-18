// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings.Streams;
using Starling.Dom;
using Starling.Html;
using Starling.Html.Sanitization;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class DomParsingBindings
{
    private static readonly (string Name, Position Position)[] StreamMethods =
    [
        ("streamHTML", Position.Set), ("streamAppendHTML", Position.Append), ("streamPrependHTML", Position.Prepend),
        ("streamBeforeHTML", Position.Before), ("streamAfterHTML", Position.After), ("streamReplaceWithHTML", Position.Replace),
    ];

    /// <summary>HTML §8.5.3 the HTML streaming methods.</summary>
    internal static void InstallStreamHtml(JsRealm realm) =>
        InstallHtmlMethods(realm, StreamMethods, requiredArguments: 0,
            (node, position, sink, args) => StreamHtml(realm, node, position, sink, args));

    // The Unsafe methods get Trusted Type compliant parser options first: a
    // stream cannot check its markup, so the default policy must vet the options.
    private static JsValue StreamHtml(JsRealm realm, Node node, Position position, string? sink, JsValue[] args)
    {
        var safe = sink is null;
        var optionsValue = IdlMarshal.Argument(args, 0);
        var options = sink is null
            ? HtmlParserOptions.FromSafe(realm, optionsValue)
            : TrustedParserOptions.Compliant(realm, HtmlParserOptions.FromUnsafe(realm, optionsValue), throwIfMissing: true, optionsFromAuthor: true, sink);

        var target = InsertionParent(node, position) ?? throw InvalidParent();
        var context = ParserContext(target, position);
        if (IsScript(context))
        {
            throw DomException.Create("NotSupportedError", "A script element does not support HTML streaming.");
        }

        // An invalid sanitizer configuration throws before the stream exists
        // and before the DOM changes.
        var sanitizer = options.ParserSanitizer(realm, safe);
        var reference = position switch
        {
            Position.Prepend => target.FirstChild,
            Position.Before => node,
            Position.After or Position.Replace => node.NextSibling,
            _ => null,
        };
        var streamSink = new HtmlStreamSink(realm, new HtmlStreamTarget(target, reference, context), sanitizer,
            runScripts: !safe && options.RunsScripts);

        using var reactions = new CustomElementReactionScope(target);
        if (position == Position.Set)
        {
            target.ReplaceAll(null);
        }
        else if (position == Position.Replace)
        {
            target.RemoveChild(node);
        }

        return IdlInterfaces.Wrap(realm, streamSink.Stream);
    }

    /// <summary>Where a stream inserts its nodes.</summary>
    /// <param name="Target">The element or document fragment that receives the nodes.</param>
    /// <param name="ReferenceChild">The child that the nodes go in front of. Null appends them.</param>
    /// <param name="Context">The parser context element of <paramref name="Target"/>.</param>
    private sealed record HtmlStreamTarget(Node Target, Node? ReferenceChild, Element Context);

    /// <summary>HTML "stream HTML": the <c>WritableStream</c> whose chunks a
    /// fragment parser inserts as it receives them.</summary>
    private sealed class HtmlStreamSink
    {
        private readonly JsRealm _realm;
        private readonly HtmlFragmentStream _parser;
        private JsValue? _writeError;
        private JsPromise? _closePromise;

        public HtmlStreamSink(JsRealm realm, HtmlStreamTarget target, ParserSanitizer? sanitizer, bool runScripts)
        {
            _realm = realm;
            _parser = new HtmlFragmentStream(new HtmlFragmentStreamInit
            {
                Target = target.Target,
                ReferenceChild = target.ReferenceChild,
                Context = target.Context,
                Sanitizer = sanitizer,
                RunScripts = runScripts,
                ReferenceChildInvalid = OnReferenceChildInvalid,
                Finished = OnFinished,
            });
            Stream = WritableStreamOps.CreateWritableStream(realm, static () => JsValue.Undefined, Write, Close, Abort,
                highWaterMark: 1, static _ => 1);
        }

        public WritableStream Stream { get; }

        private JsPromise Write(JsValue chunk)
        {
            string text;
            try
            {
                text = IdlMarshal.ToDomString(_realm, chunk);
            }
            catch (JsThrow ex)
            {
                _parser.Abort();
                return StreamPromises.RejectedWith(_realm, ex.Value);
            }

            try
            {
                _parser.Write(text);
            }
            catch (DomException ex)
            {
                _parser.Abort();
                return StreamPromises.RejectedWith(_realm, IdlMarshal.Translate(_realm, ex).Value);
            }

            return _writeError is { } error
                ? StreamPromises.RejectedWith(_realm, error)
                : StreamPromises.ResolvedWithUndefined(_realm);
        }

        // The promise settles when the parser has processed the end of its
        // input, which waits for a pending parsing-blocking script.
        private JsPromise Close()
        {
            var promise = StreamPromises.New(_realm);
            _closePromise = promise;
            try
            {
                _parser.Close();
            }
            catch (DomException ex)
            {
                _parser.Abort();
                _closePromise = null;
                StreamPromises.Reject(_realm, promise, IdlMarshal.Translate(_realm, ex).Value);
                return promise;
            }

            if (_parser.IsAborted)
            {
                OnFinished();
            }

            return promise;
        }

        private JsPromise Abort(JsValue reason)
        {
            _parser.Abort();
            return StreamPromises.ResolvedWithUndefined(_realm);
        }

        private void OnFinished()
        {
            if (_closePromise is { } closing)
            {
                _closePromise = null;
                StreamPromises.Resolve(_realm, closing, JsValue.Undefined);
            }
        }

        private void OnReferenceChildInvalid()
        {
            var error = DomExceptionBinding.Make(_realm, "HierarchyRequestError", "The reference child is no longer a child of the target.");
            _writeError = error;
            WritableStreamOps.WritableStreamDefaultControllerErrorIfNeeded(Stream.Controller, error);
            if (_closePromise is { } closing)
            {
                _closePromise = null;
                StreamPromises.Reject(_realm, closing, error);
            }
        }
    }
}
