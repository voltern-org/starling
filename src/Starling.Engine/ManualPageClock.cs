// SPDX-License-Identifier: Apache-2.0
namespace Starling.Engine;

/// <summary>A frame clock that the caller moves, for a <see cref="PageSession"/> that runs its frames at chosen
/// times, such as in a test. Each <see cref="PageSession.AdvanceAsync"/> call runs its frame at
/// <see cref="ElapsedMs"/> as it is when the call starts. The session never changes the clock.</summary>
/// <remarks>Not a <see cref="TimeProvider"/>: the value is a frame time measured from the shown document's commit,
/// not a point in absolute time.</remarks>
public sealed class ManualPageClock
{
    /// <summary>The frame time in milliseconds since the shown document committed. Starts at 0. Page time starts
    /// again at 0 when a navigation commits, so a time set after a navigation may be less than one set before it.
    /// Within one document, <see cref="PageSession.AdvanceAsync"/> rejects a time less than the last frame
    /// time.</summary>
    public long ElapsedMs { get; set; }
}
