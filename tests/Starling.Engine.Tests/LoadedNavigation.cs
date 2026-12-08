// SPDX-License-Identifier: Apache-2.0
using Starling.Common;

namespace Starling.Engine.Tests;

/// <summary>Session loads that return once the page has fired <c>load</c>, for tests that read the loaded page.</summary>
internal static class LoadedNavigation
{
    public static Task<Result<PageState, RenderError>> NavigateLoadedAsync(this PageSession session, string url, CancellationToken ct = default)
        => LoadedAsync(session, session.NavigateAsync(url, ct), ct);

    public static Task<Result<PageState, RenderError>> BackLoadedAsync(this PageSession session, CancellationToken ct = default)
        => LoadedAsync(session, session.BackAsync(ct), ct);

    public static Task<Result<PageState, RenderError>> ForwardLoadedAsync(this PageSession session, CancellationToken ct = default)
        => LoadedAsync(session, session.ForwardAsync(ct), ct);

    public static Task<Result<PageState, RenderError>> ReloadLoadedAsync(this PageSession session, CancellationToken ct = default)
        => LoadedAsync(session, session.ReloadAsync(ct), ct);

    private static async Task<Result<PageState, RenderError>> LoadedAsync(PageSession session, Task<Result<PageState, RenderError>> load, CancellationToken ct)
    {
        var result = await load.ConfigureAwait(false);
        if (result.IsErr)
        {
            return result;
        }

        // A later call reports no navigation of its own, so keep what this load did with its response.
        var loaded = await session.WhenLoadedAsync(ct).ConfigureAwait(false);
        return Result<PageState, RenderError>.Ok(loaded with { Navigation = result.Value.Navigation });
    }
}
