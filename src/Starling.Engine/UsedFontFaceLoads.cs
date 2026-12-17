// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>
/// Loads the CSS-connected faces that page text uses after the load-time
/// font fetch: faces of <c>@font-face</c> rules that script added.
/// </summary>
internal sealed class UsedFontFaceLoads(
    FontFaceFetcher fetcher, FontFaceRegistry registry, Document document, BoxLayoutHost layout) : IAsyncDisposable
{
    private Dictionary<string, Task<byte[]?>>? _warming;
    private CancellationTokenSource? _stop;

    // Revisit a layout that load handlers used and may have changed. While the event loop
    // awaits another request, only download the bytes. FontFace state stays on the script thread.
    public void WarmWhileWaiting(CancellationToken ct)
    {
        if (fetcher.UsesLiveLoads || !layout.HasLayout || !EnsureDemand())
        {
            return;
        }

        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _warming = new(StringComparer.Ordinal);
        fetcher.WarmRequestedUrls(document, registry, _warming, _stop.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop is not null)
        {
            _stop.Cancel();
            await ((Task)Task.WhenAll(_warming!.Values)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }

    /// <summary>Lays the page out when an unloaded connected face exists,
    /// then loads the ones its text asked for.</summary>
    /// <returns>True when a load ran, so script has promises and events to
    /// settle and layout must run again.</returns>
    public Task<bool> LoadAsync(CancellationToken ct)
    {
        // A stepped host can drain load handlers after the live page took ownership.
        // Leave their requests on the same display timeline as all other live loads.
        if (fetcher.UsesLiveLoads)
        {
            return Task.FromResult(false);
        }

        var requested = layout.TakeRequestedFonts();
        return EnsureDemand() || requested is not null
            ? fetcher.LoadRequestedFacesAsync(document, registry, document.BaseUrl, requested, ct, _warming)
            : Task.FromResult(false);
    }

    private bool EnsureDemand()
    {
        foreach (var face in document.Fonts.Entries)
        {
            if (face.IsCssConnected && face.Status == FontFaceLoadStatus.Unloaded)
            {
                layout.EnsureLaidOut();
                return true;
            }
        }

        return false;
    }
}
