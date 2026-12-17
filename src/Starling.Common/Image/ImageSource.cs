// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

/// <summary>
/// A decoded image as layout and paint see it: a static or animated
/// raster or a <see cref="VectorImage"/> that
/// rasterizes at the size it is drawn.
/// </summary>
public abstract class ImageSource
{
    private protected ImageSource()
    {
    }

    /// <summary>The image's natural dimensions for sizing.</summary>
    public abstract NaturalSize Natural { get; }

    /// <summary>The bytes the image holds while cached, for memory budgets.</summary>
    public abstract long ByteSize { get; }

    /// <summary>The size in CSS px the image takes with no specified size
    /// (CSS Images 3 §5.2) in a default object size of
    /// <paramref name="defaultWidth"/> x <paramref name="defaultHeight"/>.</summary>
    public (double Width, double Height) ConcreteSize(double defaultWidth, double defaultHeight)
        => Natural.Concrete(defaultWidth, defaultHeight);

    /// <summary>The image's pixels at its <see cref="ConcreteSize"/>, one
    /// device pixel per CSS pixel for a vector image. The caller must not
    /// dispose the result.</summary>
    public abstract DecodedImage PixelsAtConcreteSize(double defaultWidth, double defaultHeight);
}
