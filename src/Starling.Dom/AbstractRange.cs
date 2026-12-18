// SPDX-License-Identifier: Apache-2.0

namespace Starling.Dom;

/// <summary>Opaque ranges expose offsets but hide both boundary nodes.</summary>
public interface IAbstractRange
{
    Node? StartContainer { get; }

    int StartOffset { get; }

    Node? EndContainer { get; }

    int EndOffset { get; }

    bool Collapsed { get; }
}

/// <summary>DOM §5.4 StaticRangeInit.</summary>
public sealed record StaticRangeInit(Node StartContainer, int StartOffset, Node EndContainer, int EndOffset);

/// <summary>DOM §5.4 StaticRange. Its boundary points do not follow tree
/// mutations, and an offset can be larger than the length of its node.</summary>
public sealed class StaticRange : IAbstractRange
{
    /// <summary>DOM §5.4 new StaticRange(init).</summary>
    /// <exception cref="DomRangeException">InvalidNodeTypeError when a boundary
    /// node is a DocumentType or an Attr.</exception>
    public StaticRange(StaticRangeInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        if (init.StartContainer is DocumentType or AttrNode || init.EndContainer is DocumentType or AttrNode)
        {
            throw DomRangeException.Create("InvalidNodeTypeError",
                "StaticRange: a boundary point cannot be a DocumentType or Attr node");
        }

        StartContainer = init.StartContainer;
        StartOffset = init.StartOffset;
        EndContainer = init.EndContainer;
        EndOffset = init.EndOffset;
    }

    public Node StartContainer { get; }

    public int StartOffset { get; }

    public Node EndContainer { get; }

    public int EndOffset { get; }

    public bool Collapsed => ReferenceEquals(StartContainer, EndContainer) && StartOffset == EndOffset;
}
