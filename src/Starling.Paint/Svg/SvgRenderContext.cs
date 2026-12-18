// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;

namespace Starling.Paint.Svg;

/// <summary>The state one draw of a render tree threads down the tree.</summary>
internal sealed class SvgRenderContext(ISvgReferences refs, Vector2 viewport)
{
    public ISvgReferences Refs { get; } = refs;

    /// <summary>The user-space size percentages resolve against.</summary>
    public Vector2 Viewport { get; set; } = viewport;

    /// <summary>Offscreen images a brush samples after the call that made
    /// them returns, disposed when the draw ends.</summary>
    public List<IDisposable> Pending { get; } = [];

    /// <summary>How deep reference chains nest; past a limit a reference draws nothing.</summary>
    public int RefDepth { get; set; }

    /// <summary>Referenced nodes being expanded; one met again is a cycle.</summary>
    public HashSet<SvgNode> ActiveRefs { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The active clip region in device pixels, or null.</summary>
    public IPath? ClipDevice { get; set; }

    /// <summary>The device size, which effect layers take.</summary>
    public int DeviceWidth { get; init; }

    public int DeviceHeight { get; init; }

    /// <summary>Device pixels per host unit, which a non-scaling stroke's width is in.</summary>
    public float HostScale { get; init; } = 1f;

    /// <summary>In a partial redraw, the device rect outside which nothing draws; null for a full draw.</summary>
    public RectangleF? Cull { get; init; }

    /// <summary>The map from root user space to the device, when the draw records bounds.</summary>
    public Matrix3x2? RootToDevice { get; init; }

    /// <summary>How many references deep the walk is: content drawn for a
    /// use, pattern, mask, marker or effect rather than in its own place.</summary>
    public int Indirect { get; set; }

    /// <summary>Set when a partial redraw met content that draws outside its
    /// shape's bounds, so the redraw must be a full one.</summary>
    public bool NeedsFullDraw { get; set; }

    /// <summary>Nodes whose filter or mask is being applied.</summary>
    public HashSet<SvgNode> ActiveEffects { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>Receives each reference the draw resolves, or null.</summary>
    public ISvgDependencySink? Dependencies { get; init; }

    /// <summary>Notes that <paramref name="user"/> drew from <paramref name="resource"/>.</summary>
    public void Track(SvgNode user, SvgNode resource) => Dependencies?.Reference(user, resource);

    /// <summary>Notes that <paramref name="user"/> named an id no node has.</summary>
    public void TrackMissing(SvgNode user, string id) => Dependencies?.Missing(user, id);
}

/// <summary>Takes the references a draw resolves, so a change to a resource can find its users.</summary>
internal interface ISvgDependencySink
{
    void Reference(SvgNode user, SvgNode resource);

    void Missing(SvgNode user, string id);
}
