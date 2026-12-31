// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Html;
using Starling.Js.Runtime;
using Starling.Loop;
using Starling.Net.Csp;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Bindings;

/// <summary>
/// B5-3 — Legacy <c>XMLHttpRequest</c> backed by <see cref="StarlingHttpClient"/>.
/// Google's bundles still use it heavily, so it's a first-class citizen even
/// though it sits behind fetch.
/// </summary>
/// <remarks>
/// <para><b>State machine.</b> UNSENT(0) → OPENED(1) on <c>open()</c>;
/// → HEADERS_RECEIVED(2) → LOADING(3) → DONE(4) on completion (we don't
/// stream chunks, so HEADERS_RECEIVED/LOADING are dispatched together with
/// DONE on the microtask drain).</para>
///
/// <para><b>Fetch.</b> <c>send()</c> runs the Fetch Standard's fetch in CORS
/// mode, so cross-origin responses need CORS headers and redirects are
/// followed. <c>withCredentials</c> picks the credentials mode.</para>
///
/// <para><b>Threading.</b> Same contract as fetch: the actual request runs on
/// the thread pool; readystate transitions enqueue microtasks. The host must
/// pump (<see cref="JsRuntime.DrainMicrotasks"/> or another script Run).</para>
///
/// <para><b>Simplifications.</b> Synchronous XHR (<c>async === false</c>)
/// throws. The body uploads and downloads in one piece, so each
/// direction reports one <c>progress</c> event.</para>
/// </remarks>
public static class XhrBinding
{
    private static readonly ConditionalWeakTable<JsRealm, WebEventLoop> Loops = [];

    /// <summary>Counts <c>timeout</c> on the realm's event loop clock. A realm
    /// without a loop counts it in real time.</summary>
    internal static void UseLoop(JsRealm realm, WebEventLoop loop) => Loops.AddOrUpdate(realm, loop);

    internal static WebEventLoop? LoopFor(JsRealm realm) => Loops.TryGetValue(realm, out var loop) ? loop : null;

    public static void Install(JsRuntime runtime, StarlingHttpClient client, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(document);

        var realm = runtime.Realm;
        if (realm.XmlHttpRequestConstructor is not null)
        {
            return;
        }

        WebXhrBindings.Install(realm);
        var ctor = IdlInterfaces.InterfaceObject(realm, "XMLHttpRequest");
        var proto = IdlInterfaces.ExistingPrototype(realm, "XMLHttpRequest");
        realm.XmlHttpRequestConstructor = ctor;
        realm.XmlHttpRequestPrototype = proto;
        IdlInterfaces.RegisterWrapper<XhrRequest>(realm, (prototype, request) =>
        {
            var wrapper = new XhrObject(prototype, request, runtime, client, document);
            EventTargetBinding.BindWrapper(wrapper, wrapper.HostTarget);
            return wrapper;
        });
        IdlInterfaces.RegisterWrapper<XhrUpload>(realm, (prototype, upload) =>
        {
            var wrapper = new XhrUploadObject(realm, prototype, upload);
            EventTargetBinding.BindWrapper(wrapper, wrapper.HostTarget);
            return wrapper;
        });

        Generated.DeclarativeMembersGenerated.Install(realm, "XMLHttpRequestEventTarget");
        Generated.DeclarativeMembersGenerated.Install(realm, "XMLHttpRequest");
    }
}

internal sealed class XhrObject(JsObject prototype, XhrRequest request, JsRuntime runtime, StarlingHttpClient client, Document document)
    : IdlInterfaces.PlatformObject(runtime.Realm, prototype, request)
{
    public XhrRequest Request => (XhrRequest)Implementation;
    public JsRuntime Runtime { get; } = runtime;
    public StarlingHttpClient Client { get; } = client;
    public Document Document { get; } = document;
    public InMemoryEventTarget HostTarget { get; } = new();
    public CancellationTokenSource? Cts
    {
        get; set;
    }

    /// <summary>[XHR] the response object of a done request; null until a getter creates it.</summary>
    public JsValue? ResponseObject { get; set; }

    /// <summary>[XHR] the upload listener flag of the current send.</summary>
    public bool UploadListening { get; set; }

    /// <summary>When the current send started, in milliseconds of the clock
    /// that counts the timeout.</summary>
    public long SendStarted { get; set; }

    /// <summary>Clears the loop timer of the current timeout, if any.</summary>
    public Action? ClearTimeoutTimer { get; set; }

    public void StopTimeout()
    {
        var clear = ClearTimeoutTimer;
        ClearTimeoutTimer = null;
        clear?.Invoke();
    }

    /// <summary>Terminates the fetch in progress, if any.</summary>
    public void Cancel()
    {
        StopTimeout();
        var cts = Cts;
        Cts = null;
        cts?.Cancel();
    }
}

internal sealed class XhrUploadObject(JsRealm realm, JsObject prototype, XhrUpload upload)
    : IdlInterfaces.PlatformObject(realm, prototype, upload)
{
    public InMemoryEventTarget HostTarget { get; } = new();
}

internal static partial class WebXhrBindings
{
    private static readonly ILogger Log = NullLoggerFactory.Instance.CreateLogger(typeof(XhrBinding));

    private static partial JsValue XMLHttpRequestOpen(JsRealm realm, XhrRequest self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "XMLHttpRequest", "open");
        var method = IdlMarshal.ToByteString(realm, args[0]);
        var url = IdlMarshal.ToUsvString(realm, args[1]);
        if (args.Length > 2 && !args[2].IsUndefined && !JsValue.ToBoolean(args[2]))
        {
            throw new JsThrow(realm.NewError(realm.ErrorPrototype, "Synchronous XMLHttpRequest is not supported"));
        }

        if (!FetchHeaderRules.IsMethod(method))
        {
            throw DomExceptionBinding.Throw(realm, "SyntaxError", $"'{method}' is not a valid HTTP method.");
        }

        if (FetchHeaderRules.IsForbiddenMethod(method))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", $"'{method}' HTTP method is unsupported.");
        }

        var wrapper = (XhrObject)IdlInterfaces.Wrap(realm, self).AsObject;
        var parsed = wrapper.Document.ResolveUrl(url) is { } p
            ? p
            : throw DomExceptionBinding.Throw(realm, "SyntaxError", $"Failed to parse URL from {url}.");

        wrapper.Cancel();
        wrapper.ResponseObject = null;
        self.Open(FetchHeaderRules.NormalizeMethod(method), parsed);
        FireEvent(wrapper, "readystatechange");
        return JsValue.Undefined;
    }

    private static partial JsValue XMLHttpRequestSetRequestHeader(JsRealm realm, XhrRequest self, JsObject wrapper, string name, string value)
    {
        try
        {
            if (!self.TrySetRequestHeader(name, value))
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The object's state must be OPENED.");
            }
        }
        catch (InvalidHeaderException ex)
        {
            throw DomExceptionBinding.Throw(realm, "SyntaxError", ex.Message);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue GetXMLHttpRequestWithCredentials(JsRealm realm, XhrRequest self, JsObject wrapper) =>
        JsValue.Boolean(self.WithCredentials);

    private static partial void SetXMLHttpRequestWithCredentials(JsRealm realm, XhrRequest self, JsObject wrapper, JsValue value)
    {
        if (!self.TrySetWithCredentials(JsValue.ToBoolean(value)))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The value may only be set while the state is UNSENT or OPENED.");
        }
    }

    private static partial JsValue XMLHttpRequestSend(JsRealm realm, XhrRequest self, JsValue[] args)
    {
        var bodyValue = IdlMarshal.Argument(args, 0);
        if (!self.IsOpened || self.Sending)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The object's state must be OPENED.");
        }

        ReadOnlyMemory<byte>? body = null;
        if (self.Method is not ("GET" or "HEAD") && !bodyValue.IsNullish)
        {
            var (bytes, type) = FetchBinding.PrepareBody(realm, bodyValue)();
            body = bytes;
            if (type is not null && !self.RequestHeaders.Contains("Content-Type"))
            {
                self.RequestHeaders.Set("Content-Type", type);
            }
        }

        var wrapper = (XhrObject)IdlInterfaces.Wrap(realm, self).AsObject;
        SendImpl(wrapper, body);
        return JsValue.Undefined;
    }

    private static partial JsValue XMLHttpRequestAbort(JsRealm realm, XhrRequest self, JsObject wrapper)
    {
        var x = (XhrObject)wrapper;
        x.Cancel();
        if (self.Abort())
        {
            RequestError(realm, x, "abort");
        }

        self.ResetAfterAbort();
        return JsValue.Undefined;
    }

    private static partial JsValue GetXMLHttpRequestTimeout(JsRealm realm, XhrRequest self, JsObject wrapper) =>
        JsValue.Number(unchecked((uint)self.Timeout));

    // [XHR] The timeout counts from the start of the send, even when set later.
    private static partial void SetXMLHttpRequestTimeout(JsRealm realm, XhrRequest self, JsObject wrapper, JsValue value)
    {
        self.Timeout = IdlMarshal.ToUnsignedLong(realm, value);
        var x = (XhrObject)wrapper;
        if (self.Sending && x.Cts is { } cts)
        {
            ScheduleTimeout(x, cts);
        }
    }

    private static long ClockMilliseconds(XhrObject x) =>
        XhrBinding.LoopFor(x.Runtime.Realm)?.NowMilliseconds ?? Environment.TickCount64;

    private static void ScheduleTimeout(XhrObject x, CancellationTokenSource cts)
    {
        x.StopTimeout();
        var timeout = unchecked((uint)x.Request.Timeout);
        var remaining = Math.Max(0, timeout - (ClockMilliseconds(x) - x.SendStarted));
        if (XhrBinding.LoopFor(x.Runtime.Realm) is not { } loop)
        {
            cts.CancelAfter(timeout == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(remaining));
            return;
        }

        if (timeout == 0)
        {
            return;
        }

        var id = loop.SetTimeout(() => x.Runtime.WithActiveVm(() => TimedOut(x, cts)), (int)Math.Min(remaining, int.MaxValue));
        x.ClearTimeoutTimer = () => loop.ClearTimeout(id);
    }

    private static void TimedOut(XhrObject x, CancellationTokenSource cts)
    {
        x.ClearTimeoutTimer = null;
        if (!ReferenceEquals(x.Cts, cts))
        {
            return;
        }

        x.Cts = null;
        cts.Cancel();
        RequestError(x.Runtime.Realm, x, "timeout");
    }

    private static partial JsValue GetXMLHttpRequestResponseType(JsRealm realm, XhrRequest self, JsObject wrapper) =>
        JsValue.String(self.ResponseType switch
        {
            XhrResponseType.ArrayBuffer => "arraybuffer",
            XhrResponseType.Blob => "blob",
            XhrResponseType.Document => "document",
            XhrResponseType.Json => "json",
            XhrResponseType.Text => "text",
            _ => "",
        });

    private static partial void SetXMLHttpRequestResponseType(JsRealm realm, XhrRequest self, JsObject wrapper, JsValue value)
    {
        XhrResponseType? type = IdlMarshal.ToDomString(realm, value) switch
        {
            "" => XhrResponseType.Default,
            "arraybuffer" => XhrResponseType.ArrayBuffer,
            "blob" => XhrResponseType.Blob,
            "document" => XhrResponseType.Document,
            "json" => XhrResponseType.Json,
            "text" => XhrResponseType.Text,
            _ => null,
        };

        // [WebIDL] An enumeration attribute ignores other strings. [XHR] A worker ignores "document".
        if (type is not { } valid || (valid == XhrResponseType.Document && IdlInterfaces.IsWorker(realm)))
        {
            return;
        }

        if (!self.TrySetResponseType(valid))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The response type cannot be set while the state is LOADING or DONE.");
        }
    }

    private static partial JsValue XMLHttpRequestOverrideMimeType(JsRealm realm, XhrRequest self, JsObject wrapper, string mime)
    {
        if (!self.TryOverrideMimeType(mime))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The MIME type cannot be overridden while the state is LOADING or DONE.");
        }

        return JsValue.Undefined;
    }

    private static partial JsValue XMLHttpRequestResponseText(JsRealm realm, XhrRequest self, JsObject wrapper)
    {
        if (self.ResponseType is not (XhrResponseType.Default or XhrResponseType.Text))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "responseText is only available when responseType is '' or 'text'.");
        }

        return JsValue.String(self.ResponseText);
    }

    private static partial JsValue XMLHttpRequestResponseXML(JsRealm realm, XhrRequest self, JsObject wrapper)
    {
        if (self.ResponseType is not (XhrResponseType.Default or XhrResponseType.Document))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "responseXML is only available when responseType is '' or 'document'.");
        }

        return ResponseObject(realm, self, (XhrObject)wrapper);
    }

    private static partial JsValue XMLHttpRequestResponse(JsRealm realm, XhrRequest self, JsObject wrapper) =>
        self.ResponseType is XhrResponseType.Default or XhrResponseType.Text
            ? JsValue.String(self.ResponseText)
            : ResponseObject(realm, self, (XhrObject)wrapper);

    private static JsValue ResponseObject(JsRealm realm, XhrRequest self, XhrObject x)
    {
        if (!self.IsDone || self.Failed)
        {
            return JsValue.Null;
        }

        return x.ResponseObject ??= self.ResponseType switch
        {
            XhrResponseType.ArrayBuffer => JsValue.Object(Js.Intrinsics.ArrayBufferCtor.FromBytes(realm, self.ResponseBytes.Span)),
            XhrResponseType.Blob => IdlInterfaces.Wrap(realm, new WebBlob(self.ResponseBytes.ToArray(), self.FinalMimeType.Serialize())),
            XhrResponseType.Json => SafeJsonParse(realm, Utf8Text(self.ResponseBytes.Span)),
            _ => DocumentResponse(realm, x),
        };
    }

    // [Encoding] "UTF-8 decode": JSON ignores the charset and drops only a UTF-8 byte order mark.
    private static string Utf8Text(ReadOnlySpan<byte> bytes) =>
        System.Text.Encoding.UTF8.GetString(bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes);

    /// <summary>[XHR] "set a document response". Only a <c>document</c> response type parses HTML.
    /// XML that is not well-formed gives null.</summary>
    private static JsValue DocumentResponse(JsRealm realm, XhrObject x)
    {
        var request = x.Request;
        var type = request.FinalMimeType;
        var isHtml = MimeSniffing.IsHtml(type);
        if ((!isHtml && !MimeSniffing.IsXml(type)) || (isHtml && request.ResponseType == XhrResponseType.Default))
        {
            return JsValue.Null;
        }

        Document document;
        if (isHtml)
        {
            var decoded = request.DecodeHtmlDocument();
            document = DomParser.ParseFromString(decoded.Text, DomParserSupportedType.TextHtml);
            document.CharacterSet = decoded.EncodingName;
        }
        else
        {
            var decoded = request.DecodeXmlDocument();
            if (FrameDocumentParser.ParseWellFormedXml(decoded.Text) is not { } xml)
            {
                return JsValue.Null;
            }

            document = xml;
            document.CharacterSet = decoded.EncodingName;
        }

        document.ContentType = type.Essence;
        WindowBinding.SetParsedDocumentUrl(document, request.ResponseURL is "" ? "about:blank" : request.ResponseURL);
        EnvironmentOrigins.Set(document, EnvironmentOrigins.Of(realm, x.Document));
        return JsValue.Object(DomWrappers.Wrap(realm, document));
    }

    /// <summary>The fetch that <c>send()</c> starts: a CORS-mode request whose
    /// credentials follow <c>withCredentials</c>. The whole body arrives before
    /// the readystatechange events fire.</summary>
    private static void SendImpl(XhrObject x, ReadOnlyMemory<byte>? body)
    {
        var runtime = x.Runtime;
        var realm = runtime.Realm;
        var request = x.Request;
        var url = request.Url!;
        BlobUrlEntry? blobEntry = url.IsBlob ? FileApiBinding.ResolveSameOrigin(realm, url) : null;
        request.BeginSend(body?.Length ?? 0);
        var upload = UploadTarget(realm, x);
        x.UploadListening = upload.HasListeners;
        if (url.IsBlob && blobEntry is null)
        {
            RequestError(realm, x, "error");
            return;
        }

        x.ResponseObject = null;
        var networkRequest = new NetworkRequest
        {
            Method = request.Method,
            Url = url,
            BlobUrlEntry = blobEntry,
            Headers = request.RequestHeaders.Clone(),
            Body = body,
            Origin = EnvironmentOrigins.Of(realm, x.Document),
            Timing = PerformanceBinding.ResourceTimingsFor(realm, "xmlhttprequest"),
            Referrer = WindowBinding.ReferrerSource(realm, x.Document),
            ReferrerPolicy = Js.Hosting.DocumentReferrers.PolicyOf(x.Document),
            Mode = RequestMode.Cors,
            Trigger = RequestTrigger.Page,
            Credentials = request.WithCredentials ? RequestCredentials.Include : RequestCredentials.SameOrigin,
            Redirect = RequestRedirect.Follow,
            Cache = RequestCache.Default,
            Integrity = "",
            UnsafeRequest = true,
            HttpsOnly = false,
            Keepalive = false,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),
            Csp = EnvironmentPolicies.ForRequest(realm, x.Document),
            LocalFiles = EnvironmentLocalFiles.Of(realm, x.Document),
            ServiceWorker = ServiceWorkerFetch.ForRealm(realm),
        };

        var cts = new CancellationTokenSource();
        x.Cts = cts;
        x.SendStarted = ClockMilliseconds(x);
        ScheduleTimeout(x, cts);
        FireProgress(x.HostTarget, "loadstart", 0, 0);
        if (!request.UploadComplete && x.UploadListening)
        {
            FireProgress(upload.Target, "loadstart", 0, request.RequestBodyLength);
        }

        // A loadstart listener can abort or reopen the request.
        if (!request.IsOpened || !request.Sending || !ReferenceEquals(x.Cts, cts))
        {
            return;
        }

        // STARLING_DIAG_NET=1 surfaces every XHR through the JS console.
        var diagNet = Environment.GetEnvironmentVariable("STARLING_DIAG_NET") == "1";
        if (diagNet)
        {
            realm.ConsoleSink(ConsoleLevel.Info, $"[net:xhr] {request.Method} {request.RequestUrl}");
        }

        var pending = FetchBinding.TrackFetch(runtime);
        // HTML "abort a document" cancels the fetch, and [XHR] "handle errors" turns the aborted network error
        // into the request error steps for abort.
        var stoppedByDocument = false;
        var stop = ScriptFetchStops.Register(runtime, () =>
        {
            if (ReferenceEquals(x.Cts, cts))
            {
                stoppedByDocument = true;
                x.StopTimeout();
                cts.Cancel();
            }
        });
        _ = Task.Run(async () =>
        {
            using var pendingFetch = pending;
            Result<NetworkResponse, FetchFailure> result;
            byte[] bytes = [];
            try
            {
                result = await x.Client.FetchAsync(networkRequest, cts.Token).ConfigureAwait(false);
                if (result.IsOk && result.Value.Body is { } stream)
                {
                    await using var response = result.Value;
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, cts.Token).ConfigureAwait(false);
                    response.CompleteTiming(buffer.Length);
                    bytes = buffer.ToArray();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException)
            {
                result = Result<NetworkResponse, FetchFailure>.Err(new FetchFailure(FetchFailureKind.Transport, ex.Message));
            }

            WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
            {
                stop.Dispose();
                if (request.Aborted || !ReferenceEquals(x.Cts, cts))
                {
                    return;
                }

                // Only abort, a document stop and the timeout cancel the token, and abort returned above.
                // A timeout after the whole body arrived does not fail the request.
                x.StopTimeout();
                if (result.IsErr && cts.IsCancellationRequested)
                {
                    x.Cts = null;
                    RequestError(realm, x, stoppedByDocument ? "abort" : "timeout");
                    return;
                }

                x.Cts = null;
                if (result.IsErr)
                {
                    if (result.Error.Kind == FetchFailureKind.Blocked)
                    {
                        realm.ConsoleSink(ConsoleLevel.Error, $"XMLHttpRequest cannot load {request.RequestUrl}. {result.Error.Message}");
                    }
                    else if (diagNet)
                    {
                        realm.ConsoleSink(ConsoleLevel.Warn, $"[net:xhr] ERR {request.Method} {request.RequestUrl}: {result.Error.Message}");
                    }

                    RequestError(realm, x, "error");
                    return;
                }

                var response = result.Value;
                if (diagNet)
                {
                    realm.ConsoleSink(ConsoleLevel.Info, $"[net:xhr] {response.Status} {request.Method} {request.RequestUrl} ({bytes.Length} bytes)");
                }

                // [XHR] process request end-of-body.
                if (!request.UploadComplete)
                {
                    request.CompleteUpload();
                    if (x.UploadListening)
                    {
                        var length = request.RequestBodyLength;
                        FireProgress(upload.Target, "progress", length, length);
                        FireProgress(upload.Target, "load", length, length);
                        FireProgress(upload.Target, "loadend", length, length);
                    }
                }

                // [XHR] handle response end-of-body.
                double transmitted = 0;
                double total = 0;
                request.Receive(response, bytes, () => FireEvent(x, "readystatechange"), () =>
                {
                    transmitted = request.ResponseBytes.Length;
                    total = request.ResponseLength;
                    FireProgress(x.HostTarget, "progress", transmitted, total);
                });
                FireProgress(x.HostTarget, "load", transmitted, total);
                FireProgress(x.HostTarget, "loadend", transmitted, total);
            }));
        }, CancellationToken.None);
    }

    /// <summary>[XHR] the request error steps for <paramref name="type"/>
    /// (<c>error</c>, <c>abort</c> or <c>timeout</c>).</summary>
    private static void RequestError(JsRealm realm, XhrObject x, string type)
    {
        var uploadPending = !x.Request.UploadComplete;
        x.Request.Fail();
        FireEvent(x, "readystatechange");
        if (uploadPending && x.UploadListening)
        {
            var upload = UploadTarget(realm, x).Target;
            FireProgress(upload, type, 0, 0);
            FireProgress(upload, "loadend", 0, 0);
        }

        FireProgress(x.HostTarget, type, 0, 0);
        FireProgress(x.HostTarget, "loadend", 0, 0);
    }

    private static (InMemoryEventTarget Target, bool HasListeners) UploadTarget(JsRealm realm, XhrObject x)
    {
        var target = ((XhrUploadObject)IdlInterfaces.Wrap(realm, x.Request.Upload).AsObject).HostTarget;
        return (target, target.ListenersSnapshot().Any(listener => !listener.Removed));
    }

    private static void FireEvent(XhrObject x, string type) =>
        x.HostTarget.DispatchEvent(new Event(type) { IsTrusted = true });

    // [XHR] "fire a progress event": lengthComputable is whether the total is known.
    private static void FireProgress(EventTarget target, string type, double loaded, double total) =>
        target.DispatchEvent(new ProgressEvent(type)
        {
            IsTrusted = true,
            Loaded = loaded,
            Total = total,
            LengthComputable = total != 0,
        });

    private static JsValue SafeJsonParse(JsRealm realm, string text)
    {
        try
        {
            var json = realm.GlobalObject.Get("JSON");
            if (!json.IsObject)
            {
                return JsValue.Null;
            }

            var parse = json.AsObject.Get("parse");
            if (!AbstractOperations.IsCallable(parse))
            {
                return JsValue.Null;
            }

            return AbstractOperations.Call(realm.ActiveVm, parse, json, new[] { JsValue.String(text) });
        }
        catch (Exception ex)
        {
            XhrBindingLog.JsonParseFailed(Log, ex);
            return JsValue.Null;
        }
    }
}

internal static partial class XhrBindingLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "XHR JSON response parse failed; returning null")]
    public static partial void JsonParseFailed(ILogger logger, Exception ex);
}
