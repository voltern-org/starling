// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Transforms;

/// <summary>
/// The authored transform function name, kept on interpolation results so a
/// derived function can serialize as its matching primitive and shorthand.
/// </summary>
internal enum TransformFunctionSyntax
{
    Unknown,
    Translate,
    TranslateX,
    TranslateY,
    TranslateZ,
    Translate3D,
    Scale,
    ScaleX,
    ScaleY,
    ScaleZ,
    Scale3D,
    Rotate,
    RotateX,
    RotateY,
    RotateZ,
    Rotate3D,
    Skew,
    SkewX,
    SkewY,
    Perspective,
    Matrix,
    Matrix3D,
}
