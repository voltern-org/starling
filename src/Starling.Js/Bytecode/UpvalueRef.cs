// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Bytecode;

/// <summary>
/// Where a closure finds one captured cell in the frame that creates it. When
/// <see cref="IsLocalCapture"/> is true, <see cref="Index"/> is a local slot of
/// that frame; otherwise it is an index into that frame's upvalues (the capture
/// chains through an intermediate function).
/// </summary>
internal readonly record struct UpvalueRef(bool IsLocalCapture, int Index);
