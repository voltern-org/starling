// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>Whether a frame paints scrollbars over its scroll containers, its viewport and the documents of its frames.</summary>
public enum ScrollbarMode
{
    None = 0,

    /// <summary>A thin bar that takes no layout space and paints at rest on each axis that shows one.</summary>
    Overlay,
}
