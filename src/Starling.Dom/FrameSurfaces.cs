// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;

namespace Starling.Dom;

/// <summary>How a page host paints the frames of one document.</summary>
/// <param name="Paint">Snapshots the document that a frame element shows at the size of
/// its content box, given in CSS pixels, with the scrollbars of the given mode. Null when
/// the frame shows nothing.</param>
/// <param name="ContentVersion">Advances whenever any frame of the document would paint differently.</param>
public sealed record FrameSurfaceHost(Func<Element, int, int, ScrollbarMode, ImageSource?> Paint, Func<int> ContentVersion);

/// <summary>
/// The paint-time view of the documents that <c>&lt;iframe&gt;</c> elements show.
/// A frame's document changes without a layout of its parent, so paint asks for
/// the frame's current scene when it draws the frame's box.
/// </summary>
public static class FrameSurfaces
{
    private static readonly ConditionalWeakTable<Document, FrameSurfaceHost> Hosts = new();

    /// <summary>Makes <paramref name="host"/> paint the frames of <paramref name="document"/>,
    /// replacing any earlier host.</summary>
    public static void Attach(Document document, FrameSurfaceHost host)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(host);
        Hosts.AddOrUpdate(document, host);
    }

    /// <summary>Stops painting the frames of <paramref name="document"/> through <paramref name="host"/>.</summary>
    public static void Detach(Document document, FrameSurfaceHost host)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Hosts.TryGetValue(document, out var current) && ReferenceEquals(current, host))
        {
            Hosts.Remove(document);
        }
    }

    /// <summary>The scene of the document <paramref name="frame"/> shows, laid out at
    /// <paramref name="width"/> by <paramref name="height"/> CSS pixels with the scrollbars of
    /// <paramref name="scrollbars"/>. Null when the frame's document has no host or the frame
    /// shows nothing.</summary>
    public static ImageSource? Snapshot(Element frame, int width, int height, ScrollbarMode scrollbars)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.OwnerDocument is { } document && Hosts.TryGetValue(document, out var host)
            ? host.Paint(frame, width, height, scrollbars)
            : null;
    }

    /// <summary>Advances whenever a frame of <paramref name="document"/> would paint differently.</summary>
    public static int ContentVersion(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Hosts.TryGetValue(document, out var host) ? host.ContentVersion() : 0;
    }
}
