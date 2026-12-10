// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;

namespace Starling.Engine;

/// <summary>The clock a <see cref="PageSession"/> runs on for its life. Only a wall-clock session has a page loop,
/// so only it runs page work between host calls.</summary>
internal abstract class SessionClock
{
    private SessionClock()
    {
    }

    /// <summary>How the clock of the page's event loop moves.</summary>
    public abstract LoopClock LoopClock { get; }

    /// <summary>What a source calls when it queues work for the page between host calls, or null when nothing
    /// runs between host calls.</summary>
    public abstract Action? Signal { get; }

    /// <summary>Real time. The page loop runs the page's work as it arrives.</summary>
    public sealed class Wall : SessionClock
    {
        private readonly Action _signal;

        public Wall(PageLoop loop)
        {
            Loop = loop;
            _signal = loop.Signal;
        }

        public PageLoop Loop { get; }

        public override LoopClock LoopClock => LoopClock.Wall;

        public override Action? Signal => _signal;
    }

    /// <summary>A clock the caller moves. Only host calls run the page.</summary>
    public sealed class Manual(ManualPageClock clock) : SessionClock
    {
        public ManualPageClock Clock { get; } = clock;

        public override LoopClock LoopClock => LoopClock.Stepped;

        public override Action? Signal => null;
    }
}
