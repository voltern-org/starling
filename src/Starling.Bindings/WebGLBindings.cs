// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;
using Starling.Html.WebGL;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Loop;

namespace Starling.Bindings;

/// <summary>
/// The script side of the WebGL 1.0 members the generator cannot convert:
/// overloads, <c>GLintptr</c> arguments, typed array arguments and the
/// <c>any</c> results of the query functions.
/// </summary>
internal static partial class WebGLBindings
{
    private static readonly ConditionalWeakTable<JsRealm, WebEventLoop> Loops = new();

    /// <summary>Gives the realm's WebGL contexts the event loop that queues
    /// their context loss tasks and presents canvas element drawing buffers.</summary>
    internal static void InstallPresentation(JsRealm realm, WebEventLoop loop) => Loops.AddOrUpdate(realm, loop);

    internal static WebGLRenderingContext? Attach(JsRealm realm, WebGLRenderingContext? context)
    {
        if (context is { QueueTask: null } && Loops.TryGetValue(realm, out var loop))
        {
            context.QueueTask = task => loop.SetTimeout(task, 0);
            // OffscreenCanvas drawing buffers are never presented, so they keep their contents.
            if (context.Element is not null)
            {
                context.QueueRenderingStep = loop.QueueRenderingStep;
            }
        }

        return context;
    }

    /// <summary>WebGL 1.0 §5.2 <c>WebGLContextAttributes</c>, with the members
    /// read in the dictionary's lexicographic order.</summary>
    internal static WebGLContextAttributes ToAttributes(JsRealm realm, JsValue options)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, options, "WebGLContextAttributes");
        bool Flag(string name, bool fallback)
        {
            var value = IdlMarshal.DictionaryMember(realm, dictionary, name);
            return value.IsUndefined ? fallback : JsValue.ToBoolean(value);
        }

        var alpha = Flag("alpha", true);
        var antialias = Flag("antialias", true);
        var depth = Flag("depth", true);
        var desynchronized = Flag("desynchronized", false);
        var failIfMajorPerformanceCaveat = Flag("failIfMajorPerformanceCaveat", false);
        var powerPreferenceValue = IdlMarshal.DictionaryMember(realm, dictionary, "powerPreference");
        var powerPreference = powerPreferenceValue.IsUndefined ? "default" : IdlMarshal.ToDomString(realm, powerPreferenceValue);
        if (powerPreference is not ("default" or "low-power" or "high-performance"))
        {
            throw new JsThrow(realm.NewTypeError("The provided value is not a valid enum value of type WebGLPowerPreference."));
        }

        return new WebGLContextAttributes
        {
            Alpha = alpha,
            Antialias = antialias,
            Depth = depth,
            Desynchronized = desynchronized,
            FailIfMajorPerformanceCaveat = failIfMajorPerformanceCaveat,
            PowerPreference = powerPreference,
            PremultipliedAlpha = Flag("premultipliedAlpha", true),
            PreserveDrawingBuffer = Flag("preserveDrawingBuffer", false),
            Stencil = Flag("stencil", false),
        };
    }

    private static JsValue ToJs(JsRealm realm, object? value) => value switch
    {
        null => JsValue.Null,
        bool flag => JsValue.Boolean(flag),
        int number => JsValue.Number(number),
        long number => JsValue.Number(number),
        double number => JsValue.Number(number),
        string text => JsValue.String(text),
        float[] floats => JsValue.Object(TypedArrayCtors.Create(realm, JsTypedArrayKind.Float32, MemoryMarshal.AsBytes(floats.AsSpan()))),
        int[] ints => JsValue.Object(TypedArrayCtors.Create(realm, JsTypedArrayKind.Int32, MemoryMarshal.AsBytes(ints.AsSpan()))),
        uint[] uints => JsValue.Object(TypedArrayCtors.Create(realm, JsTypedArrayKind.Uint32, MemoryMarshal.AsBytes(uints.AsSpan()))),
        bool[] flags => NodeBindings.MakeArray(realm, flags.Select(JsValue.Boolean).ToList()),
        WebGLShader[] shaders => NodeBindings.MakeArray(realm, shaders.Select(s => IdlInterfaces.Wrap(realm, s)).ToList()),
        _ => IdlInterfaces.Wrap(realm, value),
    };

    private static int Enum(JsRealm realm, JsValue[] args, int index) => IdlMarshal.ToUnsignedLong(realm, IdlMarshal.Argument(args, index));

    private static int Int(JsRealm realm, JsValue[] args, int index) => AbstractOperations.ToInt32(realm, IdlMarshal.Argument(args, index));

    // Web IDL §3.2.10 long long: ToNumber, then the integer part.
    private static long LongLong(JsRealm realm, JsValue[] args, int index)
    {
        var number = AbstractOperations.ToNumber(realm, IdlMarshal.Argument(args, index));
        return double.IsFinite(number) ? (long)Math.Truncate(number) : 0;
    }

    private static WebGLArrayKind KindOf(JsObject view) => view switch
    {
        JsTypedArray { Kind: JsTypedArrayKind.Int8 } => WebGLArrayKind.Int8,
        JsTypedArray { Kind: JsTypedArrayKind.Uint8 } => WebGLArrayKind.Uint8,
        JsTypedArray { Kind: JsTypedArrayKind.Uint8Clamped } => WebGLArrayKind.Uint8Clamped,
        JsTypedArray { Kind: JsTypedArrayKind.Int16 } => WebGLArrayKind.Int16,
        JsTypedArray { Kind: JsTypedArrayKind.Uint16 } => WebGLArrayKind.Uint16,
        JsTypedArray { Kind: JsTypedArrayKind.Int32 } => WebGLArrayKind.Int32,
        JsTypedArray { Kind: JsTypedArrayKind.Uint32 } => WebGLArrayKind.Uint32,
        JsTypedArray { Kind: JsTypedArrayKind.Float32 } => WebGLArrayKind.Float32,
        _ => WebGLArrayKind.Other,
    };

    private static (IdlMarshal.BufferSlice Bytes, WebGLArrayKind Kind) NullableView(JsRealm realm, JsValue value, string operation) =>
        value.IsNullish ? (default, WebGLArrayKind.Unknown) : View(realm, value, operation);

    private static (IdlMarshal.BufferSlice Bytes, WebGLArrayKind Kind) View(JsRealm realm, JsValue value, string operation)
    {
        if (value.IsObject && value.AsObject is JsTypedArray or JsDataView)
        {
            return (IdlMarshal.ToSharedBufferSource(realm, value), KindOf(value.AsObject));
        }

        throw new JsThrow(realm.NewTypeError($"Failed to execute '{operation}' on 'WebGLRenderingContext': parameter is not of type 'ArrayBufferView'."));
    }

    // Float32List and Int32List: a typed array of the kind, or a sequence.
    private static float[] Floats(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is JsTypedArray { Kind: JsTypedArrayKind.Float32 })
        {
            return MemoryMarshal.Cast<byte, float>(IdlMarshal.ToSharedBufferSource(realm, value).ReadBytes).ToArray();
        }

        return IdlMarshal.ToSequence(realm, value, v => (float)AbstractOperations.ToNumber(realm, v)).ToArray();
    }

    private static float[] Ints(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is JsTypedArray { Kind: JsTypedArrayKind.Int32 })
        {
            var ints = MemoryMarshal.Cast<byte, int>(IdlMarshal.ToSharedBufferSource(realm, value).ReadBytes);
            var result = new float[ints.Length];
            for (var i = 0; i < ints.Length; i++)
            {
                result[i] = ints[i];
            }

            return result;
        }

        return IdlMarshal.ToSequence(realm, value, v => (float)AbstractOperations.ToInt32(realm, v)).ToArray();
    }

    private static WebGLUniformLocation? Location(JsRealm realm, JsValue[] args) =>
        IdlMarshal.ToNullableInterface<WebGLUniformLocation>(realm, IdlMarshal.Argument(args, 0), "WebGLUniformLocation");

    private static partial JsValue WebGLRenderingContextCanvas(JsRealm realm, WebGLRenderingContext self, JsObject wrapper) =>
        self.Element is { } element ? IdlMarshal.Wrap<Element>(realm, element) : IdlInterfaces.Wrap(realm, self.Offscreen);

    // WebGL 1.0 §5.15 WebGLContextEvent(type, eventInitDict).
    private static partial Func<WebGLContextEvent> ConstructWebGLContextEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "WebGLContextEvent", "WebGLContextEventInit");
        var eventInit = init.EventInit();
        var statusMessage = init.String("statusMessage");
        return () => new WebGLContextEvent(type, eventInit) { StatusMessage = statusMessage };
    }

    // WebGL 1.0 §5.14.2: null while the context is lost.
    private static partial JsValue WebGLRenderingContextGetContextAttributes(JsRealm realm, WebGLRenderingContext self, JsObject wrapper)
    {
        if (self.IsContextLost())
        {
            return JsValue.Null;
        }

        var attributes = self.Attributes;
        var result = new JsObject(realm.ObjectPrototype);
        result.Set("alpha", JsValue.Boolean(attributes.Alpha));
        result.Set("antialias", JsValue.Boolean(attributes.Antialias));
        result.Set("depth", JsValue.Boolean(attributes.Depth));
        result.Set("desynchronized", JsValue.Boolean(attributes.Desynchronized));
        result.Set("failIfMajorPerformanceCaveat", JsValue.Boolean(attributes.FailIfMajorPerformanceCaveat));
        result.Set("powerPreference", JsValue.String(attributes.PowerPreference));
        result.Set("premultipliedAlpha", JsValue.Boolean(attributes.PremultipliedAlpha));
        result.Set("preserveDrawingBuffer", JsValue.Boolean(attributes.PreserveDrawingBuffer));
        result.Set("stencil", JsValue.Boolean(attributes.Stencil));
        return JsValue.Object(result);
    }

    private static partial JsValue WebGLRenderingContextGetSupportedExtensions(JsRealm realm, WebGLRenderingContext self, JsObject wrapper) =>
        IdlMarshal.WrapStringArray(realm, self.GetSupportedExtensions());

    private static partial JsValue WebGLRenderingContextGetExtension(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, string name) =>
        ToJs(realm, self.GetExtension(name));

    private static partial JsValue WebGLRenderingContextDrawElements(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (mode, count, type, offset) = (Enum(realm, args, 0), Int(realm, args, 1), Enum(realm, args, 2), LongLong(realm, args, 3));
        if (!self.IsContextLost())
        {
            self.DrawElements(mode, count, type, offset);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WEBGL_draw_buffersDrawBuffersWEBGL(JsRealm realm, WebglDrawBuffers self, JsValue[] args)
    {
        self.DrawBuffersWEBGL(IdlMarshal.ToSequence(realm, IdlMarshal.Argument(args, 0), v => IdlMarshal.ToUnsignedLong(realm, v)).ToArray());
        return JsValue.Undefined;
    }

    private static partial JsValue ANGLE_instanced_arraysDrawElementsInstancedANGLE(JsRealm realm, AngleInstancedArrays self, JsValue[] args)
    {
        self.DrawElementsInstancedANGLE(Enum(realm, args, 0), Int(realm, args, 1), Enum(realm, args, 2), LongLong(realm, args, 3), Int(realm, args, 4));
        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextGetAttachedShaders(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, WebGLProgram program) =>
        ToJs(realm, self.GetAttachedShaders(program));

    private static partial JsValue WebGLRenderingContextGetBufferParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int target, int pname) =>
        ToJs(realm, self.GetBufferParameter(target, pname));

    private static partial JsValue WebGLRenderingContextGetParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int pname) =>
        ToJs(realm, self.GetParameter(pname));

    private static partial JsValue WebGLRenderingContextGetFramebufferAttachmentParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int target, int attachment, int pname) =>
        ToJs(realm, self.GetFramebufferAttachmentParameter(target, attachment, pname));

    private static partial JsValue WebGLRenderingContextGetProgramParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, WebGLProgram program, int pname) =>
        ToJs(realm, self.GetProgramParameter(program, pname));

    private static partial JsValue WebGLRenderingContextGetRenderbufferParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int target, int pname) =>
        ToJs(realm, self.GetRenderbufferParameter(target, pname));

    private static partial JsValue WebGLRenderingContextGetShaderParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, WebGLShader shader, int pname) =>
        ToJs(realm, self.GetShaderParameter(shader, pname));

    private static partial JsValue WebGLRenderingContextGetTexParameter(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int target, int pname) =>
        ToJs(realm, self.GetTexParameter(target, pname));

    private static partial JsValue WebGLRenderingContextGetUniform(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, WebGLProgram program, WebGLUniformLocation location) =>
        ToJs(realm, self.GetUniform(program, location));

    private static partial JsValue WebGLRenderingContextGetVertexAttrib(JsRealm realm, WebGLRenderingContext self, JsObject wrapper, int index, int pname) =>
        ToJs(realm, self.GetVertexAttrib(index, pname));

    private static JsValue VertexAttribVector(JsRealm realm, WebGLRenderingContext self, JsValue[] args, int size)
    {
        var index = IdlMarshal.ToUnsignedLong(realm, args[0]);
        var values = Floats(realm, args[1]);
        if (!self.IsContextLost())
        {
            self.VertexAttribVector(index, size, values);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextVertexAttrib1fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => VertexAttribVector(realm, self, args, 1);

    private static partial JsValue WebGLRenderingContextVertexAttrib2fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => VertexAttribVector(realm, self, args, 2);

    private static partial JsValue WebGLRenderingContextVertexAttrib3fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => VertexAttribVector(realm, self, args, 3);

    private static partial JsValue WebGLRenderingContextVertexAttrib4fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => VertexAttribVector(realm, self, args, 4);

    private static partial JsValue WebGLRenderingContextVertexAttribPointer(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (index, size, type) = (Enum(realm, args, 0), Int(realm, args, 1), Enum(realm, args, 2));
        var (normalized, stride, offset) = (JsValue.ToBoolean(args[3]), Int(realm, args, 4), LongLong(realm, args, 5));
        if (!self.IsContextLost())
        {
            self.VertexAttribPointer(index, size, type, normalized, stride, offset);
        }

        return JsValue.Undefined;
    }

    // WebGL 1.0 §5.14.5: bufferData takes a size or a buffer source.
    private static partial JsValue WebGLRenderingContextBufferData(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var target = Enum(realm, args, 0);
        var data = args[1];
        if (data.IsNull || data.IsObject)
        {
            var bytes = data.IsNull ? default : IdlMarshal.ToSharedBufferSource(realm, data);
            var usage = Enum(realm, args, 2);
            if (!self.IsContextLost())
            {
                self.BufferData(target, bytes.ReadBytes, data.IsNull, usage);
            }
        }
        else
        {
            var size = LongLong(realm, args, 1);
            var usage = Enum(realm, args, 2);
            if (!self.IsContextLost())
            {
                self.BufferData(target, size, usage);
            }
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextBufferSubData(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var target = Enum(realm, args, 0);
        var offset = LongLong(realm, args, 1);
        var bytes = IdlMarshal.ToSharedBufferSource(realm, args[2]);
        if (!self.IsContextLost())
        {
            self.BufferSubData(target, offset, bytes.ReadBytes);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextCompressedTexImage2D(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (target, level, format, width, height, border) = (Enum(realm, args, 0), Int(realm, args, 1), Enum(realm, args, 2), Int(realm, args, 3), Int(realm, args, 4), Int(realm, args, 5));
        var (bytes, _) = View(realm, args[6], "compressedTexImage2D");
        if (!self.IsContextLost())
        {
            self.CompressedTexImage2D(target, level, format, width, height, border, bytes.ReadBytes);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextCompressedTexSubImage2D(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (target, level, x, y, width, height, format) = (Enum(realm, args, 0), Int(realm, args, 1), Int(realm, args, 2), Int(realm, args, 3), Int(realm, args, 4), Int(realm, args, 5), Enum(realm, args, 6));
        var (bytes, _) = View(realm, args[7], "compressedTexSubImage2D");
        if (!self.IsContextLost())
        {
            self.CompressedTexSubImage2D(target, level, x, y, width, height, format, bytes.ReadBytes);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextReadPixels(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (x, y, width, height, format, type) = (Int(realm, args, 0), Int(realm, args, 1), Int(realm, args, 2), Int(realm, args, 3), Enum(realm, args, 4), Enum(realm, args, 5));
        var (bytes, kind) = NullableView(realm, args[6], "readPixels");
        if (!self.IsContextLost())
        {
            self.ReadPixels(x, y, width, height, format, type, bytes.Bytes, kind);
        }

        return JsValue.Undefined;
    }

    // WebGL 1.0 §5.14.8: nine arguments take an ArrayBufferView, six a TexImageSource.
    private static partial JsValue WebGLRenderingContextTexImage2D(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (target, level, internalformat) = (Enum(realm, args, 0), Int(realm, args, 1), Int(realm, args, 2));
        if (args.Length >= 9)
        {
            var (width, height, border, format, type) = (Int(realm, args, 3), Int(realm, args, 4), Int(realm, args, 5), Enum(realm, args, 6), Enum(realm, args, 7));
            var (bytes, kind) = NullableView(realm, args[8], "texImage2D");
            if (!self.IsContextLost())
            {
                self.TexImage2D(target, level, internalformat, width, height, border, format, type, bytes.ReadBytes, kind);
            }

            return JsValue.Undefined;
        }

        if (args.Length != 6)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute 'texImage2D' on 'WebGLRenderingContext': Valid arities are: [6, 9], but {args.Length} arguments provided."));
        }

        var (sourceFormat, sourceType) = (Enum(realm, args, 3), Enum(realm, args, 4));
        Upload(realm, self, args[5], image => self.TexImage2D(target, level, internalformat, sourceFormat, sourceType, Pixels(image), image?.OriginClean ?? true));
        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextTexSubImage2D(JsRealm realm, WebGLRenderingContext self, JsValue[] args)
    {
        var (target, level, x, y) = (Enum(realm, args, 0), Int(realm, args, 1), Int(realm, args, 2), Int(realm, args, 3));
        if (args.Length >= 9)
        {
            var (width, height, format, type) = (Int(realm, args, 4), Int(realm, args, 5), Enum(realm, args, 6), Enum(realm, args, 7));
            var (bytes, kind) = NullableView(realm, args[8], "texSubImage2D");
            if (!self.IsContextLost())
            {
                self.TexSubImage2D(target, level, x, y, width, height, format, type, bytes.ReadBytes, kind);
            }

            return JsValue.Undefined;
        }

        if (args.Length != 7)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute 'texSubImage2D' on 'WebGLRenderingContext': Valid arities are: [7, 9], but {args.Length} arguments provided."));
        }

        var (sourceFormat, sourceType) = (Enum(realm, args, 4), Enum(realm, args, 5));
        Upload(realm, self, args[6], image => self.TexSubImage2D(target, level, x, y, sourceFormat, sourceType, Pixels(image), image?.OriginClean ?? true));
        return JsValue.Undefined;
    }

    private static DecodedImage? Pixels(CanvasImage? image) => image?.Image switch
    {
        null => null,
        DecodedImage decoded => decoded,
        var vector => vector.PixelsAtConcreteSize(300, 150),
    };

    private static void Upload(JsRealm realm, WebGLRenderingContext self, JsValue value, Action<CanvasImage?> upload)
    {
        // Convert the TexImageSource even during loss, but do not read its pixels.
        try
        {
            if (IdlInterfaces.Unwrap<ImageData>(value) is { } data)
            {
                if (!self.IsContextLost())
                {
                    upload(ImageBitmap.FromImageData(data));
                }

                return;
            }

            var source = CanvasBindings.ToImageSource(realm, value);
            if (!self.IsContextLost())
            {
                var host = CanvasBindings.HostForRealm(realm) ?? throw DomExceptionBinding.Throw(realm, "InvalidStateError", "This window has no canvases.");
                upload(CanvasSources.Resolve(source, host));
            }
        }
        catch (DomException exception)
        {
            throw DomExceptionBinding.Throw(realm, exception.Name, exception.Message);
        }
    }

    private static JsValue UniformVector(JsRealm realm, WebGLRenderingContext self, JsValue[] args, bool integer, int components)
    {
        var location = Location(realm, args);
        var values = integer ? Ints(realm, args[1]) : Floats(realm, args[1]);
        if (!self.IsContextLost())
        {
            self.Uniform(location, integer, components, values, vector: true);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextUniform1fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, false, 1);

    private static partial JsValue WebGLRenderingContextUniform2fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, false, 2);

    private static partial JsValue WebGLRenderingContextUniform3fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, false, 3);

    private static partial JsValue WebGLRenderingContextUniform4fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, false, 4);

    private static partial JsValue WebGLRenderingContextUniform1iv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, true, 1);

    private static partial JsValue WebGLRenderingContextUniform2iv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, true, 2);

    private static partial JsValue WebGLRenderingContextUniform3iv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, true, 3);

    private static partial JsValue WebGLRenderingContextUniform4iv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformVector(realm, self, args, true, 4);

    private static JsValue UniformMatrix(JsRealm realm, WebGLRenderingContext self, JsValue[] args, int size)
    {
        var location = Location(realm, args);
        var transpose = JsValue.ToBoolean(args[1]);
        var values = Floats(realm, args[2]);
        if (!self.IsContextLost())
        {
            self.UniformMatrix(location, transpose, size, values);
        }

        return JsValue.Undefined;
    }

    private static partial JsValue WebGLRenderingContextUniformMatrix2fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformMatrix(realm, self, args, 2);

    private static partial JsValue WebGLRenderingContextUniformMatrix3fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformMatrix(realm, self, args, 3);

    private static partial JsValue WebGLRenderingContextUniformMatrix4fv(JsRealm realm, WebGLRenderingContext self, JsValue[] args) => UniformMatrix(realm, self, args, 4);
}
