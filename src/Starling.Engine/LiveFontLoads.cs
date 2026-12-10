// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Paint;
using Starling.Url;
using CssFontFace = Starling.Css.FontLoading.FontFace;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Loads the CSS-connected faces a live page first needs after its load:
/// faces of rules that script adds, and faces that text laid out later asks
/// for (CSS Font Loading 3 §2.2). Fetches run off the script thread; each
/// face settles in <see cref="Pump"/>, which runs on it, so promises and
/// events stay on the page's event loop. Text shows in fallback faces until
/// a face arrives, then lays out with it.
/// </summary>
internal sealed class LiveFontLoads : IDisposable
{
    private readonly FontFaceFetcher _fetcher;
    private readonly FontFaceRegistry _registry;
    private readonly Document _document;
    private readonly BoxLayoutHost _layout;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(CssFontFace Face, Task<byte[]?> Data)> _inFlight = [];
    private readonly List<CssFontFace> _connected = [];
    private readonly Action? _workQueued;

    // The requests and faces the last demand check saw; a frame with neither
    // changed skips the check.
    private int _checkedRequests = -1;
    private IReadOnlyList<CssFontFace>? _checkedEntries;
    private int _checkedEntryCount = -1;
    private bool _disposed;

    public LiveFontLoads(FontFaceFetcher fetcher, FontFaceRegistry registry, Document document, BoxLayoutHost layout, Action? workQueued)
    {
        _workQueued = workQueued;
        _fetcher = fetcher;
        _registry = registry;
        _document = document;
        _layout = layout;
    }

    /// <summary>Settles the faces whose fetches finished, then starts the
    /// loads of unloaded faces that layout asked for. Call on the thread that
    /// runs the page's script.</summary>
    /// <returns>True when a face settled.</returns>
    public bool Pump()
    {
        if (_disposed)
        {
            return false;
        }

        var settled = Settle();
        Start();
        return settled;
    }

    /// <summary>True when the next <see cref="Pump"/> may start a fetch: layout asked for a face, or the faces or
    /// the fonts that text uses changed since the last pump looked.</summary>
    public bool HasLoadsToStart => !_disposed && (_layout.HasRequestedFonts
        || _registry.RequestedCount != _checkedRequests
        || !ReferenceEquals(_document.Fonts.Entries, _checkedEntries)
        || _document.Fonts.Entries.Count != _checkedEntryCount);

    /// <summary>Completes when the fetches in flight now have finished.</summary>
    public Task WhenFetchesSettle()
    {
        if (_inFlight.Count == 0)
        {
            return Task.CompletedTask;
        }

        var fetches = new Task[_inFlight.Count];
        for (var i = 0; i < fetches.Length; i++)
        {
            fetches[i] = _inFlight[i].Data;
        }

        return Task.WhenAll(fetches).ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    private bool Settle()
    {
        var settled = false;
        for (var i = _inFlight.Count - 1; i >= 0; i--)
        {
            var (face, data) = _inFlight[i];
            if (!data.IsCompleted)
            {
                continue;
            }

            _inFlight.RemoveAt(i);
            settled = true;
            if (data.IsCompletedSuccessfully && data.Result is { } bytes && face.CompleteLoad(bytes, _registry.CanDecode))
            {
                continue;
            }

            face.FailLoad();
        }

        return settled;
    }

    private void Start()
    {
        if (_layout.TakeRequestedFonts() is { } requested)
        {
            foreach (var face in requested)
            {
                if (face.Status == FontFaceLoadStatus.Loading)
                {
                    StartFetch(face);
                }
            }
        }

        var entries = _document.Fonts.Entries;
        var requests = _registry.RequestedCount;
        if (requests == _checkedRequests && ReferenceEquals(entries, _checkedEntries) && entries.Count == _checkedEntryCount)
        {
            return;
        }

        _checkedRequests = requests;
        _checkedEntries = entries;
        _checkedEntryCount = entries.Count;
        var anyUnloaded = false;
        foreach (var face in entries)
        {
            if (face.IsCssConnected && face.Status == FontFaceLoadStatus.Unloaded)
            {
                anyUnloaded = true;
                break;
            }
        }

        if (!anyUnloaded)
        {
            return;
        }

        // Matching runs over every face of a family, loaded or not, so a
        // loaded face that wins keeps an unloaded one from loading.
        _connected.Clear();
        foreach (var face in entries)
        {
            if (face.IsCssConnected)
            {
                _connected.Add(face);
            }
        }

        var uses = _registry.RequestedFonts().Select(static spec => new FontUse(spec, CodePoints: null));
        var needed = FontFaceDemand.Needed(_connected, static f => f.FamilyName, static f => f.UnicodeRanges, uses);
        for (var i = 0; i < _connected.Count; i++)
        {
            var face = _connected[i];
            if (!needed[i] || face.Status != FontFaceLoadStatus.Unloaded || !face.TryBeginLoad())
            {
                continue;
            }

            StartFetch(face);
        }

        _connected.Clear();
    }

    private void StartFetch(CssFontFace face)
    {
        if (FontFaceFetcher.TryLoadLocal(face, _registry))
        {
            return;
        }

        var baseUrl = face.BaseUrl is { } sheetUrl && UrlParser.Parse(sheetUrl) is { IsOk: true } parsed ? parsed.Value : _document.BaseUrl;
        var fetch = FetchAsync(face, baseUrl);
        PageLoop.SignalWhenDone(_workQueued, fetch);
        _inFlight.Add((face, fetch));
    }

    private Task<byte[]?> FetchAsync(CssFontFace face, StarlingUrl baseUrl) =>
        Task.Run(() => _fetcher.FetchFaceDataAsync(face, baseUrl, _registry.CanDecode, _stop.Token), _stop.Token);

    /// <summary>Cancels the fetches in flight. Their faces never settle: the
    /// page that would observe them is gone.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        _inFlight.Clear();
        _fetcher.Dispose();
    }
}
