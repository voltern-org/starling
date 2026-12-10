// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>How the clock of a page's event loop moves. A page and all its frames have one for their life.</summary>
public enum LoopClock
{
    Unset = 0,

    /// <summary>Only host frames and the load move the clock. Each host frame gives a time. The load runs timers and
    /// animation frames ahead of real time in steps, up to a clock budget, before the page is handed over. Script
    /// run time inside a task passes on the clock.</summary>
    Stepped = 1,

    /// <summary>The clock is the real time since the document's time origin each time it is read. Nothing
    /// moves it ahead of real time. Timers run in the steps that run tasks once their delay has passed.</summary>
    Wall = 2,
}
