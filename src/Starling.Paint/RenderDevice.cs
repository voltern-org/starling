// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Paint;

public sealed class RenderDeviceLostException : InvalidOperationException
{
    public RenderDeviceLostException() : this("The render device was lost. Create an output on a replacement device.") { }
    public RenderDeviceLostException(string message) : base(message) { }
    public RenderDeviceLostException(string message, Exception inner) : base(message, inner) { }
}

public interface IRenderDevice<TView>
{
    /// <summary>Permanent loss invalidates all slots, including accepted frames. Must not block.</summary>
    bool IsLost => false;

    /// <summary>
    /// Returns a completed read lease. Reject unsupported operations before writing.
    /// The caller releases previous after submission, even on failure. Only an exclusive
    /// target matching DamageBase may receive a partial replay. Otherwise replay in full.
    /// </summary>
    ValueTask<IFrameLease<TView>> SubmitAsync(RenderPlan plan, IFrameLease<TView>? previous, CancellationToken cancellationToken);
}
