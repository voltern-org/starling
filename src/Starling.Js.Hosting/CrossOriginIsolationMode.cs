// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>[HTML] A browsing context group's cross-origin isolation mode. Starling runs every group in the host's
/// process, so it never chooses "concrete", which grants the cross-origin isolated capability.</summary>
public enum CrossOriginIsolationMode
{
    None,
    Logical,
}
