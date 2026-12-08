// SPDX-License-Identifier: Apache-2.0
namespace Starling.Engine;

/// <summary>
/// The mouse cursor a page asks for, one per CSS <c>cursor</c> keyword. The engine resolves <c>auto</c> and
/// image cursors to one of these. The values match the <c>STARLING_CURSOR_*</c> constants in starling.h.
/// </summary>
public enum PageCursor
{
    Default = 0,
    None = 1,
    ContextMenu = 2,
    Help = 3,
    Pointer = 4,
    Progress = 5,
    Wait = 6,
    Cell = 7,
    Crosshair = 8,
    Text = 9,
    VerticalText = 10,
    Alias = 11,
    Copy = 12,
    Move = 13,
    NoDrop = 14,
    NotAllowed = 15,
    Grab = 16,
    Grabbing = 17,
    AllScroll = 18,
    ColResize = 19,
    RowResize = 20,
    NResize = 21,
    EResize = 22,
    SResize = 23,
    WResize = 24,
    NeResize = 25,
    NwResize = 26,
    SeResize = 27,
    SwResize = 28,
    EwResize = 29,
    NsResize = 30,
    NeswResize = 31,
    NwseResize = 32,
    ZoomIn = 33,
    ZoomOut = 34,
}
