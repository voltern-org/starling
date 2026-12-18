// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Trusted Types §2.2.4 <c>TrustedHTMLParserOptions</c>: parser
/// options that a policy created. They never change.</summary>
/// <param name="runScripts">Whether the parser runs scripts.</param>
/// <param name="sanitizer">The holder of the sanitizer configuration. Null means no sanitization.</param>
internal sealed class TrustedHtmlParserOptions(bool runScripts, Sanitizer? sanitizer)
{
    public bool RunScripts { get; } = runScripts;

    public Sanitizer? Sanitizer { get; } = sanitizer;
}

/// <summary>The options of an HTML insertion or streaming method: a
/// <c>SetHTMLOptions</c> or <c>SetHTMLUnsafeOptions</c> dictionary, or a
/// <c>TrustedHTMLParserOptions</c> object.</summary>
internal abstract record HtmlParserOptions
{
    private HtmlParserOptions()
    {
    }

    public sealed record Trusted(TrustedHtmlParserOptions Options) : HtmlParserOptions;

    /// <summary>An options dictionary.</summary>
    /// <param name="RunScripts">The <c>runScripts</c> member, false when it does not exist.</param>
    /// <param name="Sanitizer">The <c>sanitizer</c> member. Null when it does not exist.</param>
    public sealed record Dictionary(bool RunScripts, SanitizerInput? Sanitizer) : HtmlParserOptions
    {
        /// <summary>Trusted Types "needs vetting": the options run scripts, or
        /// have a sanitizer that is not an empty configuration.</summary>
        public bool NeedsVetting =>
            RunScripts || Sanitizer is not (null or SanitizerInput.Configuration { Config.IsEmpty: true });
    }

    /// <summary>Whether the parser runs scripts with these options.</summary>
    public bool RunsScripts => this switch
    {
        Trusted trusted => trusted.Options.RunScripts,
        Dictionary dictionary => dictionary.RunScripts,
        _ => throw new System.Diagnostics.UnreachableException(),
    };

    /// <summary>The IDL conversion of <c>SetHTMLOptions</c>, which has no <c>runScripts</c>.</summary>
    public static Dictionary FromSafe(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "SetHTMLOptions");
        return new Dictionary(RunScripts: false, SanitizerBindings.ToInput(realm, IdlMarshal.DictionaryMember(realm, dictionary, "sanitizer")));
    }

    /// <summary>The IDL conversion of <c>(SetHTMLUnsafeOptions or TrustedHTMLParserOptions)</c>.</summary>
    public static HtmlParserOptions FromUnsafe(JsRealm realm, JsValue value) =>
        IdlInterfaces.Unwrap<TrustedHtmlParserOptions>(value) is { } trusted ? new Trusted(trusted) : FromUnsafeDictionary(realm, value);

    /// <summary>The IDL conversion of <c>(ParseHTMLUnsafeOptions or
    /// TrustedHTMLParserOptions)</c>. <c>ParseHTMLUnsafeOptions</c> has no <c>runScripts</c>.</summary>
    public static HtmlParserOptions FromParseUnsafe(JsRealm realm, JsValue value)
    {
        if (IdlInterfaces.Unwrap<TrustedHtmlParserOptions>(value) is { } trusted)
        {
            return new Trusted(trusted);
        }

        var dictionary = IdlMarshal.ToDictionary(realm, value, "ParseHTMLUnsafeOptions");
        return new Dictionary(RunScripts: false, SanitizerBindings.ToInput(realm, IdlMarshal.DictionaryMember(realm, dictionary, "sanitizer")));
    }

    /// <summary>The IDL conversion of <c>SetHTMLUnsafeOptions</c>.</summary>
    public static Dictionary FromUnsafeDictionary(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "SetHTMLUnsafeOptions");
        var runScripts = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "runScripts"));
        return new Dictionary(runScripts, SanitizerBindings.ToInput(realm, IdlMarshal.DictionaryMember(realm, dictionary, "sanitizer")));
    }

    /// <summary>HTML §8.6.4 "get a sanitizer config from options". Null means
    /// the parser does not sanitize.</summary>
    /// <exception cref="JsThrow">A TypeError: the sanitizer configuration is not valid.</exception>
    public ParserSanitizer? ParserSanitizer(JsRealm realm, bool safe) => this switch
    {
        Trusted trusted => trusted.Options.Sanitizer?.Snapshot(),
        Dictionary dictionary => SanitizerBindings.ForParser(realm, dictionary.Sanitizer, safe),
        _ => throw new System.Diagnostics.UnreachableException(),
    };
}

/// <summary>What a legacy HTML sink parses, after the Trusted Types checks.</summary>
/// <param name="Html">The compliant markup.</param>
/// <param name="Sanitizer">The configuration that the parser sanitizes with. Null means no sanitization.</param>
/// <param name="RunScripts">Whether the scripts of the markup run when the sink inserts them.</param>
internal readonly record struct LegacyMarkup(string Html, ParserSanitizer? Sanitizer, bool RunScripts);

/// <summary>Trusted Types for parser options: <c>createParserOptions</c> of a
/// policy, and "get Trusted Type compliant parser options" at the HTML
/// insertion and streaming sinks.</summary>
internal static class TrustedParserOptions
{
    private const string TypeName = "TrustedHTMLParserOptions";

    // The createParserOptions callback of each policy that has one.
    private static readonly ConditionalWeakTable<TrustedTypePolicy, JsObject> Callbacks = [];

    internal static void Install(JsRealm realm)
    {
        IdlInterfaces.Define<TrustedHtmlParserOptions>(realm, TypeName, null);
        var policy = IdlInterfaces.ExistingPrototype(realm, "TrustedTypePolicy");

        // Trusted Types §3.2 "create a Trusted Type" for TrustedHTMLParserOptions.
        IdlInterfaces.Operation(realm, policy, "createParserOptions", 0, (receiver, args) =>
        {
            var self = IdlMarshal.Receiver<TrustedTypePolicy>(realm, receiver, "TrustedTypePolicy", "createParserOptions");
            var options = HtmlParserOptions.FromUnsafeDictionary(realm, IdlMarshal.Argument(args, 0));
            if (!Callbacks.TryGetValue(self, out var callback))
            {
                throw new JsThrow(realm.NewTypeError($"Policy '{self.Name}' has no createParserOptions callback."));
            }

            var callArgs = new JsValue[Math.Max(args.Length, 1)];
            callArgs[0] = CallbackArgument(realm, options);
            for (var i = 1; i < args.Length; i++)
            {
                callArgs[i] = args[i];
            }

            var value = AbstractOperations.Call(realm.ActiveVm, JsValue.Object(callback), JsValue.Undefined, callArgs);
            if (value.IsNullish)
            {
                throw new JsThrow(realm.NewTypeError($"The createParserOptions callback of policy '{self.Name}' returned no options."));
            }

            return IdlInterfaces.Wrap(realm, FromPolicyValue(realm, value));
        });
    }

    /// <summary>
    /// Trusted Types §3.4 "get Trusted Type compliant input" for an HTML
    /// insertion sink: the markup to parse and the options to parse it with.
    /// A string passes without <c>createHTML</c> when the compliant options
    /// are <c>TrustedHTMLParserOptions</c>, from the caller or from the
    /// default policy.
    /// </summary>
    /// <exception cref="JsThrow">A TypeError when an enforced policy refuses
    /// the markup or the options, or the exception that a policy threw.</exception>
    internal static (string Html, HtmlParserOptions Options) CompliantInput(JsRealm realm, SinkInput input, HtmlParserOptions options, string sink)
    {
        var compliant = Compliant(realm, options, throwIfMissing: false, optionsFromAuthor: true, sink);
        return (CompliantMarkup(realm, input, compliant, sink), compliant);
    }

    /// <summary>
    /// Trusted Types §3.4 "get Trusted Type compliant input" for a legacy sink,
    /// such as <c>innerHTML</c>. The sink makes the options itself, so a
    /// default policy can change them but nothing has to vet them. An XML
    /// document always checks the markup, and its parser has no options.
    /// </summary>
    /// <param name="realm">The realm of the sink.</param>
    /// <param name="input">The markup that the sink received.</param>
    /// <param name="document">The node document of the receiver.</param>
    /// <param name="runScripts">The <c>runScripts</c> member that the sink gives its options.</param>
    /// <param name="sink">The sink name, such as <c>Element innerHTML</c>.</param>
    /// <exception cref="JsThrow">A TypeError when an enforced policy refuses
    /// the markup or the options, or the exception that a policy threw.</exception>
    internal static LegacyMarkup CompliantLegacyInput(JsRealm realm, SinkInput input, Document? document, bool runScripts, string sink)
    {
        HtmlParserOptions options = new HtmlParserOptions.Dictionary(runScripts, Sanitizer: null);
        if (document is not { IsHtml: false })
        {
            options = Compliant(realm, options, throwIfMissing: false, optionsFromAuthor: false, sink);
        }

        var html = CompliantMarkup(realm, input, options, sink);
        return new LegacyMarkup(html, options.ParserSanitizer(realm, safe: false), options.RunsScripts);
    }

    // A string passes without createHTML when the compliant options are TrustedHTMLParserOptions.
    private static string CompliantMarkup(JsRealm realm, SinkInput input, HtmlParserOptions compliant, string sink) =>
        input.Trusted is not null || compliant is HtmlParserOptions.Trusted
            ? input.Text
            : TrustedTypeSinks.Compliant(realm, TrustedTypeKind.Html, input.Text, sink);

    /// <summary>Keeps the <c>createParserOptions</c> member of the options
    /// that <paramref name="policy"/> was created with.</summary>
    internal static void SetCallback(TrustedTypePolicy policy, JsObject callback) => Callbacks.AddOrUpdate(policy, callback);

    /// <summary>
    /// Trusted Types §3.6 "get Trusted Type compliant parser options". Returns
    /// <paramref name="input"/> when no policy has to vet it, else the options
    /// that the default policy's <c>createParserOptions</c> gives.
    /// </summary>
    /// <param name="realm">The realm of the sink.</param>
    /// <param name="input">The options that the sink received.</param>
    /// <param name="throwIfMissing">True for a sink that cannot check its
    /// markup before it parses, such as a stream: the default policy must then
    /// have <c>createParserOptions</c>.</param>
    /// <param name="optionsFromAuthor">False when the sink made the options
    /// itself: they then need no vetting.</param>
    /// <param name="sink">The sink name, such as <c>Element streamHTMLUnsafe</c>.</param>
    /// <exception cref="JsThrow">A TypeError when an enforced policy refuses
    /// the options, or the exception that the default policy threw.</exception>
    internal static HtmlParserOptions Compliant(JsRealm realm, HtmlParserOptions input, bool throwIfMissing, bool optionsFromAuthor, string sink)
    {
        if (input is not HtmlParserOptions.Dictionary dictionary
            || TrustedTypeSinks.FactoryOf(realm) is not { } factory
            || !factory.RequiresTrustedTypes(includeReportOnly: true))
        {
            return input;
        }

        var requirePolicy = throwIfMissing || (optionsFromAuthor && dictionary.NeedsVetting);
        if (factory.DefaultPolicy is not { } policy || !Callbacks.TryGetValue(policy, out var callback))
        {
            return requirePolicy ? Unvetted(realm, factory, input, sink) : input;
        }

        var value = AbstractOperations.Call(realm.ActiveVm, JsValue.Object(callback), JsValue.Undefined,
            [CallbackArgument(realm, dictionary), JsValue.String(TypeName), JsValue.String(sink)]);
        return value.IsNullish
            ? Unvetted(realm, factory, input, sink)
            : new HtmlParserOptions.Trusted(FromPolicyValue(realm, value));
    }

    // Reports the violation. A report-only policy lets the options through.
    private static HtmlParserOptions Unvetted(JsRealm realm, TrustedTypePolicyFactory factory, HtmlParserOptions input, string sink) =>
        factory.MismatchedString("", sink) is not null
            ? input
            : throw new JsThrow(realm.NewTypeError($"Failed to execute '{sink}': This document requires '{TypeName}'."));

    // Trusted Types "create a parser options callback argument".
    private static JsValue CallbackArgument(JsRealm realm, HtmlParserOptions.Dictionary options)
    {
        var argument = realm.NewOrdinaryObject();
        argument.Set("runScripts", JsValue.Boolean(options.RunScripts));
        if (options.Sanitizer is { } sanitizer)
        {
            argument.Set("sanitizer", IdlInterfaces.Wrap(realm, SanitizerBindings.Configure(realm, sanitizer, permissiveDefaults: true)));
        }

        return JsValue.Object(argument);
    }

    // The options that a createParserOptions callback returned. The callback
    // decides whether scripts run, also against what the caller asked for.
    private static TrustedHtmlParserOptions FromPolicyValue(JsRealm realm, JsValue value)
    {
        var options = HtmlParserOptions.FromUnsafeDictionary(realm, value);
        var sanitizer = options.Sanitizer is { } input ? SanitizerBindings.Configure(realm, input, permissiveDefaults: true) : null;
        return new TrustedHtmlParserOptions(options.RunScripts, sanitizer);
    }
}
