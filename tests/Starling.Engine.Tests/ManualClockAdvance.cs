// SPDX-License-Identifier: Apache-2.0
namespace Starling.Engine.Tests;

internal static class ManualClockAdvance
{
    /// <summary>Sets <paramref name="clock"/>, the clock <paramref name="session"/> was created with, to
    /// <paramref name="elapsedMs"/>, then runs the session's frame at that time.</summary>
    public static Task<PageState> AdvanceAsync(this PageSession session, ManualPageClock clock, long elapsedMs, CancellationToken ct = default)
    {
        clock.ElapsedMs = elapsedMs;
        return session.AdvanceAsync(ct);
    }
}
