// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Paint;
using Starling.Url;
using CssFontFace = Starling.Css.FontLoading.FontFace;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Loads the CSS-connected faces a live page needs (CSS Font Loading 3 §2.2).
/// Fetches run off the script thread. Faces settle in <see cref="Pump"/>
/// so promises and events stay on the page's event loop.
/// </summary>
internal sealed class LiveFontLoads : IDisposable
{
    private sealed record Load(CssFontFace Face, Task<byte[]?> Data, double BlockEndMs, double SwapEndMs);

    private readonly FontFaceFetcher _fetcher;
    private readonly FontFaceRegistry _registry;
    private readonly Document _document;
    private readonly BoxLayoutHost _layout;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Load> _inFlight = [];
    private readonly List<CssFontFace> _connected = [];
    private readonly Action? _workQueued;
    private readonly Stopwatch? _wall;
    private double _nowMs;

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
        _wall = workQueued is null ? null : Stopwatch.StartNew();

        // The host can capture the first layout before it asks for a frame.
        Start();
    }

    public bool HasPendingLoads => _inFlight.Count != 0;

    public TimeSpan? UntilBlockEnds
    {
        get
        {
            if (_wall is null || _inFlight.Count == 0)
            {
                return null;
            }

            var next = double.PositiveInfinity;
            foreach (var load in _inFlight)
            {
                if (load.BlockEndMs > _nowMs)
                {
                    next = Math.Min(next, load.BlockEndMs);
                }
            }

            return double.IsFinite(next) ? TimeSpan.FromMilliseconds(Math.Max(0, next - _wall.Elapsed.TotalMilliseconds)) : null;
        }
    }

    /// <summary>Settles the faces whose fetches finished, then starts the
    /// loads of unloaded faces that layout asked for. Call on the thread that
    /// runs the page's script.</summary>
    /// <returns>True when a face settled or fallback visibility changed.</returns>
    public bool Pump(long? frameMs)
    {
        if (_disposed)
        {
            return false;
        }

        // Use full host intervals, not script time, which clamps long ticks.
        _nowMs = _wall?.Elapsed.TotalMilliseconds ?? frameMs ?? _nowMs;
        var version = _registry.Version;
        var settled = Settle();
        Start();
        return settled || version != _registry.Version;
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
        var pending = new PageLoop.PendingLoads();
        foreach (var load in _inFlight)
        {
            pending.Add(load.Data);
        }

        return pending.WhenSettled();
    }

    private bool Settle()
    {
        var settled = false;
        for (var i = _inFlight.Count - 1; i >= 0; i--)
        {
            var (face, data, blockEnd, swapEnd) = _inFlight[i];
            if (!data.IsCompleted)
            {
                if (_nowMs >= blockEnd)
                {
                    _registry.RevealFallback(face);
                }

                continue;
            }

            _inFlight.RemoveAt(i);
            settled = true;
            _registry.RevealFallback(face);
            if (!data.IsCompletedSuccessfully || data.Result is not { } bytes)
            {
                face.FailLoad();
            }
            else if (_nowMs >= swapEnd)
            {
                // A display timeout does not fail the download. Settle document.fonts
                // without handing the decoded bytes to the registry for layout.
                face.RecordUserAgentLoad(loaded: true);
            }
            else
            {
                face.CompleteLoad(bytes, _registry.CanDecode);
            }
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

        // CSS Fonts 4 §§3.2, 4.9. Use the block policy for auto and allow
        // optional the same brief first-paint delay as fallback, but no swap.
        var display = FontFaceParser.ParseDisplay(face.Display);
        var blockMs = display switch
        {
            FontDisplay.Swap => 0,
            FontDisplay.Optional or FontDisplay.Fallback => 100,
            _ => 3000,
        };
        var blockEnd = _nowMs + blockMs;
        var swapEnd = display switch
        {
            FontDisplay.Optional => blockEnd,
            FontDisplay.Fallback => blockEnd + 3000,
            _ => double.PositiveInfinity,
        };
        if (blockMs > 0)
        {
            _registry.BlockFallback(face);
        }

        var fetch = FetchAsync(face, baseUrl);
        PageLoop.SignalWhenDone(_workQueued, fetch);
        _inFlight.Add(new Load(face, fetch, blockEnd, swapEnd));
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
