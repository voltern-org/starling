// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Engine.Tests;

internal static class FrameExports
{
    public static async Task<RenderedBitmap> ExportFrameAsync(this PageSession session, CancellationToken cancellationToken)
    {
        using var lease = await session.BitmapOutput.AcquireAsync(cancellationToken);
        return await lease.ExportAsync(cancellationToken);
    }
}
