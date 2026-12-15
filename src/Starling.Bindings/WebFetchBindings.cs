// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Bindings.Streams;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using FetchCache = Starling.Net.Fetch.RequestCache;
using FetchCredentials = Starling.Net.Fetch.RequestCredentials;
using FetchMode = Starling.Net.Fetch.RequestMode;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>The <c>Request</c> and <c>Response</c> classes of the Fetch Standard (§5.4, §5.5).</summary>
internal static partial class WebFetchBindings
{
    private static readonly ConditionalWeakTable<FetchRequest, AbortSignalObject> Signals = [];

    /// <summary>The signal of a <c>Request</c>. Every <c>Request</c> has one.</summary>
    internal static AbortSignalObject Signal(FetchRequest request) =>
        Signals.TryGetValue(request, out var signal) ? signal : throw new InvalidOperationException("The request has no signal.");

    /// <summary>A new <c>Request</c> object for <paramref name="request"/>, with
    /// <paramref name="signal"/> as its signal and no body.</summary>
    internal static JsValue WrapRequest(JsRealm realm, FetchRequest request, AbortSignalObject signal)
    {
        Signals.Add(request, signal);
        return IdlInterfaces.Wrap(realm, request);
    }

    private static partial Func<FetchRequest> ConstructRequest(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Request", "constructor");
        var request = CreateRequest(realm, args[0], IdlMarshal.Argument(args, 1), FetchBinding.ClientDocument(realm));
        return () => request;
    }

    /// <summary>The <c>new Request(input, init)</c> steps. Throws a TypeError
    /// for every invalid combination the standard lists.</summary>
    internal static FetchRequest CreateRequest(JsRealm realm, JsValue input, JsValue initValue, Document document)
    {
        var init = ReadRequestInit(realm, initValue);
        var baseUrl = document.BaseUrl;
        var origin = EnvironmentOrigins.Of(realm, document);
        var inputRequest = IdlInterfaces.Unwrap<FetchRequest>(input);

        StarlingUrl url;
        FetchMode? fallbackMode = null;
        AbortSignalObject? signal = null;
        if (inputRequest is null)
        {
            var text = IdlMarshal.ToUsvString(realm, input);
            url = UrlParser.Parse(text, baseUrl) is { IsOk: true } parsed
                ? parsed.Value
                : throw new JsThrow(realm.NewTypeError($"Failed to parse URL from {text}."));
            if (HasCredentials(url))
            {
                throw new JsThrow(realm.NewTypeError($"The URL {text} includes credentials."));
            }

            fallbackMode = FetchMode.Cors;
        }
        else
        {
            url = inputRequest.ParsedUrl;
            signal = Signal(inputRequest);
        }

        if (!init.Window.IsUndefined && !init.Window.IsNull)
        {
            throw new JsThrow(realm.NewTypeError("The 'window' member must be null."));
        }

        var mode = inputRequest?.Mode ?? FetchMode.Cors;
        var referrer = inputRequest?.ReferrerValue ?? new RequestReferrer.Client();
        var referrerPolicy = inputRequest?.ReferrerPolicy ?? ReferrerPolicy.Unset;
        if (!init.IsEmpty)
        {
            if (mode == FetchMode.Navigate)
            {
                mode = FetchMode.SameOrigin;
            }

            referrer = new RequestReferrer.Client();
            referrerPolicy = ReferrerPolicy.Unset;
        }

        if (init.Referrer is { } referrerText)
        {
            if (referrerText.Length == 0)
            {
                referrer = new RequestReferrer.NoReferrer();
            }
            else
            {
                var parsedReferrer = UrlParser.Parse(referrerText, baseUrl) is { IsOk: true } r
                    ? r.Value
                    : throw new JsThrow(realm.NewTypeError($"Failed to parse referrer URL from {referrerText}."));
                referrer = parsedReferrer.ToString() == "about:client" || Url.Origin.Of(parsedReferrer) != origin
                    ? new RequestReferrer.Client()
                    : new RequestReferrer.Url(parsedReferrer);
            }
        }

        if (init.ReferrerPolicy is { } policy)
        {
            referrerPolicy = policy;
        }

        var initMode = init.Mode ?? fallbackMode;
        if (initMode == FetchMode.Navigate)
        {
            throw new JsThrow(realm.NewTypeError("A Request cannot use the 'navigate' mode."));
        }

        if (initMode is { } chosenMode)
        {
            mode = chosenMode;
        }

        var credentials = init.Credentials ?? inputRequest?.Credentials ?? FetchCredentials.SameOrigin;
        var cache = init.Cache ?? inputRequest?.Cache ?? FetchCache.Default;
        if (cache == FetchCache.OnlyIfCached && mode != FetchMode.SameOrigin)
        {
            throw new JsThrow(realm.NewTypeError("The 'only-if-cached' cache mode needs the 'same-origin' mode."));
        }

        var redirect = init.Redirect ?? inputRequest?.Redirect ?? RequestRedirect.Follow;
        var integrity = init.Integrity ?? inputRequest?.Integrity ?? "";
        var keepalive = init.Keepalive ?? inputRequest?.Keepalive ?? false;

        var method = inputRequest?.Method ?? "GET";
        if (init.Method is { } initMethod)
        {
            if (!FetchHeaderRules.IsMethod(initMethod))
            {
                throw new JsThrow(realm.NewTypeError($"'{initMethod}' is not a valid HTTP method."));
            }

            if (FetchHeaderRules.IsForbiddenMethod(initMethod))
            {
                throw new JsThrow(realm.NewTypeError($"'{initMethod}' HTTP method is unsupported."));
            }

            method = FetchHeaderRules.NormalizeMethod(initMethod);
        }

        if (init.HasSignal)
        {
            signal = init.Signal;
        }

        var headers = new HttpHeaders { Guard = HeadersGuard.Request };
        if (mode == FetchMode.NoCors)
        {
            if (!FetchHeaderRules.IsCorsSafelistedMethod(method))
            {
                throw new JsThrow(realm.NewTypeError($"'{method}' is unsupported in no-cors mode."));
            }

            headers.Guard = HeadersGuard.RequestNoCors;
        }

        if (init.IsEmpty)
        {
            if (inputRequest is not null)
            {
                HeadersBindings.Fill(realm, headers, inputRequest.Headers);
            }
        }
        else
        {
            HeadersBindings.Fill(realm, headers, init.Headers ?? inputRequest?.Headers.ToList() ?? []);
        }

        var inputBody = inputRequest is null ? null : FetchBodies.Of(inputRequest);
        if ((init.Body is { IsNull: false } || inputBody is not null) && method is "GET" or "HEAD")
        {
            throw new JsThrow(realm.NewTypeError("A GET or HEAD request cannot have a body."));
        }

        FetchBody? initBody = null;
        if (init.Body is { IsNull: false } bodyValue)
        {
            var (body, type) = ExtractBody(realm, bodyValue, keepalive);
            initBody = body;
            if (type is not null && !headers.Contains("Content-Type"))
            {
                headers.Add("Content-Type", type);
            }
        }

        var inputOrInitBody = initBody ?? inputBody;
        if (inputOrInitBody is { Source: null })
        {
            if (initBody is not null && !init.HasDuplex)
            {
                throw new JsThrow(realm.NewTypeError("A request with a ReadableStream body needs duplex: 'half'."));
            }

            if (mode is not (FetchMode.SameOrigin or FetchMode.Cors))
            {
                throw new JsThrow(realm.NewTypeError("A request with a ReadableStream body needs the 'same-origin' or 'cors' mode."));
            }
        }

        var finalBody = inputOrInitBody;
        if (initBody is null && inputBody is not null)
        {
            if (inputBody.Unusable)
            {
                throw new JsThrow(realm.NewTypeError("The body of the input Request is already used."));
            }

            finalBody = inputBody.Transfer(realm);
        }

        var request = new FetchRequest
        {
            Method = method,
            ParsedUrl = url,
            Headers = headers,
            ReferrerValue = referrer,
            ReferrerPolicy = referrerPolicy,
            Mode = mode,
            // [Fetch] new Request() keeps the destination of an input Request; a URL gives the empty string.
            Destination = inputRequest?.Destination ?? Net.Csp.RequestDestination.Empty,
            Credentials = credentials,
            Cache = cache,
            Redirect = redirect,
            Integrity = integrity,
            Keepalive = keepalive,
        };
        Signals.Add(request, AbortSignalObject.CreateDependent(realm, signal is null ? [] : [signal]));
        FetchBodies.Set(request, finalBody);
        return request;
    }

    private static bool HasCredentials(StarlingUrl url) => url.Username is { Length: > 0 } || url.Password is { Length: > 0 };

    /// <summary>A <c>RequestInit</c> after Web IDL conversion, which reads the
    /// members in lexicographic order. A null member was absent.</summary>
    private sealed record RequestInit
    {
        public required bool IsEmpty { get; init; }

        public JsValue? Body { get; init; }

        public FetchCache? Cache { get; init; }

        public FetchCredentials? Credentials { get; init; }

        public bool HasDuplex { get; init; }

        public IReadOnlyList<KeyValuePair<string, string>>? Headers { get; init; }

        public string? Integrity { get; init; }

        public bool? Keepalive { get; init; }

        public string? Method { get; init; }

        public FetchMode? Mode { get; init; }

        public RequestRedirect? Redirect { get; init; }

        public string? Referrer { get; init; }

        public ReferrerPolicy? ReferrerPolicy { get; init; }

        public bool HasSignal { get; init; }

        public AbortSignalObject? Signal { get; init; }

        public required JsValue Window { get; init; }
    }

    private static RequestInit ReadRequestInit(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "RequestInit");
        bool empty = true;
        JsValue Member(string name)
        {
            var member = IdlMarshal.DictionaryMember(realm, dictionary, name);
            if (!member.IsUndefined)
            {
                empty = false;
            }

            return member;
        }

        T? Keyword<T>(string name, TryParseKeyword<T> parse)
            where T : struct
        {
            var member = Member(name);
            if (member.IsUndefined)
            {
                return null;
            }

            var text = IdlMarshal.ToDomString(realm, member);
            return parse(text, out var keyword)
                ? keyword
                : throw new JsThrow(realm.NewTypeError($"The provided value '{text}' is not a valid enum value of type Request{char.ToUpperInvariant(name[0])}{name[1..]}."));
        }

        var body = Member("body");
        var cache = Keyword<FetchCache>("cache", FetchKeywords.TryParse);
        var credentials = Keyword<FetchCredentials>("credentials", FetchKeywords.TryParse);
        var duplex = Keyword<bool>("duplex", static (string text, out bool half) => half = text == "half");
        var headers = Member("headers");
        var integrity = Member("integrity");
        var keepalive = Member("keepalive");
        var method = Member("method");
        var mode = Keyword<FetchMode>("mode", FetchKeywords.TryParse);
        Keyword<bool>("priority", static (string text, out bool known) => known = text is "high" or "low" or "auto");
        var redirect = Keyword<RequestRedirect>("redirect", FetchKeywords.TryParse);
        var referrer = Member("referrer");
        var referrerPolicy = Keyword<ReferrerPolicy>("referrerPolicy", FetchKeywords.TryParse);
        var signal = Member("signal");
        var window = Member("window");
        return new RequestInit
        {
            IsEmpty = empty,
            Body = body.IsUndefined ? null : body,
            Cache = cache,
            Credentials = credentials,
            HasDuplex = duplex is not null,
            Headers = headers.IsUndefined ? null : HeadersBindings.Convert(realm, headers),
            Integrity = integrity.IsUndefined ? null : IdlMarshal.ToDomString(realm, integrity),
            Keepalive = keepalive.IsUndefined ? null : JsValue.ToBoolean(keepalive),
            Method = method.IsUndefined ? null : IdlMarshal.ToByteString(realm, method),
            Mode = mode,
            Redirect = redirect,
            Referrer = referrer.IsUndefined ? null : IdlMarshal.ToUsvString(realm, referrer),
            ReferrerPolicy = referrerPolicy,
            HasSignal = !signal.IsUndefined,
            Signal = signal.IsUndefined || signal.IsNull
                ? null
                : signal.IsObject && signal.AsObject is AbortSignalObject abortSignal
                    ? abortSignal
                    : throw new JsThrow(realm.NewTypeError("The 'signal' member is not of type 'AbortSignal'.")),
            Window = window,
        };
    }

    private delegate bool TryParseKeyword<T>(string text, out T value);

    /// <summary>"Extract a body": the body and its Content-Type, if any.</summary>
    internal static (FetchBody Body, string? Type) ExtractBody(JsRealm realm, JsValue value, bool keepalive)
    {
        if (IdlInterfaces.Unwrap<ReadableStream>(value) is { } stream)
        {
            if (keepalive)
            {
                throw new JsThrow(realm.NewTypeError("A keepalive request cannot have a ReadableStream body."));
            }

            if (stream.Disturbed || stream.Locked)
            {
                throw new JsThrow(realm.NewTypeError("The ReadableStream is disturbed or locked."));
            }

            return (FetchBody.FromStream(stream), null);
        }

        var (bytes, type) = FetchBinding.PrepareBody(realm, value)();
        return (FetchBody.FromBytes(bytes), type);
    }

    private static partial Func<FetchResponse> ConstructResponse(JsRealm realm, JsValue[] args)
    {
        var bodyValue = IdlMarshal.Argument(args, 0);
        var init = ReadResponseInit(realm, IdlMarshal.Argument(args, 1));
        var body = bodyValue.IsNullish ? ((FetchBody, string?)?)null : ExtractBody(realm, bodyValue, keepalive: false);
        var response = InitializeResponse(realm, init, body);
        return () => response;
    }

    private sealed record ResponseInit(int Status, string StatusText, IReadOnlyList<KeyValuePair<string, string>> Headers);

    private static ResponseInit ReadResponseInit(JsRealm realm, JsValue value)
    {
        var init = IdlMarshal.ToDictionary(realm, value, "ResponseInit");
        var headers = HeadersBindings.Convert(realm, IdlMarshal.DictionaryMember(realm, init, "headers"));
        var code = IdlMarshal.DictionaryMember(realm, init, "status");
        int status = code.IsUndefined ? 200 : IdlMarshal.ToUnsignedShort(realm, code);
        var text = IdlMarshal.DictionaryMember(realm, init, "statusText");
        string statusText = text.IsUndefined ? "" : IdlMarshal.ToByteString(realm, text);
        return new ResponseInit(status, statusText, headers);
    }

    /// <summary>"Initialize a response".</summary>
    private static FetchResponse InitializeResponse(JsRealm realm, ResponseInit init, (FetchBody Body, string? Type)? body)
    {
        if (init.Status is < 200 or > 599)
        {
            throw new JsThrow(realm.NewRangeError($"The status {init.Status} is outside the range [200, 599]."));
        }

        if (!FetchHeaderRules.IsReasonPhrase(init.StatusText))
        {
            throw new JsThrow(realm.NewTypeError("The statusText is not a valid reason phrase."));
        }

        var headers = new HttpHeaders { Guard = HeadersGuard.Response };
        HeadersBindings.Fill(realm, headers, init.Headers);
        if (body is { } extracted)
        {
            if (FetchHeaderRules.IsNullBodyStatus(init.Status))
            {
                throw new JsThrow(realm.NewTypeError($"A response with status {init.Status} cannot have a body."));
            }

            if (extracted.Type is not null && !headers.Contains("Content-Type"))
            {
                headers.Add("Content-Type", extracted.Type);
            }
        }

        var response = new FetchResponse
        {
            Type = Net.Fetch.ResponseType.Default,
            Status = init.Status,
            StatusText = init.StatusText,
            Headers = headers,
            UrlList = [],
            Opaque = null,
        };
        FetchBodies.Set(response, body?.Body);
        return response;
    }

    private static partial JsValue ResponseStaticError(JsRealm realm) =>
        IdlInterfaces.Wrap(realm, new FetchResponse
        {
            Type = Net.Fetch.ResponseType.Error,
            Status = 0,
            StatusText = "",
            Headers = new HttpHeaders { Guard = HeadersGuard.Immutable },
            UrlList = [],
            Opaque = null,
        });

    private static partial JsValue ResponseStaticRedirect(JsRealm realm, string url, int status)
    {
        var document = WindowBinding.AssociatedDocument(realm);
        var baseUrl = document.BaseUrl;
        var parsed = UrlParser.Parse(url, baseUrl) is { IsOk: true } p
            ? p.Value
            : throw new JsThrow(realm.NewTypeError($"Failed to parse URL from {url}."));
        if (!FetchHeaderRules.IsRedirectStatus(status))
        {
            throw new JsThrow(realm.NewRangeError($"The status {status} is not a redirect status."));
        }

        var headers = new HttpHeaders();
        headers.Add("Location", parsed.ToString());
        headers.Guard = HeadersGuard.Immutable;
        return IdlInterfaces.Wrap(realm, new FetchResponse
        {
            Type = Net.Fetch.ResponseType.Default,
            Status = status,
            StatusText = "",
            Headers = headers,
            UrlList = [],
            Opaque = null,
        });
    }

    private static partial JsValue ResponseStaticJson(JsRealm realm, JsValue[] args)
    {
        var json = JsonObj.Stringify(realm, args[0], JsValue.Undefined, JsValue.Undefined);
        if (!json.IsString)
        {
            throw new JsThrow(realm.NewTypeError("The data cannot be serialized to JSON."));
        }

        var init = ReadResponseInit(realm, IdlMarshal.Argument(args, 1));
        var body = FetchBody.FromBytes(Encoding.UTF8.GetBytes(json.AsString));
        return IdlInterfaces.Wrap(realm, InitializeResponse(realm, init, (body, "application/json")));
    }

    private static partial JsValue RequestDestination(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.String(self.Destination switch
    {
        Net.Csp.RequestDestination.Empty => "",
        Net.Csp.RequestDestination.Audio => "audio",
        Net.Csp.RequestDestination.Embed => "embed",
        Net.Csp.RequestDestination.Font => "font",
        Net.Csp.RequestDestination.Frame => "frame",
        Net.Csp.RequestDestination.IFrame => "iframe",
        Net.Csp.RequestDestination.Image => "image",
        Net.Csp.RequestDestination.Manifest => "manifest",
        Net.Csp.RequestDestination.Object => "object",
        Net.Csp.RequestDestination.Script => "script",
        Net.Csp.RequestDestination.SharedWorker => "sharedworker",
        Net.Csp.RequestDestination.Style => "style",
        Net.Csp.RequestDestination.Track => "track",
        Net.Csp.RequestDestination.Video => "video",
        Net.Csp.RequestDestination.Worker => "worker",
        Net.Csp.RequestDestination.Document => "document",
        Net.Csp.RequestDestination.Json => "json",
        _ => throw new InvalidOperationException($"Unknown request destination {self.Destination}."),
    });

    private static partial JsValue RequestReferrerPolicy(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.String(FetchKeywords.Of(self.ReferrerPolicy));

    private static partial JsValue RequestMode(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.String(FetchKeywords.Of(self.Mode));

    private static partial JsValue RequestCredentials(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.String(FetchKeywords.Of(self.Credentials));

    private static partial JsValue RequestCache(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.String(FetchKeywords.Of(self.Cache));

    private static partial JsValue RequestSignal(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.Object(Signal(self));

    private static partial JsValue RequestDuplex(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.String("half");

    private static partial JsValue RequestClone(JsRealm realm, FetchRequest self, JsObject wrapper)
    {
        var body = FetchBodies.Of(self);
        if (body is { Unusable: true })
        {
            throw new JsThrow(realm.NewTypeError("The Request body is already used."));
        }

        var clone = new FetchRequest
        {
            Method = self.Method,
            ParsedUrl = self.ParsedUrl,
            Headers = CopyHeaders(self.Headers),
            ReferrerValue = self.ReferrerValue,
            ReferrerPolicy = self.ReferrerPolicy,
            Mode = self.Mode,
            Destination = self.Destination,
            Credentials = self.Credentials,
            Cache = self.Cache,
            Redirect = self.Redirect,
            Integrity = self.Integrity,
            Keepalive = self.Keepalive,
        };
        Signals.Add(clone, AbortSignalObject.CreateDependent(realm, [Signal(self)]));
        FetchBodies.Set(clone, body?.Clone(realm));
        return IdlInterfaces.Wrap(realm, clone);
    }

    private static partial JsValue ResponseType(JsRealm realm, FetchResponse self, JsObject wrapper) => JsValue.String(FetchKeywords.Of(self.Type));

    private static partial JsValue ResponseClone(JsRealm realm, FetchResponse self, JsObject wrapper)
    {
        var body = FetchBodies.Of(self);
        if (body is { Unusable: true })
        {
            throw new JsThrow(realm.NewTypeError("The Response body is already used."));
        }

        var clone = new FetchResponse
        {
            Type = self.Type,
            Status = self.Status,
            StatusText = self.StatusText,
            Headers = CopyHeaders(self.Headers),
            UrlList = self.UrlList,
            Opaque = self.Opaque,
        };
        FetchBodies.Set(clone, body?.Clone(realm));
        return IdlInterfaces.Wrap(realm, clone);
    }

    private static HttpHeaders CopyHeaders(HttpHeaders headers)
    {
        var copy = headers.Clone();
        copy.Guard = headers.Guard;
        return copy;
    }

    private static partial JsValue RequestBody(JsRealm realm, FetchRequest self, JsObject wrapper) => FetchBodies.BodyValue(realm, self);

    private static partial JsValue RequestBodyUsed(JsRealm realm, FetchRequest self, JsObject wrapper) => JsValue.Boolean(FetchBodies.Used(self));

    private static partial JsValue RequestArrayBuffer(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.Object(bytes.ToBuffer(realm))));

    private static partial JsValue RequestBlob(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => IdlInterfaces.Wrap(realm, new WebBlob(bytes.Retain(), BlobType(self.Headers)))));

    private static partial JsValue RequestBytes(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.Object(bytes.ToUint8Array(realm))));

    private static partial JsValue RequestFormData(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => FormData(realm, self.Headers, bytes.Span)));

    private static partial JsValue RequestJson(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsonObj.ParseText(realm, WhatwgDecoder.Utf8Decode(bytes.Span))));

    private static partial JsValue RequestText(JsRealm realm, FetchRequest self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.String(WhatwgDecoder.Utf8Decode(bytes.Span))));

    private static partial JsValue ResponseBody(JsRealm realm, FetchResponse self, JsObject wrapper) => FetchBodies.BodyValue(realm, self);

    private static partial JsValue ResponseBodyUsed(JsRealm realm, FetchResponse self, JsObject wrapper) => JsValue.Boolean(FetchBodies.Used(self));

    private static partial JsValue ResponseArrayBuffer(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.Object(bytes.ToBuffer(realm))));

    private static partial JsValue ResponseBlob(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => IdlInterfaces.Wrap(realm, new WebBlob(bytes.Retain(), BlobType(self.Headers)))));

    private static partial JsValue ResponseBytes(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.Object(bytes.ToUint8Array(realm))));

    private static partial JsValue ResponseFormData(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => FormData(realm, self.Headers, bytes.Span)));

    private static partial JsValue ResponseJson(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsonObj.ParseText(realm, WhatwgDecoder.Utf8Decode(bytes.Span))));

    private static partial JsValue ResponseText(JsRealm realm, FetchResponse self, JsObject wrapper) =>
        JsValue.Object(FetchBodies.Consume(realm, self, bytes => JsValue.String(WhatwgDecoder.Utf8Decode(bytes.Span))));

    private static string BlobType(HttpHeaders headers) => headers.Get("Content-Type") is { } type ? WebBlob.NormalizeType(type) : "";

    private static JsValue FormData(JsRealm realm, HttpHeaders headers, ReadOnlySpan<byte> bytes)
    {
        var contentType = headers.Get("Content-Type") ?? "";
        switch (FetchHeaderRules.MimeEssence(contentType))
        {
            case "application/x-www-form-urlencoded":
                return IdlInterfaces.Wrap(realm, WebFormData.Parse(WhatwgDecoder.Utf8Decode(bytes)));
            case "multipart/form-data":
                var parsed = MultipartFormData.Parse(bytes, contentType, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return parsed.IsOk
                    ? IdlInterfaces.Wrap(realm, parsed.Value)
                    : throw new JsThrow(realm.NewTypeError(parsed.Error));
            default:
                throw new JsThrow(realm.NewTypeError("Only a multipart/form-data or application/x-www-form-urlencoded body can be read as FormData."));
        }
    }
}
