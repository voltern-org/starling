// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Html.Canvas;
using Starling.Js.Runtime;
using PixelFormat = Starling.Html.Canvas.ImageDataPixelFormat;
using Value = Starling.Js.Hosting.SerializedValue;

namespace Starling.Bindings;

internal static partial class CanvasBindings
{
    internal static JsValue DataArray(JsRealm realm, ImageData data) =>
        DataArrays.TryGetValue(data, out var array)
            ? JsValue.Object(array)
            : throw DomExceptionBinding.Throw(realm, "DataCloneError", "The ImageData has no backing array.");

    internal static JsObject RestoreImageData(JsRealm realm, Value.ImageData data, JsTypedArray array)
    {
        if (!IdlInterfaces.TryGetDefined(realm, "ImageData", out _, out _))
        {
            throw DomExceptionBinding.Throw(realm, "DataCloneError", "ImageData is not exposed here.");
        }

        var format = data.Format.Float16 ? PixelFormat.RgbaFloat16 : PixelFormat.RgbaUnorm8;
        var image = Translating(realm, () => ImageData.Wrap(new TypedArrayPixels(array),
            data.Width, data.Height, CanvasColors.Space(data.Format), format));
        DataArrays.Add(image, array);
        return IdlInterfaces.Wrap(realm, image).AsObject;
    }

    internal static JsObject RestoreOffscreenCanvas(JsRealm realm, Value.TransferredCanvas canvas)
    {
        if (!IdlInterfaces.TryGetDefined(realm, "OffscreenCanvas", out _, out _) ||
            HostForRealm(realm) is not { } host || canvas.AgentCluster != AgentClusters.Of(realm))
        {
            throw DomExceptionBinding.Throw(realm, "DataCloneError", "OffscreenCanvas cannot be transferred to this realm.");
        }

        var restored = new OffscreenCanvas(host, canvas.Width, canvas.Height)
        {
            FilterDocument = IdlInterfaces.IsWorker(realm) ? null : WindowBinding.AssociatedDocument(realm),
            InheritedLanguage = canvas.Language,
            InheritedRightToLeft = canvas.RightToLeft,
        };
        if (canvas.Placeholder is { } placeholder)
        {
            restored.AttachPlaceholder(placeholder, action => WindowEventLoop.Post(realm, action));
        }

        return IdlInterfaces.Wrap(realm, restored).AsObject;
    }

    internal static DecodedImage CopyBitmap(JsRealm realm, ImageBitmap bitmap) =>
        Translating(realm, bitmap.Serialize);

    internal static JsObject RestoreBitmap(JsRealm realm, Value.ImageBitmap bitmap)
    {
        if (!IdlInterfaces.TryGetDefined(realm, "ImageBitmap", out _, out _) || bitmap.Pixels is not { } pixels)
        {
            throw DomExceptionBinding.Throw(realm, "DataCloneError", "The ImageBitmap is unavailable here.");
        }

        var image = Translating(realm, () => ImageBitmap.Deserialize(pixels, PixelsForRealm(realm)));
        return IdlInterfaces.Wrap(realm, image).AsObject;
    }
}
