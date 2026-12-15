// SPDX-License-Identifier: Apache-2.0
using System.Text.Json.Serialization;

namespace Starling.Ipc;

/// <summary>
/// Messages between <see cref="IsolatedPageSession"/> and its page worker process. The host sends
/// <see cref="IpcMessageKind.Hello"/>, which the worker answers with <see cref="IpcMessageKind.HelloAck"/> listing
/// <see cref="Start"/>, then <see cref="Start"/>, which the worker answers with <see cref="Started"/>. Each later
/// request except <see cref="Cancel"/> gets exactly one answer with the request's message ID: <see cref="State"/>, <see cref="Frame"/> followed by
/// the frame's RGBA bytes, <see cref="Audio"/> followed by interleaved samples, <see cref="FrameUnchanged"/>, or <see cref="IpcMessageKind.Error"/>. The worker runs
/// requests one at a time in the order they arrive. <see cref="Cancel"/> cancels a request that has not answered.
/// The end of the worker's input cancels every request and ends the worker.
/// </summary>
public static class PageWorkerKind
{
    public const string Start = "pageStart";
    public const string Started = "pageStarted";
    public const string Navigate = "pageNavigate";
    public const string Back = "pageBack";
    public const string Forward = "pageForward";
    public const string Advance = "pageAdvance";
    public const string GetState = "pageGetState";
    public const string Resize = "pageResize";
    public const string SetDeviceScale = "pageSetDeviceScale";
    public const string Present = "pagePresent";
    public const string ReadAudio = "pageReadAudio";
    public const string Audio = "pageAudio";
    public const string PointerMove = "pagePointerMove";
    public const string PointerDown = "pagePointerDown";
    public const string PointerUp = "pagePointerUp";
    public const string Click = "pageClick";
    public const string Scroll = "pageScroll";
    public const string TypeText = "pageTypeText";
    public const string PressKey = "pagePressKey";
    public const string CompositionUpdate = "pageCompositionUpdate";
    public const string CompositionCommit = "pageCompositionCommit";
    public const string CompositionCancel = "pageCompositionCancel";
    public const string Cancel = "pageCancel";
    public const string State = "pageState";
    public const string Frame = "pageFrame";
    public const string FrameUnchanged = "pageFrameUnchanged";
}

/// <summary>The <see cref="IpcError.Code"/> values of a page worker's error answers.</summary>
public static class PageWorkerErrorCode
{
    /// <summary>A navigation, or a click or release that navigated, failed to load. The page stays usable.</summary>
    public const string NavigationFailed = "navigationFailed";

    /// <summary>A host navigation, back or forward reached a URL or redirect location outside the worker's
    /// <see cref="PageStartRequest.SiteUrl"/> site. The worker made no request there, and the page stays.
    /// <see cref="IsolatedPageException.CrossSite"/> holds the navigation to load in another worker, if any.</summary>
    public const string CrossSite = "crossSite";

    /// <summary>The request threw in the worker. The page stays usable.</summary>
    public const string Failed = "failed";

    public const string Canceled = "canceled";

    /// <summary>The worker exited or broke the protocol. The host sets this code; the worker never sends it.</summary>
    public const string WorkerExited = "workerExited";
}

public enum PageMouseButton
{
    Unset = 0,
    Primary = 1,
    Auxiliary = 2,
    Secondary = 3,
}

[Flags]
public enum PageKeyModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8,
}

public sealed record PageStartRequest
{
    /// <summary>The viewport width in CSS px.</summary>
    public required int Width { get; init; }

    /// <summary>The viewport height in CSS px.</summary>
    public required int Height { get; init; }

    /// <summary>The default font size in CSS px.</summary>
    public required float FontSize { get; init; }

    /// <summary>
    /// True gives page script WebRTC peer connections and data channels, which open UDP sockets and reveal the
    /// machine's local addresses to the page and its peers. False or null, including from a host that predates this
    /// member, leaves WebRTC off: the interfaces do not exist.
    /// </summary>
    public bool? AllowWebRtc { get; init; }

    /// <summary>
    /// A URL whose site binds the worker, such as <c>https://example.com/</c>, or null for no binding. A bound worker
    /// loads a top-level document only from that site: a host navigation, back or forward that reaches another site,
    /// first or through a redirect, fails with <see cref="PageWorkerErrorCode.CrossSite"/>. A navigation that the
    /// page starts there, such as a link click, fails in the page, the page stays, and the request's state reports it
    /// in <see cref="IsolatedPageState.CrossSite"/>. The URL must have an origin
    /// with a host, such as an HTTP(S) URL; otherwise the start fails.
    /// </summary>
    public string? SiteUrl { get; init; }
}

/// <summary>The payload of a request or answer that carries no data.</summary>
public sealed record PageEmpty;

public sealed record PageNavigateRequest(string Url);

/// <summary>A new viewport size.</summary>
/// <param name="Width">The viewport width in CSS px.</param>
/// <param name="Height">The viewport height in CSS px.</param>
public sealed record PageResizeRequest(int Width, int Height);

/// <summary>A new device scale.</summary>
/// <param name="Scale">Device pixels per CSS pixel. Finite and positive.</param>
public sealed record PageScaleRequest(double Scale);

/// <summary>A viewport point in CSS px.</summary>
public sealed record PagePointRequest(double X, double Y);

/// <summary>A button press or release at a viewport point in CSS px.</summary>
public sealed record PageButtonRequest(double X, double Y, PageMouseButton Button, PageKeyModifiers Modifiers);

/// <summary>A wheel scroll at a viewport point. The deltas are in CSS px.</summary>
public sealed record PageScrollRequest(double X, double Y, double DeltaX, double DeltaY);

public sealed record PageTextRequest(string Text);

/// <summary>A key press.</summary>
/// <param name="Key">A key value from the UI Events KeyboardEvent key values, such as <c>Enter</c> or <c>a</c>.</param>
/// <param name="Modifiers">The modifier keys held during the press.</param>
public sealed record PageKeyRequest(string Key, PageKeyModifiers Modifiers);

/// <summary>Cancels a request that has not answered. The worker sends no answer to it.</summary>
/// <param name="RequestId">The message ID of the request to cancel.</param>
public sealed record PageCancelRequest(long RequestId);

/// <summary>A snapshot of the worker's page after a request. Null members are written, because they are required.</summary>
public sealed record IsolatedPageState
{
    /// <summary>The current session history entry's URL, or null before the first navigation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? Url { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? Title { get; init; }

    /// <summary>The viewport width in CSS px.</summary>
    public required int Width { get; init; }

    /// <summary>The viewport height in CSS px.</summary>
    public required int Height { get; init; }

    /// <summary>The page's scroll offset in CSS px.</summary>
    public required double ScrollX { get; init; }

    /// <summary>The page's scroll offset in CSS px.</summary>
    public required double ScrollY { get; init; }

    public required bool CanGoBack { get; init; }

    public required bool CanGoForward { get; init; }

    /// <summary>The top-level response's status, or null for a page without one, such as a file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required int? HttpStatus { get; init; }

    /// <summary>True until the shown document fires <c>load</c> or its load ends.</summary>
    public required bool Loading { get; init; }

    /// <summary>A navigation the page started during this request that reached another site, which the worker
    /// refused before any request there. Null when the request started none, and from a worker that predates this
    /// member.</summary>
    public PageCrossSiteNavigation? CrossSite { get; init; }
}

/// <summary>A top-level navigation outside a worker's <see cref="PageStartRequest.SiteUrl"/> site, for the host to
/// load in a worker bound to the URL's site. It holds only the URL and method: no body, referrer or initiator.</summary>
/// <param name="Url">The HTTP(S) URL the navigation reached: its first URL or a redirect location.</param>
/// <param name="Method"><c>GET</c> or <c>POST</c>. The POST body is not sent to the host, so a host cannot repeat a
/// POST. Loading its URL with <see cref="IsolatedPageSession.NavigateAsync"/> would send a GET instead.</param>
public sealed record PageCrossSiteNavigation(string Url, string Method);

/// <summary>Precedes <paramref name="ByteCount"/> bytes of RGBA pixels, row by row from the top left.</summary>
/// <param name="Width">The frame width in device pixels.</param>
/// <param name="Height">The frame height in device pixels.</param>
/// <param name="ByteCount">Width times height times 4.</param>
public sealed record PageFrame(int Width, int Height, int ByteCount);

/// <summary>Format of a page audio request and its answer. The answer precedes SampleCount interleaved
/// 32-bit floats in host byte order. SampleRate counts frames per second.</summary>
public sealed record PageAudioBlock(int SampleCount, int SampleRate, int Channels)
{
    public const int MaxSamples = 65536;

    [JsonIgnore]
    public bool IsValid => SampleCount is > 0 and <= MaxSamples && SampleRate > 0 && Channels > 0 && SampleCount % Channels == 0;
}
