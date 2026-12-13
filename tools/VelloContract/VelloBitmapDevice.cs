// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Paint.Backend;

namespace Starling.Paint;

public sealed class VelloBitmapDevice : IRenderDevice<BitmapView>
{
    ValueTask<IFrameLease<BitmapView>> IRenderDevice<BitmapView>.SubmitAsync(
        RenderPlan plan, IFrameLease<BitmapView>? previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        plan.Preflight(static _ => true);
        using var backend = new VelloBackend(FontResolver.Default, plan.WebFonts);

        // This adapter has no exclusive slot. Always replay into new storage.
        var bitmap = backend.Render(plan.List, plan.Viewport, plan.Scale);
        return ValueTask.FromResult(BitmapFrames.Own(bitmap, plan.Scale));
    }
}
