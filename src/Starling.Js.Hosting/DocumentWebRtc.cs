// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Net.WebRtc;

namespace Starling.Js.Hosting;

/// <summary>
/// Whether the host lets each document's script use WebRTC. The host sets it
/// on a top-level document. A frame's document uses its container's setting.
/// A document with no setting is denied.
/// </summary>
public static class DocumentWebRtc
{
    private static readonly ConditionalWeakTable<Document, object> Allowed = [];
    private static readonly object Granted = new();

    public static void Set(Document document, WebRtcNetworkAccess access)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (access == WebRtcNetworkAccess.Allowed)
        {
            Allowed.AddOrUpdate(document, Granted);
        }
        else
        {
            Allowed.Remove(document);
        }
    }

    public static WebRtcNetworkAccess For(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        for (var current = document; current is not null; current = FrameContext.FrameOf(current)?.OwnerDocument)
        {
            if (Allowed.TryGetValue(current, out _))
            {
                return WebRtcNetworkAccess.Allowed;
            }
        }

        return WebRtcNetworkAccess.Denied;
    }
}
