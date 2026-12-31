// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;
using Starling.Html.WebGL;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using PixelFormat = Starling.Html.Canvas.ImageDataPixelFormat;

namespace Starling.Bindings;

/// <summary>
/// The script side of HTML §4.12.5 canvas members the generator cannot
/// convert: overloads, unions, sequences, <c>[EnforceRange]</c> integers and
/// the typed arrays of <c>ImageData</c>.
/// </summary>
internal static partial class CanvasBindings
{
    private const double MinLong = int.MinValue;
    private const double MaxLong = int.MaxValue;

    // The image data budget of a realm whose host gives its window no canvases.
    private const long HostlessPixelBytes = 512L * 1024 * 1024;

    private static readonly ConditionalWeakTable<JsRealm, CanvasHost> Hosts = new();
    private static readonly ConditionalWeakTable<JsRealm, PixelScope> HostlessPixels = new();
    private static readonly ConditionalWeakTable<ImageData, JsTypedArray> DataArrays = new();

    /// <summary>Gives the realm's canvases a host. Without one,
    /// <c>getContext('2d')</c> returns null.</summary>
    internal static void Install(JsRealm realm, CanvasHost? host)
    {
        InstallWorker(realm, host);
        CanvasElementBindings.Install(realm);
    }

    /// <summary>The canvas interfaces that workers expose: those of
    /// <see cref="Install(JsRealm, CanvasHost?)"/> without the canvas element
    /// and window members.</summary>
    internal static void InstallWorker(JsRealm realm, CanvasHost? host)
    {
        if (host is not null)
        {
            Hosts.AddOrUpdate(realm, host);
        }

        Install(realm);
        // HTML §4.12.5.3: an OffscreenCanvas is its own event target.
        IdlInterfaces.RegisterWrapper<OffscreenCanvas>(realm, (prototype, canvas) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, canvas);
            EventTargetBinding.BindWrapper(wrapper, canvas);
            return wrapper;
        });
        var offscreen = IdlInterfaces.ExistingPrototype(realm, "OffscreenCanvas");
        EventTargetBinding.DefineEventHandlerAccessor(realm, offscreen, "contextlost", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, offscreen, "contextrestored", reflectWindow: false);
    }

    /// <summary>The host with the computed styles <paramref name="layout"/>
    /// gives for elements of <paramref name="document"/>. Elements of other
    /// documents, such as those of a frame sharing the host, have none.</summary>
    internal static CanvasHost WithStyles(CanvasHost host, ILayoutHost layout, Document document) => host with
    {
        StyleOf = element => element.OwnerDocument == document ? ComputedStyle(layout, document, element) : null,
        LengthUnitOf = (element, unit) => element.OwnerDocument == document ? layout.GetLengthUnit(element, unit) : null,
    };

    private static CanvasElementStyle ComputedStyle(ILayoutHost layout, Document document, Element element)
    {
        var colorText = layout.GetComputedProperty(element, "color");
        var color = CanvasCssSyntax.TryParseColor(colorText, static () => CanvasColor.Black, out var parsed)
            ? parsed
            : CanvasColor.Black;
        var fontSize = Pixels(layout.GetComputedProperty(element, "font-size")) ?? CanvasFontBase.Default.FontSizePx;
        var rootFontSize = document.DocumentElement is { } root
            ? Pixels(layout.GetComputedProperty(root, "font-size")) ?? CanvasFontBase.Default.RootFontSizePx
            : CanvasFontBase.Default.RootFontSizePx;
        return new CanvasElementStyle(color, fontSize, rootFontSize, layout.GetComputedProperty(element, "direction") == "rtl")
        {
            ColorText = colorText,
            FontWeight = double.TryParse(layout.GetComputedProperty(element, "font-weight"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var weight) ? weight : 400,
            UsesDarkColorScheme = layout.UsesDarkColorScheme(element),
        };
    }

    private static double? Pixels(string computed) =>
        computed.EndsWith("px", StringComparison.Ordinal)
            && double.TryParse(computed.AsSpan(0, computed.Length - 2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pixels)
            && double.IsFinite(pixels) && pixels >= 0
            ? pixels
            : null;

    internal static CanvasHost? HostForRealm(JsRealm realm) => Hosts.TryGetValue(realm, out var host) ? host : null;

    /// <summary>The host for a frame or dedicated worker of <paramref name="parent"/>:
    /// the parent's, with a scope of its own on the same pixel budget.</summary>
    internal static CanvasHost? HostForFrame(JsRealm parent) =>
        HostForRealm(parent) is { } host ? host with { Pixels = host.Pixels.CreateChild(), PixelsEndWithRealm = true } : null;

    /// <summary>Releases the pixels the realm's canvases, bitmaps and patterns
    /// hold, when its window or frame goes away. Its image data passes to the
    /// parent realm, which may still reach it.</summary>
    internal static void EndRealm(JsRealm realm)
    {
        if (HostForRealm(realm) is { PixelsEndWithRealm: true } host)
        {
            host.Pixels.End();
        }

        if (HostlessPixels.TryGetValue(realm, out var hostless))
        {
            hostless.End();
        }
    }

    internal static PixelScope PixelsForRealm(JsRealm realm) => HostForRealm(realm)?.Pixels
        ?? HostlessPixels.GetValue(realm, static _ => new PixelScope(new PixelBudget(HostlessPixelBytes)));

    internal static JsValue HTMLCanvasElementGetContext(JsRealm realm, Element self, JsObject wrapper, string contextId, JsValue options)
    {
        RequireCanvas(realm, self, "getContext");
        options = options.IsObject ? options : JsValue.Null;
        // Option getters may select a different mode or transfer the canvas.
        var settings = contextId switch
        {
            "2d" => ToSettings(realm, options),
            "bitmaprenderer" => ToBitmapSettings(realm, options),
            _ => CanvasContextSettings.Default,
        };
        var webGL = contextId is "webgl" or "experimental-webgl" or "webgl2"
            ? WebGLBindings.ToAttributes(realm, options) : WebGLContextAttributes.Default;
        if (CanvasElements.ContextOf(self) is { IsPlaceholder: true })
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "An OffscreenCanvas controls this canvas.");
        }

        if (HostForRealm(realm) is not { } host)
        {
            return JsValue.Null;
        }

        object? context = contextId switch
        {
            "2d" => CanvasRenderingContext2D.GetOrCreate(self, host, settings),
            "bitmaprenderer" => ImageBitmapRenderingContext.GetOrCreate(self, host, settings.Alpha),
            "webgl" or "experimental-webgl" => WebGLBindings.Attach(realm, WebGLRenderingContext.GetOrCreate(self, host, webGL)),
            _ => null,
        };
        return context is null ? JsValue.Null : IdlInterfaces.Wrap(realm, context);
    }

    internal static JsValue TransferControlToOffscreen(JsRealm realm, Element element)
    {
        RequireCanvas(realm, element, "transferControlToOffscreen");
        var host = HostForRealm(realm) ?? throw DomExceptionBinding.Throw(realm, "NotSupportedError", "This window cannot create canvases.");
        var surface = Translating(realm, () => PlaceholderCanvas.TransferControl(element, host, action => WindowEventLoop.Post(realm, action)));
        return IdlInterfaces.Wrap(realm, surface);
    }

    internal static JsValue HTMLCanvasElementToDataURL(JsRealm realm, Element self, JsObject wrapper, string type, JsValue quality)
    {
        RequireCanvas(realm, self, "toDataURL");
        if (HostForRealm(realm) is not { } host)
        {
            return JsValue.String("data:,");
        }

        return JsValue.String(CanvasRenderingContext2D.ToDataUrl(self, host, type, quality.IsNumber ? quality.AsNumber : null));
    }

    // HTML §4.12.5 toBlob: the encoding happens now and the callback runs in a
    // later task, with null for a canvas without pixels.
    internal static JsValue HTMLCanvasElementToBlob(JsRealm realm, Element self, JsValue[] args)
    {
        RequireCanvas(realm, self, "toBlob");
        IdlMarshal.RequireArguments(realm, args, 1, "HTMLCanvasElement", "toBlob");
        var callback = args[0];
        if (!AbstractOperations.IsCallable(callback))
        {
            throw new JsThrow(realm.NewTypeError("Failed to execute 'toBlob' on 'HTMLCanvasElement': The callback provided as parameter 1 is not a function."));
        }

        var typeValue = IdlMarshal.Argument(args, 1);
        var type = typeValue.IsUndefined ? "image/png" : IdlMarshal.ToDomString(realm, typeValue);
        var quality = IdlMarshal.Argument(args, 2);
        var encoded = HostForRealm(realm) is { } host
            ? CanvasRenderingContext2D.Encode(self, host, type, quality.IsNumber ? quality.AsNumber : null)
            : null;
        void Deliver()
        {
            var blob = encoded is { } result ? IdlInterfaces.Wrap(realm, new Net.WebBlob(result.Bytes, result.MimeType)) : JsValue.Null;
            try
            {
                AbstractOperations.Call(realm.ActiveVm, callback, JsValue.Undefined, [blob]);
            }
            catch (JsThrow thrown)
            {
                ErrorReporting.Report(realm, thrown.Value, thrown, "Uncaught");
            }
        }

        if (!MessagingBinding.TryQueueTask(realm, Deliver))
        {
            ErrorReporting.RunWithVm(realm, Deliver);
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextGetContextAttributes(JsRealm realm, CanvasContext2D self, JsObject wrapper)
    {
        var result = new JsObject(realm.ObjectPrototype);
        result.Set("alpha", JsValue.Boolean(self.Settings.Alpha));
        result.Set("colorSpace", JsValue.String(ColorSpaceName(self.Settings.ColorSpace)));
        result.Set("colorType", JsValue.String(self.Settings.Float16 ? "float16" : "unorm8"));
        result.Set("desynchronized", JsValue.Boolean(self.Settings.Desynchronized));
        var mapping = new JsObject(realm.ObjectPrototype);
        mapping.Set("mode", JsValue.String(self.Settings.ExtendedToneMapping ? "extended" : "standard"));
        result.Set("toneMapping", JsValue.Object(mapping));
        result.Set("willReadFrequently", JsValue.Boolean(self.Settings.WillReadFrequently));
        return JsValue.Object(result);
    }

    private static JsValue ContextSetTransform(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        if (args.Length >= 6)
        {
            self.SetTransform(Number(realm, args, 0), Number(realm, args, 1), Number(realm, args, 2),
                Number(realm, args, 3), Number(realm, args, 4), Number(realm, args, 5));
        }
        else if (args.Length <= 1)
        {
            self.SetTransform(ToMatrix2D(realm, IdlMarshal.Argument(args, 0)));
        }
        else
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute 'setTransform' on 'CanvasRenderingContext2D': Valid arities are: [0, 1, 6], but {args.Length} arguments provided."));
        }

        return JsValue.Undefined;
    }

    private static JsValue GetContextStrokeStyle(JsRealm realm, CanvasContext2D self, JsObject wrapper) =>
        StyleValue(realm, self.StrokeStyle);

    private static void SetContextStrokeStyle(JsRealm realm, CanvasContext2D self, JsObject wrapper, JsValue value)
    {
        if (IdlInterfaces.Unwrap<CanvasGradient>(value) is { } gradient)
        {
            self.SetStrokeStyle(gradient);
        }
        else if (IdlInterfaces.Unwrap<CanvasPattern>(value) is { } pattern)
        {
            self.SetStrokeStyle(pattern);
        }
        else
        {
            self.SetStrokeStyle(IdlMarshal.ToDomString(realm, value));
        }
    }

    private static JsValue GetContextFillStyle(JsRealm realm, CanvasContext2D self, JsObject wrapper) =>
        StyleValue(realm, self.FillStyle);

    private static void SetContextFillStyle(JsRealm realm, CanvasContext2D self, JsObject wrapper, JsValue value)
    {
        if (IdlInterfaces.Unwrap<CanvasGradient>(value) is { } gradient)
        {
            self.SetFillStyle(gradient);
        }
        else if (IdlInterfaces.Unwrap<CanvasPattern>(value) is { } pattern)
        {
            self.SetFillStyle(pattern);
        }
        else
        {
            self.SetFillStyle(IdlMarshal.ToDomString(realm, value));
        }
    }

    private static JsValue ContextCreatePattern(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "CanvasRenderingContext2D", "createPattern");
        var image = ToImageSource(realm, args[0]);
        var repetition = args[1].IsNull ? "" : IdlMarshal.ToDomString(realm, args[1]);
        return IdlInterfaces.Wrap(realm, self.CreatePattern(image, repetition));
    }

    private static JsValue ContextFill(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        if (IdlInterfaces.Unwrap<Path2D>(IdlMarshal.Argument(args, 0)) is { } path)
        {
            self.Fill(path, ToFillRule(realm, IdlMarshal.Argument(args, 1)));
        }
        else
        {
            self.Fill(ToFillRule(realm, IdlMarshal.Argument(args, 0)));
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextStroke(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        if (args.Length == 0)
        {
            self.Stroke();
        }
        else
        {
            self.Stroke(IdlMarshal.ToInterface<Path2D>(realm, args[0], "Path2D"));
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextClip(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        if (IdlInterfaces.Unwrap<Path2D>(IdlMarshal.Argument(args, 0)) is { } path)
        {
            self.Clip(path, ToFillRule(realm, IdlMarshal.Argument(args, 1)));
        }
        else
        {
            self.Clip(ToFillRule(realm, IdlMarshal.Argument(args, 0)));
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextIsPointInPath(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "CanvasRenderingContext2D", "isPointInPath");
        if (args.Length >= 3 && IdlInterfaces.Unwrap<Path2D>(args[0]) is { } path)
        {
            return JsValue.Boolean(self.IsPointInPath(path, Number(realm, args, 1), Number(realm, args, 2), ToFillRule(realm, IdlMarshal.Argument(args, 3))));
        }

        return JsValue.Boolean(self.IsPointInPath(Number(realm, args, 0), Number(realm, args, 1), ToFillRule(realm, IdlMarshal.Argument(args, 2))));
    }

    private static JsValue ContextIsPointInStroke(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "CanvasRenderingContext2D", "isPointInStroke");
        if (args.Length >= 3 && IdlInterfaces.Unwrap<Path2D>(args[0]) is { } path)
        {
            return JsValue.Boolean(self.IsPointInStroke(path, Number(realm, args, 1), Number(realm, args, 2)));
        }

        return JsValue.Boolean(self.IsPointInStroke(Number(realm, args, 0), Number(realm, args, 1)));
    }

    private static JsValue ContextDrawImage(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 3, "CanvasRenderingContext2D", "drawImage");
        var count = Math.Min(args.Length, 9);
        if (count is not (3 or 5 or 9))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute 'drawImage' on 'CanvasRenderingContext2D': Valid arities are: [3, 5, 9], but {args.Length} arguments provided."));
        }

        var image = ToImageSource(realm, args[0]);
        var numbers = new double[count - 1];
        for (var i = 1; i < count; i++)
        {
            numbers[i - 1] = Number(realm, args, i);
        }

        switch (count)
        {
            case 3:
                self.DrawImage(image, numbers[0], numbers[1]);
                break;
            case 5:
                self.DrawImage(image, numbers[0], numbers[1], numbers[2], numbers[3]);
                break;
            default:
                self.DrawImage(image, numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5], numbers[6], numbers[7]);
                break;
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextCreateImageData(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "CanvasRenderingContext2D", "createImageData");
        if (args.Length == 1)
        {
            return WrapImageData(realm, Translating(realm, () => self.CreateImageData(IdlMarshal.ToInterface<ImageData>(realm, args[0], "ImageData"))));
        }

        var sw = EnforceLong(realm, args[0]);
        var sh = EnforceLong(realm, args[1]);
        var (colorSpace, pixelFormat) = ToImageDataSettings(realm, IdlMarshal.Argument(args, 2));
        return WrapImageData(realm, Translating(realm, () => self.CreateImageData(sw, sh, colorSpace, pixelFormat)));
    }

    private static JsValue ContextGetImageData(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 4, "CanvasRenderingContext2D", "getImageData");
        var sx = EnforceLong(realm, args[0]);
        var sy = EnforceLong(realm, args[1]);
        var sw = EnforceLong(realm, args[2]);
        var sh = EnforceLong(realm, args[3]);
        var (colorSpace, pixelFormat) = ToImageDataSettings(realm, IdlMarshal.Argument(args, 4));
        return WrapImageData(realm, Translating(realm, () => self.GetImageData(sx, sy, sw, sh, colorSpace, pixelFormat)));
    }

    private static JsValue ContextPutImageData(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 3, "CanvasRenderingContext2D", "putImageData");
        var count = Math.Min(args.Length, 7);
        if (count is not (3 or 7))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute 'putImageData' on 'CanvasRenderingContext2D': Valid arities are: [3, 7], but {args.Length} arguments provided."));
        }

        var imageData = IdlMarshal.ToInterface<ImageData>(realm, args[0], "ImageData");
        var values = new long[count - 1];
        for (var i = 1; i < count; i++)
        {
            values[i - 1] = EnforceLong(realm, args[i]);
        }

        if (count == 3)
        {
            self.PutImageData(imageData, values[0], values[1]);
        }
        else
        {
            self.PutImageData(imageData, values[0], values[1], values[2], values[3], values[4], values[5]);
        }

        return JsValue.Undefined;
    }

    private static JsValue ContextSetLineDash(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "CanvasRenderingContext2D", "setLineDash");
        var segments = Sequence(realm, args[0], "setLineDash") ?? throw new JsThrow(realm.NewTypeError(
            "Failed to execute 'setLineDash' on 'CanvasRenderingContext2D': The provided value cannot be converted to a sequence."));
        self.SetLineDash([.. segments.Select(segment => AbstractOperations.ToNumber(realm, segment))]);
        return JsValue.Undefined;
    }

    private static JsValue ContextGetLineDash(JsRealm realm, CanvasContext2D self, JsObject wrapper) =>
        JsValue.Object(new JsArray(realm, [.. self.GetLineDash().Select(JsValue.Number)]));

    private static JsValue ContextRoundRect(JsRealm realm, CanvasContext2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 4, "CanvasRenderingContext2D", "roundRect");
        var (x, y, w, h) = (Number(realm, args, 0), Number(realm, args, 1), Number(realm, args, 2), Number(realm, args, 3));
        var radii = ToRadii(realm, IdlMarshal.Argument(args, 4));
        RangeErrors(realm, () => self.RoundRect(x, y, w, h, radii));
        return JsValue.Undefined;
    }

    private static partial JsValue CanvasPatternSetTransform(JsRealm realm, CanvasPattern self, JsValue[] args)
    {
        self.SetTransform(ToMatrix2D(realm, IdlMarshal.Argument(args, 0)));
        return JsValue.Undefined;
    }

    private static partial JsValue ImageDataData(JsRealm realm, ImageData self, JsObject wrapper) =>
        DataArrays.TryGetValue(self, out var array) ? JsValue.Object(array) : JsValue.Null;

    private static partial JsValue ImageDataPixelFormat(JsRealm realm, ImageData self, JsObject wrapper) =>
        JsValue.String(self.PixelFormat == PixelFormat.RgbaFloat16 ? "rgba-float16" : "rgba-unorm8");

    private static partial JsValue ImageDataColorSpace(JsRealm realm, ImageData self, JsObject wrapper) =>
        JsValue.String(ColorSpaceName(self.ColorSpace));

    private static partial Func<ImageData> ConstructImageData(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "ImageData", "constructor");
        // Web IDL §3.6. Other typed arrays can still select the numeric
        // overload when the number of arguments permits it.
        if (args[0].IsObject && args[0].AsObject is JsTypedArray { Kind: JsTypedArrayKind.Uint8Clamped or JsTypedArrayKind.Float16 } array)
        {
            if (array.Buffer.IsShared || array.Buffer.IsResizable || array.Buffer.IsImmutable)
            {
                throw new JsThrow(realm.NewTypeError("ImageData requires a fixed, writable, non-shared buffer."));
            }

            var width = AbstractOperations.ToUint32(realm, args[1]);
            var heightValue = IdlMarshal.Argument(args, 2);
            long? height = heightValue.IsUndefined ? null : AbstractOperations.ToUint32(realm, heightValue);
            var (colorSpace, pixelFormat) = ToImageDataSettings(realm, IdlMarshal.Argument(args, 3));
            return () => Translating(realm, () =>
            {
                if ((array.Kind == JsTypedArrayKind.Float16) != (pixelFormat == PixelFormat.RgbaFloat16))
                {
                    throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The typed array must match the requested pixel format.");
                }

                var imageData = ImageData.Wrap(new TypedArrayPixels(array), width, height, colorSpace ?? PredefinedColorSpace.Srgb, pixelFormat);
                DataArrays.AddOrUpdate(imageData, array);
                return imageData;
            });
        }

        if (args.Length > 3)
        {
            throw new JsThrow(realm.NewTypeError("ImageData requires a Uint8ClampedArray or Float16Array."));
        }

        var sw = AbstractOperations.ToUint32(realm, args[0]);
        var sh = AbstractOperations.ToUint32(realm, args[1]);
        var (space, format) = ToImageDataSettings(realm, IdlMarshal.Argument(args, 2));
        return () => Translating(realm, () => ShareWithScript(realm, ImageData.Create(sw, sh, space ?? PredefinedColorSpace.Srgb, PixelsForRealm(realm), format)));
    }

    private static partial Func<Path2D> ConstructPath2D(JsRealm realm, JsValue[] args)
    {
        var value = IdlMarshal.Argument(args, 0);
        if (value.IsUndefined)
        {
            return () => new Path2D();
        }

        if (IdlInterfaces.Unwrap<Path2D>(value) is { } other)
        {
            return () => new Path2D(other);
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return () => new Path2D(text);
    }

    private static partial JsValue Path2DAddPath(JsRealm realm, Path2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Path2D", "addPath");
        var path = IdlMarshal.ToInterface<Path2D>(realm, args[0], "Path2D");
        self.AddPath(path, ToMatrix2D(realm, IdlMarshal.Argument(args, 1)));
        return JsValue.Undefined;
    }

    private static partial JsValue Path2DRoundRect(JsRealm realm, Path2D self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 4, "Path2D", "roundRect");
        var (x, y, w, h) = (Number(realm, args, 0), Number(realm, args, 1), Number(realm, args, 2), Number(realm, args, 3));
        var radii = ToRadii(realm, IdlMarshal.Argument(args, 4));
        RangeErrors(realm, () => self.RoundRect(x, y, w, h, radii));
        return JsValue.Undefined;
    }

    private static void RequireCanvas(JsRealm realm, Element self, string member)
    {
        if (!CanvasElements.IsCanvas(self))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute '{member}' on 'HTMLCanvasElement': Illegal invocation"));
        }
    }

    private static double Number(JsRealm realm, JsValue[] args, int index) => AbstractOperations.ToNumber(realm, IdlMarshal.Argument(args, index));

    private static JsValue StyleValue(JsRealm realm, CanvasStyle style) => style switch
    {
        CanvasColorStyle color => JsValue.String(color.Serialized),
        CanvasGradientStyle gradient => IdlInterfaces.Wrap(realm, gradient.Gradient),
        CanvasPatternStyle pattern => IdlInterfaces.Wrap(realm, pattern.Pattern),
        _ => throw new InvalidOperationException("Unknown canvas style."),
    };

    // CanvasImageSource: this engine draws <img> and <canvas> elements.
    private static partial JsValue CanvasRenderingContext2DGetContextAttributes(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper) => ContextGetContextAttributes(realm, self, wrapper);
    private static partial JsValue OffscreenCanvasRenderingContext2DGetContextAttributes(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper) => ContextGetContextAttributes(realm, self, wrapper);
    private static partial JsValue CanvasRenderingContext2DSetTransform(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextSetTransform(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DSetTransform(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextSetTransform(realm, self, args);
    private static partial JsValue GetCanvasRenderingContext2DStrokeStyle(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper) => GetContextStrokeStyle(realm, self, wrapper);
    private static partial JsValue GetOffscreenCanvasRenderingContext2DStrokeStyle(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper) => GetContextStrokeStyle(realm, self, wrapper);
    private static partial void SetCanvasRenderingContext2DStrokeStyle(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper, JsValue value) => SetContextStrokeStyle(realm, self, wrapper, value);
    private static partial void SetOffscreenCanvasRenderingContext2DStrokeStyle(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper, JsValue value) => SetContextStrokeStyle(realm, self, wrapper, value);
    private static partial JsValue GetCanvasRenderingContext2DFillStyle(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper) => GetContextFillStyle(realm, self, wrapper);
    private static partial JsValue GetOffscreenCanvasRenderingContext2DFillStyle(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper) => GetContextFillStyle(realm, self, wrapper);
    private static partial void SetCanvasRenderingContext2DFillStyle(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper, JsValue value) => SetContextFillStyle(realm, self, wrapper, value);
    private static partial void SetOffscreenCanvasRenderingContext2DFillStyle(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper, JsValue value) => SetContextFillStyle(realm, self, wrapper, value);
    private static partial JsValue CanvasRenderingContext2DCreatePattern(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextCreatePattern(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DCreatePattern(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextCreatePattern(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DFill(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextFill(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DFill(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextFill(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DStroke(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextStroke(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DStroke(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextStroke(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DClip(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextClip(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DClip(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextClip(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DIsPointInPath(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextIsPointInPath(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DIsPointInPath(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextIsPointInPath(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DIsPointInStroke(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextIsPointInStroke(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DIsPointInStroke(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextIsPointInStroke(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DDrawImage(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextDrawImage(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DDrawImage(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextDrawImage(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DCreateImageData(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextCreateImageData(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DCreateImageData(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextCreateImageData(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DGetImageData(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextGetImageData(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DGetImageData(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextGetImageData(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DPutImageData(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextPutImageData(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DPutImageData(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextPutImageData(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DSetLineDash(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextSetLineDash(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DSetLineDash(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextSetLineDash(realm, self, args);
    private static partial JsValue CanvasRenderingContext2DGetLineDash(JsRealm realm, CanvasRenderingContext2D self, JsObject wrapper) => ContextGetLineDash(realm, self, wrapper);
    private static partial JsValue OffscreenCanvasRenderingContext2DGetLineDash(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsObject wrapper) => ContextGetLineDash(realm, self, wrapper);
    private static partial JsValue CanvasRenderingContext2DRoundRect(JsRealm realm, CanvasRenderingContext2D self, JsValue[] args) => ContextRoundRect(realm, self, args);
    private static partial JsValue OffscreenCanvasRenderingContext2DRoundRect(JsRealm realm, OffscreenCanvasRenderingContext2D self, JsValue[] args) => ContextRoundRect(realm, self, args);

    private static partial JsValue ImageBitmapRenderingContextCanvas(JsRealm realm, ImageBitmapRenderingContext self, JsObject wrapper) =>
        self.Element is { } element ? IdlMarshal.Wrap<Element>(realm, element) : IdlInterfaces.Wrap(realm, self.Offscreen);

    private static partial Func<OffscreenCanvas> ConstructOffscreenCanvas(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "OffscreenCanvas", "constructor");
        var width = EnforceUnsignedLongLong(realm, args[0]);
        var height = EnforceUnsignedLongLong(realm, args[1]);
        var host = HostForRealm(realm) ?? throw DomExceptionBinding.Throw(realm, "NotSupportedError", "This window cannot create canvases.");
        var document = IdlInterfaces.IsWorker(realm) ? null : WindowBinding.AssociatedDocument(realm);
        return () => new OffscreenCanvas(host, width, height)
        {
            FilterDocument = document,
            InheritedLanguage = document?.DocumentElement is { } languageSource ? HtmlLanguage.Resolve(languageSource) : "",
            InheritedRightToLeft = document?.DocumentElement is { } root && HtmlDirectionality.IsRightToLeft(root),
        };
    }

    private static partial JsValue GetOffscreenCanvasWidth(JsRealm realm, OffscreenCanvas self, JsObject wrapper) => JsValue.Number(self.Width);

    private static partial void SetOffscreenCanvasWidth(JsRealm realm, OffscreenCanvas self, JsObject wrapper, JsValue value) =>
        self.Width = EnforceUnsignedLongLong(realm, value);

    private static partial JsValue GetOffscreenCanvasHeight(JsRealm realm, OffscreenCanvas self, JsObject wrapper) => JsValue.Number(self.Height);

    private static partial void SetOffscreenCanvasHeight(JsRealm realm, OffscreenCanvas self, JsObject wrapper, JsValue value) =>
        self.Height = EnforceUnsignedLongLong(realm, value);

    private static partial JsValue OffscreenCanvasGetContext(JsRealm realm, OffscreenCanvas self, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "OffscreenCanvas", "getContext");
        var contextId = Enum(realm, args[0], "OffscreenRenderingContextId", "2d", "bitmaprenderer", "webgl", "webgl2", "webgpu") switch
        {
            "2d" => OffscreenRenderingContextId.TwoD,
            "bitmaprenderer" => OffscreenRenderingContextId.Bitmaprenderer,
            "webgl" => OffscreenRenderingContextId.Webgl,
            "webgl2" => OffscreenRenderingContextId.Webgl2,
            _ => OffscreenRenderingContextId.Webgpu,
        };
        var options = IdlMarshal.Argument(args, 1);
        if (!options.IsObject)
        {
            options = JsValue.Null;
        }

        var settings = contextId switch
        {
            OffscreenRenderingContextId.TwoD => ToSettings(realm, options),
            OffscreenRenderingContextId.Bitmaprenderer => ToBitmapSettings(realm, options),
            _ => CanvasContextSettings.Default,
        };
        var attributes = contextId is OffscreenRenderingContextId.Webgl or OffscreenRenderingContextId.Webgl2
            ? WebGLBindings.ToAttributes(realm, options) : WebGLContextAttributes.Default;
        var context = self.GetContext(contextId, settings, attributes);
        if (context is WebGLRenderingContext webgl)
        {
            WebGLBindings.Attach(realm, webgl);
        }

        return context is not null ? IdlInterfaces.Wrap(realm, context) : JsValue.Null;
    }

    // HTML §4.12.5.3 convertToBlob. The encoding happens now, and the promise
    // settles with its outcome.
    private static partial JsValue OffscreenCanvasConvertToBlob(JsRealm realm, OffscreenCanvas self, JsValue[] args)
    {
        try
        {
            var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ImageEncodeOptions");
            var quality = IdlMarshal.DictionaryMember(realm, dictionary, "quality");
            double? level = quality.IsUndefined ? null : AbstractOperations.ToNumber(realm, quality);

            var type = IdlMarshal.DictionaryMember(realm, dictionary, "type");
            var mimeType = type.IsUndefined ? "image/png" : IdlMarshal.ToDomString(realm, type);
            var (bytes, encodedType) = Translating(realm, () => self.ConvertToBlob(mimeType, level));
            return FetchBinding.ResolvedPromise(realm, IdlInterfaces.Wrap(realm, new Net.WebBlob(bytes, encodedType)));
        }
        catch (JsThrow thrown)
        {
            return FetchBinding.RejectedPromise(realm, thrown.Value);
        }
    }

    // Web IDL [EnforceRange] unsigned long long.
    private static long EnforceUnsignedLongLong(JsRealm realm, JsValue value)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("Value is not a finite number."));
        }

        number = Math.Truncate(number);
        if (number is < 0 or > OffscreenCanvas.MaxDimension)
        {
            throw new JsThrow(realm.NewTypeError("Value is outside the 'unsigned long long' value range."));
        }

        return (long)number;
    }

    internal static CanvasSource ToImageSource(JsRealm realm, JsValue value)
    {
        if (DomWrappers.UnwrapAs<Element>(value) is { } element &&
            element is { Namespace: Element.HtmlNamespace, LocalName: "img" or "canvas" or "video" } or Dom.Svg.SvgImageElement)
        {
            return new CanvasSource.ElementSource(element);
        }

        if (IdlInterfaces.Unwrap<ImageBitmap>(value) is { } bitmap)
        {
            return new CanvasSource.BitmapSource(bitmap);
        }

        if (IdlInterfaces.Unwrap<OffscreenCanvas>(value) is { } offscreen)
        {
            return new CanvasSource.OffscreenSource(offscreen);
        }

        throw new JsThrow(realm.NewTypeError("The provided value is not of type '(HTMLImageElement or SVGImageElement or HTMLCanvasElement or HTMLVideoElement or ImageBitmap or OffscreenCanvas)'."));
    }

    // HTML §8.11.2. Both globals reject conversion and usability errors
    // immediately. Successful images and Blob decode failures settle in a task.
    internal static JsValue CreateImageBitmap(JsRealm realm, JsValue[] args)
    {
        var count = args.Length;
        if (count is 3 or 4)
        {
            throw new JsThrow(realm.NewTypeError("createImageBitmap takes 1, 2, 5 or 6 arguments."));
        }

        var cropped = count >= 5;
        CanvasRect? crop = null;
        if (cropped)
        {
            var sx = AbstractOperations.ToInt32(realm, args[1]);
            var sy = AbstractOperations.ToInt32(realm, args[2]);
            var sw = AbstractOperations.ToInt32(realm, args[3]);
            var sh = AbstractOperations.ToInt32(realm, args[4]);
            crop = new CanvasRect(sx, sy, sw, sh);
        }

        var options = ToImageBitmapOptions(realm, IdlMarshal.Argument(args, cropped ? 5 : 1));
        var source = args[0];
        if (crop is { Width: 0 } or { Height: 0 })
        {
            throw new JsThrow(realm.NewRangeError("The crop rectangle has no area."));
        }

        if (options.ResizeWidth == 0 || options.ResizeHeight == 0)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The resize size is zero.");
        }

        var host = HostForRealm(realm) ?? throw DomExceptionBinding.Throw(realm, "InvalidStateError", "This realm cannot create bitmaps.");
        var promise = new JsPromise(realm.PromisePrototype);
        // Mutable sources must be captured before control returns to script.
        // A Blob is immutable, so its decode can run in the queued task.
        var blob = IdlInterfaces.Unwrap<Net.WebBlob>(source);
        var captured = blob is null
            ? Translating(realm, () => ImageBitmap.Create(ToBitmapSource(realm, host, source), crop, options, host))
            : null;
        void Complete()
        {
            try
            {
                var image = captured ?? Translating(realm, () =>
                {
                    var decoded = host.DecodeImage?.Invoke(blob!.Bytes)
                        ?? throw DomException.Create("InvalidStateError", "The Blob is not a decodable image.");
                    return ImageBitmap.Create(new CanvasImage(decoded, OriginClean: true), crop, options, host);
                });
                PromiseCtor.Resolve(realm, promise, IdlInterfaces.Wrap(realm, image));
            }
            catch (JsThrow thrown)
            {
                PromiseCtor.Reject(realm, promise, thrown.Value);
            }
        }

        if (!MessagingBinding.TryQueueTask(realm, Complete))
        {
            WindowEventLoop.Post(realm, Complete);
        }

        return JsValue.Object(promise);
    }

    private static CanvasImage ToBitmapSource(JsRealm realm, CanvasHost host, JsValue value)
    {
        if (IdlInterfaces.Unwrap<ImageData>(value) is { } data)
        {
            return ImageBitmap.FromImageData(data);
        }

        return CanvasSources.Resolve(ToImageSource(realm, value), host)
            ?? throw DomException.Create("InvalidStateError", "The image is not ready to draw.");
    }

    private static ImageBitmapOptions ToImageBitmapOptions(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "ImageBitmapOptions");
        Enum(realm, IdlMarshal.DictionaryMember(realm, dictionary, "colorSpaceConversion"), "ColorSpaceConversion", "none", "default");
        var orientation = Enum(realm, IdlMarshal.DictionaryMember(realm, dictionary, "imageOrientation"), "ImageOrientation", "from-image", "flipY");
        Enum(realm, IdlMarshal.DictionaryMember(realm, dictionary, "premultiplyAlpha"), "PremultiplyAlpha", "none", "premultiply", "default");
        var resizeHeight = IdlMarshal.DictionaryMember(realm, dictionary, "resizeHeight");
        int? height = resizeHeight.IsUndefined ? null : (int)Math.Min(unchecked((uint)IdlMarshal.ToUnsignedLongEnforceRange(realm, resizeHeight)), int.MaxValue);
        var quality = Enum(realm, IdlMarshal.DictionaryMember(realm, dictionary, "resizeQuality"), "ResizeQuality", "pixelated", "low", "medium", "high");
        var resizeWidth = IdlMarshal.DictionaryMember(realm, dictionary, "resizeWidth");
        int? width = resizeWidth.IsUndefined ? null : (int)Math.Min(unchecked((uint)IdlMarshal.ToUnsignedLongEnforceRange(realm, resizeWidth)), int.MaxValue);
        return new ImageBitmapOptions(
            orientation == "flipY" ? ImageOrientation.FlipY : ImageOrientation.FromImage,
            quality switch
            {
                "pixelated" => ResizeQuality.Pixelated,
                "medium" => ResizeQuality.Medium,
                "high" => ResizeQuality.High,
                _ => ResizeQuality.Low,
            })
        {
            ResizeWidth = width,
            ResizeHeight = height,
        };
    }

    // A Web IDL enumeration member: one of the values, or null when absent.
    private static string? Enum(JsRealm realm, JsValue value, string type, params string[] values)
    {
        if (value.IsUndefined)
        {
            return null;
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return Array.IndexOf(values, text) >= 0
            ? text
            : throw new JsThrow(realm.NewTypeError($"The provided value '{text}' is not a valid enum value of type {type}."));
    }

    private static CanvasFillRule ToFillRule(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return CanvasFillRule.Nonzero;
        }

        return IdlMarshal.ToDomString(realm, value) switch
        {
            "nonzero" => CanvasFillRule.Nonzero,
            "evenodd" => CanvasFillRule.Evenodd,
            var other => throw new JsThrow(realm.NewTypeError($"The provided value '{other}' is not a valid enum value of type CanvasFillRule.")),
        };
    }

    // Web IDL §3.2.4.8 [EnforceRange] long.
    private static long EnforceLong(JsRealm realm, JsValue value)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("Value is not a finite number."));
        }

        number = Math.Truncate(number);
        if (number is < MinLong or > MaxLong)
        {
            throw new JsThrow(realm.NewTypeError("Value is outside the 'long' value range."));
        }

        return (long)number;
    }

    private static CanvasContextSettings ToBitmapSettings(JsRealm realm, JsValue options)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, options, "ImageBitmapRenderingContextSettings");
        var alpha = IdlMarshal.DictionaryMember(realm, dictionary, "alpha");
        return alpha.IsUndefined || JsValue.ToBoolean(alpha)
            ? CanvasContextSettings.Default : CanvasContextSettings.Default with { Alpha = false };
    }

    private static CanvasContextSettings ToSettings(JsRealm realm, JsValue options)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, options, "CanvasRenderingContext2DSettings");
        var alpha = IdlMarshal.DictionaryMember(realm, dictionary, "alpha");
        var colorSpace = IdlMarshal.DictionaryMember(realm, dictionary, "colorSpace");
        var space = colorSpace.IsUndefined ? PredefinedColorSpace.Srgb : ToColorSpace(realm, colorSpace);

        var colorType = IdlMarshal.DictionaryMember(realm, dictionary, "colorType");
        var type = colorType.IsUndefined ? "unorm8" : IdlMarshal.ToDomString(realm, colorType);
        if (type is not ("unorm8" or "float16"))
        {
            throw new JsThrow(realm.NewTypeError("The provided value is not a valid enum value of type CanvasColorType."));
        }

        var desynchronized = IdlMarshal.DictionaryMember(realm, dictionary, "desynchronized");
        var mapping = IdlMarshal.ToDictionary(realm, IdlMarshal.DictionaryMember(realm, dictionary, "toneMapping"), "CanvasToneMapping");
        var mode = IdlMarshal.DictionaryMember(realm, mapping, "mode");
        string tone = mode.IsUndefined ? "standard" : IdlMarshal.ToDomString(realm, mode);
        if (tone is not ("standard" or "extended"))
        {
            throw new JsThrow(realm.NewTypeError("The provided value is not a valid enum value of type CanvasToneMappingMode."));
        }

        var willReadFrequently = IdlMarshal.DictionaryMember(realm, dictionary, "willReadFrequently");
        return new CanvasContextSettings(
            Alpha: alpha.IsUndefined || JsValue.ToBoolean(alpha),
            Desynchronized: !desynchronized.IsUndefined && JsValue.ToBoolean(desynchronized),
            WillReadFrequently: !willReadFrequently.IsUndefined && JsValue.ToBoolean(willReadFrequently))
        {
            ColorSpace = space,
            Float16 = type == "float16",
            ExtendedToneMapping = tone == "extended",
        };
    }

    private static (PredefinedColorSpace? Space, PixelFormat Format) ToImageDataSettings(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "ImageDataSettings");
        var colorSpace = IdlMarshal.DictionaryMember(realm, dictionary, "colorSpace");
        PredefinedColorSpace? space = colorSpace.IsUndefined ? null : ToColorSpace(realm, colorSpace);
        var format = IdlMarshal.DictionaryMember(realm, dictionary, "pixelFormat");
        var pixelFormat = format.IsUndefined ? PixelFormat.RgbaUnorm8 : IdlMarshal.ToDomString(realm, format) switch
        {
            "rgba-unorm8" => PixelFormat.RgbaUnorm8,
            "rgba-float16" => PixelFormat.RgbaFloat16,
            _ => throw new JsThrow(realm.NewTypeError("The provided value is not a valid enum value of type ImageDataPixelFormat.")),
        };

        return (space, pixelFormat);
    }

    private static PredefinedColorSpace ToColorSpace(JsRealm realm, JsValue value) => IdlMarshal.ToDomString(realm, value) switch
    {
        "srgb" => PredefinedColorSpace.Srgb,
        "srgb-linear" => PredefinedColorSpace.SrgbLinear,
        "display-p3" => PredefinedColorSpace.DisplayP3,
        "display-p3-linear" => PredefinedColorSpace.DisplayP3Linear,
        var other => throw new JsThrow(realm.NewTypeError($"The provided value '{other}' is not a valid enum value of type PredefinedColorSpace.")),
    };

    private static string ColorSpaceName(PredefinedColorSpace space) => space switch
    {
        PredefinedColorSpace.SrgbLinear => "srgb-linear",
        PredefinedColorSpace.DisplayP3 => "display-p3",
        PredefinedColorSpace.DisplayP3Linear => "display-p3-linear",
        _ => "srgb",
    };

    // HTML §4.12.5.1.17: the pixels of a new ImageData live in the script's
    // typed array. Leased pixels become its buffer as they are.
    private static JsValue WrapImageData(JsRealm realm, ImageData native) => IdlInterfaces.Wrap(realm, ShareWithScript(realm, native));

    private static ImageData ShareWithScript(JsRealm realm, ImageData native)
    {
        var leased = native.Data as LeasedImageDataPixels
            ?? throw new InvalidOperationException("Image data made by the engine is leased.");
        var kind = native.PixelFormat == PixelFormat.RgbaFloat16 ? JsTypedArrayKind.Float16 : JsTypedArrayKind.Uint8Clamped;
        var array = TypedArrayCtors.Create(realm, kind, new LeasedStorage(leased.Lease));
        var shared = ImageData.Wrap(new TypedArrayPixels(array), native.Width, native.Height, native.ColorSpace, native.PixelFormat);
        DataArrays.AddOrUpdate(shared, array);
        return shared;
    }

    // Exceptions thrown while the binding builds a value, outside the
    // generated translation of the member call.
    private static T Translating<T>(JsRealm realm, Func<T> body)
    {
        try
        {
            return body();
        }
        catch (DomException ex)
        {
            throw DomExceptionBinding.Throw(realm, ex.Name, ex.Message);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
    }

    private static void RangeErrors(JsRealm realm, Action body)
    {
        try
        {
            body();
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
    }

    /// <summary>Converts a <c>DOMMatrix2DInit</c> and runs "validate and fixup (2D)".</summary>
    private static CanvasMatrix ToMatrix2D(JsRealm realm, JsValue value)
    {
        // The elements are column-major: m11 m12 . . m21 m22 . . . . . . m41 m42.
        var e = GeometryBindings.ToMatrix2D(realm, value).Elements;
        return new CanvasMatrix(e[0], e[1], e[4], e[5], e[12], e[13]);
    }

    private static double? Member(JsRealm realm, JsObject? dictionary, string name) =>
        IdlMarshal.DictionaryMember(realm, dictionary, name) is { IsUndefined: false } value
            ? AbstractOperations.ToNumber(realm, value)
            : null;

    // roundRect radii: (unrestricted double or DOMPointInit or
    // sequence<(unrestricted double or DOMPointInit)>), default 0.
    private static CanvasCornerRadius[] ToRadii(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return [new CanvasCornerRadius(0, 0)];
        }

        if (value.IsObject && Sequence(realm, value, "roundRect") is { } items)
        {
            return [.. items.Select(item => ToRadius(realm, item))];
        }

        return [ToRadius(realm, value)];
    }

    private static CanvasCornerRadius ToRadius(JsRealm realm, JsValue value)
    {
        if (value.IsObject || value.IsNullish)
        {
            var point = IdlMarshal.ToDictionary(realm, value.IsUndefined ? JsValue.Null : value, "DOMPointInit");
            return new CanvasCornerRadius(Member(realm, point, "x") ?? 0, Member(realm, point, "y") ?? 0);
        }

        var radius = AbstractOperations.ToNumber(realm, value);
        return new CanvasCornerRadius(radius, radius);
    }

    // Web IDL §3.2.20: an object with @@iterator converts to a sequence; any
    // other value gives null.
    private static List<JsValue>? Sequence(JsRealm realm, JsValue value, string member)
    {
        var vm = realm.ActiveVm;
        if (!value.IsObject || AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator) is not { IsUndefined: false } method)
        {
            return null;
        }

        var iterator = AbstractOperations.Call(vm, method, value, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute '{member}': the iterator method did not return an object."));
        }

        var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        var values = new List<JsValue>();
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
        {
            values.Add(AbstractOperations.IteratorValue(vm, step));
        }

        return values;
    }

    // Leased image data bytes as an ArrayBuffer's. Detaching the buffer, as a
    // transfer does after copying them, releases the lease.
    private sealed class LeasedStorage(PixelLease<byte[]> lease) : IJsArrayBufferStorage, IDisposable
    {
        public int ByteLength => lease.Pixels?.Length ?? 0;

        public Span<byte> GetSpan() => lease.Pixels;

        public void Dispose() => lease.Release();
    }

    // The bytes of a script pixel array. A detached buffer has none.
    private sealed class TypedArrayPixels(JsTypedArray array) : ImageDataPixels
    {
        public override Span<byte> Span => array.Buffer.IsDetached ? [] : array.Buffer.GetSpan(array.ByteOffset, array.ByteLength);
    }
}

// HTML §4.12.5: the canvas element and window members, which workers lack.
internal static partial class CanvasElementBindings
{
    private static partial JsValue HTMLCanvasElementGetContext(JsRealm realm, Element self, JsObject wrapper, string contextId, JsValue options) =>
        CanvasBindings.HTMLCanvasElementGetContext(realm, self, wrapper, contextId, options);

    private static partial JsValue HTMLCanvasElementTransferControlToOffscreen(JsRealm realm, Element self, JsObject wrapper) =>
        CanvasBindings.TransferControlToOffscreen(realm, self);

    private static partial JsValue HTMLCanvasElementToDataURL(JsRealm realm, Element self, JsObject wrapper, string type, JsValue quality) =>
        CanvasBindings.HTMLCanvasElementToDataURL(realm, self, wrapper, type, quality);

    private static partial JsValue HTMLCanvasElementToBlob(JsRealm realm, Element self, JsValue[] args) =>
        CanvasBindings.HTMLCanvasElementToBlob(realm, self, args);

    private static partial JsValue WindowCreateImageBitmap(JsRealm realm, JsValue[] args) =>
        CanvasBindings.CreateImageBitmap(realm, args);
}

internal static partial class WorkerScopeBindings
{
    private static partial JsValue WorkerGlobalScopeCreateImageBitmap(JsRealm realm, JsValue[] args) =>
        CanvasBindings.CreateImageBitmap(realm, args);
}
