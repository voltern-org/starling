// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Common.Encoding;
using Starling.Net.Fetch;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Http;

/// <summary>The implementation type of <c>XMLHttpRequestEventTarget</c>, the
/// shared base of a request and its upload object.</summary>
public abstract class XhrEventTarget;

/// <summary>[XHR] <c>XMLHttpRequestUpload</c>: the target of upload progress events.</summary>
public sealed class XhrUpload : XhrEventTarget;

/// <summary>[XHR] <c>XMLHttpRequestResponseType</c>. <see cref="Default"/> is the empty string.</summary>
public enum XhrResponseType
{
    Default = 0,
    ArrayBuffer,
    Blob,
    Document,
    Json,
    Text,
}

/// <summary>The state of an <c>XMLHttpRequest</c> (XHR Standard §3).</summary>
public sealed class XhrRequest : XhrEventTarget
{
    private enum State
    {
        Unsent, Opened, HeadersReceived, Loading, Done
    }

    private State _state;
    private MimeTypeRecord? _overrideMimeType;
    private string? _responseText;
    private HttpHeaders _requestHeaders = new() { Guard = HeadersGuard.Request };
    private HttpHeaders _responseHeaders = new();

    /// <summary>The normalized method <see cref="Open(string, StarlingUrl, bool)"/> received.</summary>
    public string Method { get; private set; } = "GET";

    public StarlingUrl? Url { get; private set; }

    public string RequestUrl => Url?.ToString() ?? "";

    public int ReadyState => (int)_state;

    public bool IsOpened => _state == State.Opened;

    public bool IsDone => _state == State.Done;

    public bool Synchronous { get; private set; }

    /// <summary>The state is LOADING or DONE, when the text response exists.</summary>
    public bool HasResponseText => _state is State.Loading or State.Done;

    public bool WithCredentials { get; private set; }

    public int Status { get; private set; }

    public string StatusText { get; private set; } = "";

    /// <summary>The response URL without its fragment; empty before a response.</summary>
    public string ResponseURL { get; private set; } = "";

    /// <summary>[XHR] the text response: the received bytes decoded with the final encoding.
    /// Empty before the LOADING state.</summary>
    public string ResponseText => _responseText ??= DecodeText();

    public ReadOnlyMemory<byte> ResponseBytes { get; private set; }

    public XhrResponseType ResponseType { get; private set; }

    /// <summary>The request ended in a network error, abort or timeout, so only the text
    /// response exists.</summary>
    public bool Failed { get; private set; }

    /// <summary>[XHR] "get a response MIME type": the Content-Type, or <c>text/xml</c> when it
    /// does not parse.</summary>
    public MimeTypeRecord ResponseMimeType =>
        _responseHeaders.GetFirst("Content-Type") is { } type && MimeTypeRecord.Parse(type) is { } parsed
            ? parsed
            : MimeTypeRecord.Parse("text/xml")!;

    /// <summary>[XHR] "get a final MIME type": the override MIME type, else the response MIME type.</summary>
    public MimeTypeRecord FinalMimeType => _overrideMimeType ?? ResponseMimeType;

    /// <summary>[XHR] "get a final encoding": the Encoding Standard name of the override MIME
    /// type's charset, else the response MIME type's; null when neither names an encoding.</summary>
    public string? FinalEncoding
    {
        get
        {
            string? label = null;
            if (ResponseMimeType.Parameters.TryGetValue("charset", out var responseCharset))
            {
                label = responseCharset;
            }

            if (_overrideMimeType is not null && _overrideMimeType.Parameters.TryGetValue("charset", out var overrideCharset))
            {
                label = overrideCharset;
            }

            return label is null ? null : WhatwgEncodingLabels.TryGetCanonicalName(label);
        }
    }

    /// <summary>[XHR] the <c>responseType</c> setter. False in the LOADING and DONE states.</summary>
    public bool TrySetResponseType(XhrResponseType type)
    {
        if (_state is State.Loading or State.Done)
        {
            return false;
        }

        ResponseType = type;
        return true;
    }

    public bool Aborted { get; private set; }

    /// <summary>[SameObject] <c>upload</c>.</summary>
    public XhrUpload Upload { get; } = new();

    /// <summary>[XHR] <c>timeout</c> in milliseconds; 0 means none. The int holds
    /// all 32 bits of the <c>unsigned long</c>.</summary>
    public int Timeout { get; set; }

    /// <summary>[XHR] the send flag: <c>send()</c> started a request that has not ended.</summary>
    public bool Sending { get; private set; }

    /// <summary>[XHR] the upload complete flag.</summary>
    public bool UploadComplete { get; private set; }

    /// <summary>Byte length of the body passed to <c>send()</c>.</summary>
    public int RequestBodyLength { get; private set; }

    /// <summary>[XHR] "extract length" of the response headers, or 0 when the
    /// response has no valid Content-Length.</summary>
    public long ResponseLength =>
        long.TryParse(_responseHeaders.GetFirst("Content-Length"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var length) ? length : 0;

    /// <summary>The author request headers. Forbidden request-headers are not in it.</summary>
    public HttpHeaders RequestHeaders => _requestHeaders;

    /// <summary>The <c>open()</c> steps after the method and URL are valid.</summary>
    public void Open(string normalizedMethod, StarlingUrl url) => Open(normalizedMethod, url, synchronous: false);

    public void Open(string normalizedMethod, StarlingUrl url, bool synchronous)
    {
        Url = url;
        Synchronous = synchronous;
        Method = normalizedMethod;
        _requestHeaders = new() { Guard = HeadersGuard.Request };
        _responseHeaders = new();
        Aborted = false;
        Status = 0;
        StatusText = "";
        _responseText = null;
        Failed = false;
        ResponseURL = "";
        ResponseBytes = default;
        Sending = false;
        UploadComplete = false;
        _state = State.Opened;
    }

    /// <summary>False when the state is not OPENED or a send is in progress.
    /// A forbidden request-header is ignored; repeated names are combined.</summary>
    public bool TrySetRequestHeader(string name, string value)
    {
        if (!IsOpened || Sending)
        {
            return false;
        }

        _requestHeaders.Append(name, value);
        if (_requestHeaders.Get(name) is { } combined)
        {
            _requestHeaders.Set(name, combined);
        }

        return true;
    }

    /// <summary>False when the state is past OPENED or a send is in progress.</summary>
    public bool TrySetWithCredentials(bool value)
    {
        if (_state is not (State.Unsent or State.Opened) || Sending)
        {
            return false;
        }

        WithCredentials = value;
        return true;
    }

    /// <summary>[XHR] <c>send()</c> steps 7 and 8: an empty body has nothing to upload.</summary>
    public void BeginSend(int bodyLength)
    {
        RequestBodyLength = bodyLength;
        UploadComplete = bodyLength == 0;
        Sending = true;
    }

    /// <summary>[XHR] "process request end-of-body": the whole body was sent.</summary>
    public void CompleteUpload() => UploadComplete = true;

    public string? GetResponseHeader(string name) => _responseHeaders.Get(name);

    /// <summary>The header list sorted and combined, with lower-case names, one
    /// <c>name: value</c> line per name.</summary>
    public string GetAllResponseHeaders()
    {
        var text = new StringBuilder();
        foreach (var name in _responseHeaders.Select(h => h.Key.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal))
        {
            text.Append(name).Append(": ").Append(_responseHeaders.Get(name)).Append("\r\n");
        }

        return text.ToString();
    }

    /// <summary>[XHR] <c>abort()</c>. Returns true when the request error steps
    /// apply: a sent request, or one that has headers or is loading. The state
    /// then ends as unsent, as it does for a done request.</summary>
    public bool Abort()
    {
        Aborted = true;
        var active = (_state == State.Opened && Sending) || _state is State.HeadersReceived or State.Loading;
        if (active)
        {
            Fail();
        }

        return active;
    }

    /// <summary>Called after the abort events have fired.</summary>
    public void ResetAfterAbort()
    {
        if (_state == State.Done)
        {
            _state = State.Unsent;
        }
    }

    /// <summary>[XHR] the request error steps: the response is a network error.</summary>
    public void Fail()
    {
        Status = 0;
        StatusText = "";
        ResponseURL = "";
        _responseText = null;
        Failed = true;
        ResponseBytes = default;
        _responseHeaders = new();
        UploadComplete = true;
        Sending = false;
        _state = State.Done;
    }

    /// <summary>Takes the whole response. Calls <paramref name="stateChanged"/>
    /// after each state change. Only asynchronous requests enter the
    /// headers-received and loading states. Calls
    /// <paramref name="beforeDone"/> before the done state, where the final
    /// progress event fires.</summary>
    public void Receive(NetworkResponse response, ReadOnlyMemory<byte> body, Action stateChanged, Action beforeDone)
    {
        Status = response.Status;
        StatusText = response.StatusText;
        ResponseURL = response.Url is { } url ? (url with { Fragment = null }).ToString() : "";
        _responseHeaders = response.Headers;
        ResponseBytes = body;
        _responseText = null;
        if (!Synchronous)
        {
            _state = State.HeadersReceived;
            stateChanged();
            _state = State.Loading;
            stateChanged();
        }

        beforeDone();
        _state = State.Done;
        Sending = false;
        stateChanged();
    }

    /// <summary>[XHR] <c>overrideMimeType()</c>. False in the LOADING and DONE states. A
    /// string that does not parse as a MIME type overrides with <c>application/octet-stream</c>.</summary>
    public bool TryOverrideMimeType(string mime)
    {
        if (_state is State.Loading or State.Done)
        {
            return false;
        }

        _overrideMimeType = MimeTypeRecord.Parse(mime) ?? MimeTypeRecord.Parse("application/octet-stream");
        return true;
    }

    /// <summary>Decodes an HTML <c>document</c> response: the final encoding, else the byte
    /// order mark and a <c>&lt;meta&gt;</c> prescan, else UTF-8.</summary>
    public DecodedHtml DecodeHtmlDocument() => FinalEncoding is { } name
        ? HtmlEncodingSniffer.DecodeWith(name, ResponseBytes.Span)
        : HtmlDecoding.Decode(null, ResponseBytes.Span, parentEncoding: WhatwgEncodingLabels.Canonical.Utf8);

    /// <summary>Decodes an XML <c>document</c> response by the XML encoding rules, where the
    /// final MIME type's charset counts as the transport charset.</summary>
    public DecodedHtml DecodeXmlDocument() =>
        FinalEncoding is { } name
            ? HtmlEncodingSniffer.DecodeWith(name, ResponseBytes.Span)
            : HtmlEncodingSniffer.DecodeXml(null, ResponseBytes.Span);

    private string DecodeText()
    {
        if (_state is not (State.Loading or State.Done))
        {
            return "";
        }

        if (FinalEncoding is { } name)
        {
            return HtmlEncodingSniffer.DecodeWith(name, ResponseBytes.Span).Text;
        }

        return ResponseType == XhrResponseType.Default && MimeSniffing.IsXml(FinalMimeType)
            ? HtmlEncodingSniffer.DecodeXml(null, ResponseBytes.Span).Text
            : HtmlEncodingSniffer.DecodeWith(WhatwgEncodingLabels.Canonical.Utf8, ResponseBytes.Span).Text;
    }
}
