// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

/// <summary>A transform stream (<see href="https://streams.spec.whatwg.org/#ts-class"/>).
/// The abstract operations are in <see cref="TransformStreamOps"/>.</summary>
internal sealed class TransformStream(JsRealm realm)
{
    private ReadableStream? _readable;
    private WritableStream? _writable;
    private TransformStreamDefaultController? _controller;

    public JsRealm Realm { get; } = realm;

    /// <summary>Null until TransformStreamSetBackpressure first runs.</summary>
    public bool? Backpressure { get; set; }

    public JsPromise? BackpressureChangePromise { get; set; }

    public TransformStreamDefaultController Controller
    {
        get => _controller ?? throw new InvalidOperationException("The stream has no controller yet.");
        set => _controller = value;
    }

    /// <summary>The <c>readable</c> getter.</summary>
    public ReadableStream Readable
    {
        get => _readable ?? throw new InvalidOperationException("The stream is not initialized.");
        set => _readable = value;
    }

    /// <summary>The <c>writable</c> getter.</summary>
    public WritableStream Writable
    {
        get => _writable ?? throw new InvalidOperationException("The stream is not initialized.");
        set => _writable = value;
    }
}

/// <summary><see href="https://streams.spec.whatwg.org/#ts-default-controller-class"/>.</summary>
internal sealed class TransformStreamDefaultController(JsRealm realm)
{
    private TransformStream? _stream;

    public JsRealm Realm { get; } = realm;

    public TransformStream Stream
    {
        get => _stream ?? throw new InvalidOperationException("The controller is not set up.");
        set => _stream = value;
    }

    public PromiseAlgorithmWithArgument? CancelAlgorithm { get; set; }

    public JsPromise? FinishPromise { get; set; }

    public PromiseAlgorithm? FlushAlgorithm { get; set; }

    public PromiseAlgorithmWithArgument? TransformAlgorithm { get; set; }

    /// <summary>The <c>desiredSize</c> getter.</summary>
    public double? DesiredSize =>
        ReadableStreamOps.ReadableStreamDefaultControllerGetDesiredSize((ReadableStreamDefaultController)Stream.Readable.Controller);

    /// <summary>The <c>enqueue(chunk)</c> method.</summary>
    public void Enqueue(JsValue chunk) => TransformStreamOps.TransformStreamDefaultControllerEnqueue(this, chunk);

    /// <summary>The <c>error(reason)</c> method.</summary>
    public void Error(JsValue reason) => TransformStreamOps.TransformStreamDefaultControllerError(this, reason);

    /// <summary>The <c>terminate()</c> method.</summary>
    public void Terminate() => TransformStreamOps.TransformStreamDefaultControllerTerminate(this);
}

/// <summary>The converted <c>Transformer</c> dictionary.</summary>
internal sealed record Transformer(JsValue? Cancel, JsValue? Flush, bool HasReadableType, JsValue? Start, JsValue? Transform,
    bool HasWritableType)
{
    /// <summary>Web IDL dictionary conversion. Members are read in lexicographic order.</summary>
    public static Transformer Convert(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "Transformer");
        var cancel = StreamSupport.OptionalCallback(realm, dictionary, "Transformer", "cancel");
        var flush = StreamSupport.OptionalCallback(realm, dictionary, "Transformer", "flush");
        var readableType = IdlMarshal.DictionaryMember(realm, dictionary, "readableType");
        var start = StreamSupport.OptionalCallback(realm, dictionary, "Transformer", "start");
        var transform = StreamSupport.OptionalCallback(realm, dictionary, "Transformer", "transform");
        var writableType = IdlMarshal.DictionaryMember(realm, dictionary, "writableType");
        return new Transformer(cancel, flush, !readableType.IsUndefined, start, transform, !writableType.IsUndefined);
    }
}

/// <summary>
/// Abstract operations of transform streams
/// (<see href="https://streams.spec.whatwg.org/#ts-abstract-ops"/>), named as in
/// the standard.
/// </summary>
internal static class TransformStreamOps
{
    /// <summary>The constructor steps of <c>new TransformStream(transformer,
    /// writableStrategy, readableStrategy)</c> after argument conversion.</summary>
    public static TransformStream Construct(JsRealm realm, JsValue transformer, QueuingStrategy writableStrategy, QueuingStrategy readableStrategy)
    {
        var transformerDict = Transformer.Convert(realm, transformer);
        if (transformerDict.HasReadableType)
        {
            throw StreamSupport.RangeError(realm, "Invalid readableType specified.");
        }

        if (transformerDict.HasWritableType)
        {
            throw StreamSupport.RangeError(realm, "Invalid writableType specified.");
        }

        var readableHighWaterMark = StreamSupport.ExtractHighWaterMark(realm, readableStrategy, 0);
        var readableSizeAlgorithm = StreamSupport.ExtractSizeAlgorithm(realm, readableStrategy);
        var writableHighWaterMark = StreamSupport.ExtractHighWaterMark(realm, writableStrategy, 1);
        var writableSizeAlgorithm = StreamSupport.ExtractSizeAlgorithm(realm, writableStrategy);
        var startPromise = StreamPromises.New(realm);
        var stream = new TransformStream(realm);
        InitializeTransformStream(stream, startPromise, writableHighWaterMark, writableSizeAlgorithm, readableHighWaterMark,
            readableSizeAlgorithm);
        SetUpTransformStreamDefaultControllerFromTransformer(stream, transformer, transformerDict);
        if (transformerDict.Start is { } start)
        {
            var wrapper = IdlInterfaces.Wrap(realm, stream.Controller);
            StreamPromises.Resolve(realm, startPromise, StreamSupport.Invoke(realm, start, transformer, wrapper));
        }
        else
        {
            StreamPromises.Resolve(realm, startPromise, JsValue.Undefined);
        }

        return stream;
    }

    /// <summary>"Set up a TransformStream", for other standards. The algorithms
    /// may throw <see cref="JsThrow"/>, which rejects the returned promise.</summary>
    public static TransformStream SetUpTransformStream(JsRealm realm, Action<TransformStreamDefaultController, JsValue> transformAlgorithm,
        Action<TransformStreamDefaultController> flushAlgorithm, Action cancelAlgorithm)
    {
        var stream = new TransformStream(realm);
        var controller = new TransformStreamDefaultController(realm);
        var startPromise = StreamPromises.ResolvedWithUndefined(realm);
        InitializeTransformStream(stream, startPromise, 1, static _ => 1, 0, static _ => 1);
        SetUpTransformStreamDefaultController(stream, controller,
            chunk => StreamSupport.Catching(realm, () =>
            {
                transformAlgorithm(controller, chunk);
                return StreamPromises.ResolvedWithUndefined(realm);
            }),
            () => StreamSupport.Catching(realm, () =>
            {
                flushAlgorithm(controller);
                return StreamPromises.ResolvedWithUndefined(realm);
            }),
            _ =>
            {
                cancelAlgorithm();
                return StreamPromises.ResolvedWithUndefined(realm);
            });
        return stream;
    }

    public static void InitializeTransformStream(TransformStream stream, JsPromise startPromise, double writableHighWaterMark,
        SizeAlgorithm writableSizeAlgorithm, double readableHighWaterMark, SizeAlgorithm readableSizeAlgorithm)
    {
        var realm = stream.Realm;
        StartAlgorithm startAlgorithm = () => JsValue.Object(startPromise);
        stream.Writable = WritableStreamOps.CreateWritableStream(realm, startAlgorithm,
            chunk => TransformStreamDefaultSinkWriteAlgorithm(stream, chunk),
            () => TransformStreamDefaultSinkCloseAlgorithm(stream),
            reason => TransformStreamDefaultSinkAbortAlgorithm(stream, reason),
            writableHighWaterMark, writableSizeAlgorithm);
        stream.Readable = ReadableStreamOps.CreateReadableStream(realm, startAlgorithm,
            () => TransformStreamDefaultSourcePullAlgorithm(stream),
            reason => TransformStreamDefaultSourceCancelAlgorithm(stream, reason),
            readableHighWaterMark, readableSizeAlgorithm);
        stream.Backpressure = null;
        stream.BackpressureChangePromise = null;
        TransformStreamSetBackpressure(stream, true);
    }

    public static void TransformStreamError(TransformStream stream, JsValue e)
    {
        ReadableStreamOps.ReadableStreamDefaultControllerError((ReadableStreamDefaultController)stream.Readable.Controller, e);
        TransformStreamErrorWritableAndUnblockWrite(stream, e);
    }

    public static void TransformStreamErrorWritableAndUnblockWrite(TransformStream stream, JsValue e)
    {
        TransformStreamDefaultControllerClearAlgorithms(stream.Controller);
        WritableStreamOps.WritableStreamDefaultControllerErrorIfNeeded(stream.Writable.Controller, e);
        TransformStreamUnblockWrite(stream);
    }

    public static void TransformStreamUnblockWrite(TransformStream stream)
    {
        if (stream.Backpressure == true)
        {
            TransformStreamSetBackpressure(stream, false);
        }
    }

    public static void TransformStreamSetBackpressure(TransformStream stream, bool backpressure)
    {
        if (stream.BackpressureChangePromise is { } previous)
        {
            StreamPromises.Resolve(stream.Realm, previous, JsValue.Undefined);
        }

        stream.BackpressureChangePromise = StreamPromises.New(stream.Realm);
        stream.Backpressure = backpressure;
    }

    public static void SetUpTransformStreamDefaultController(TransformStream stream, TransformStreamDefaultController controller,
        PromiseAlgorithmWithArgument transformAlgorithm, PromiseAlgorithm flushAlgorithm, PromiseAlgorithmWithArgument cancelAlgorithm)
    {
        controller.Stream = stream;
        stream.Controller = controller;
        controller.TransformAlgorithm = transformAlgorithm;
        controller.FlushAlgorithm = flushAlgorithm;
        controller.CancelAlgorithm = cancelAlgorithm;
    }

    public static void SetUpTransformStreamDefaultControllerFromTransformer(TransformStream stream, JsValue transformer, Transformer transformerDict)
    {
        var realm = stream.Realm;
        var controller = new TransformStreamDefaultController(realm);
        PromiseAlgorithmWithArgument transformAlgorithm = chunk => StreamSupport.Catching(realm, () =>
        {
            TransformStreamDefaultControllerEnqueue(controller, chunk);
            return StreamPromises.ResolvedWithUndefined(realm);
        });
        PromiseAlgorithm flushAlgorithm = () => StreamPromises.ResolvedWithUndefined(realm);
        PromiseAlgorithmWithArgument cancelAlgorithm = _ => StreamPromises.ResolvedWithUndefined(realm);
        if (transformerDict.Transform is { } transform)
        {
            transformAlgorithm = chunk => StreamSupport.InvokePromise(realm, transform, transformer, chunk, IdlInterfaces.Wrap(realm, controller));
        }

        if (transformerDict.Flush is { } flush)
        {
            flushAlgorithm = () => StreamSupport.InvokePromise(realm, flush, transformer, IdlInterfaces.Wrap(realm, controller));
        }

        if (transformerDict.Cancel is { } cancel)
        {
            cancelAlgorithm = reason => StreamSupport.InvokePromise(realm, cancel, transformer, reason);
        }

        SetUpTransformStreamDefaultController(stream, controller, transformAlgorithm, flushAlgorithm, cancelAlgorithm);
    }

    public static void TransformStreamDefaultControllerClearAlgorithms(TransformStreamDefaultController controller)
    {
        controller.TransformAlgorithm = null;
        controller.FlushAlgorithm = null;
        controller.CancelAlgorithm = null;
    }

    public static void TransformStreamDefaultControllerEnqueue(TransformStreamDefaultController controller, JsValue chunk)
    {
        var stream = controller.Stream;
        var readableController = (ReadableStreamDefaultController)stream.Readable.Controller;
        if (!ReadableStreamOps.ReadableStreamDefaultControllerCanCloseOrEnqueue(readableController))
        {
            throw StreamSupport.TypeError(controller.Realm, "The readable side is not in a state that permits enqueue.");
        }

        try
        {
            ReadableStreamOps.ReadableStreamDefaultControllerEnqueue(readableController, chunk);
        }
        catch (JsThrow ex)
        {
            TransformStreamErrorWritableAndUnblockWrite(stream, ex.Value);
            throw new JsThrow(stream.Readable.StoredError);
        }

        var backpressure = ReadableStreamOps.ReadableStreamDefaultControllerHasBackpressure(readableController);
        if (backpressure != stream.Backpressure)
        {
            TransformStreamSetBackpressure(stream, true);
        }
    }

    public static void TransformStreamDefaultControllerError(TransformStreamDefaultController controller, JsValue e) =>
        TransformStreamError(controller.Stream, e);

    public static JsPromise TransformStreamDefaultControllerPerformTransform(TransformStreamDefaultController controller, JsValue chunk)
    {
        var transformPromise = controller.TransformAlgorithm!(chunk);
        return StreamPromises.Transform(controller.Realm, transformPromise, null, r =>
        {
            TransformStreamError(controller.Stream, r);
            throw new JsThrow(r);
        });
    }

    public static void TransformStreamDefaultControllerTerminate(TransformStreamDefaultController controller)
    {
        var stream = controller.Stream;
        var readableController = (ReadableStreamDefaultController)stream.Readable.Controller;
        ReadableStreamOps.ReadableStreamDefaultControllerClose(readableController);
        var error = controller.Realm.NewTypeError("The TransformStream was terminated.");
        TransformStreamErrorWritableAndUnblockWrite(stream, error);
    }

    public static JsPromise TransformStreamDefaultSinkWriteAlgorithm(TransformStream stream, JsValue chunk)
    {
        var controller = stream.Controller;
        if (stream.Backpressure == true)
        {
            var backpressureChangePromise = stream.BackpressureChangePromise!;
            return StreamPromises.Transform(stream.Realm, backpressureChangePromise, _ =>
            {
                var writable = stream.Writable;
                if (writable.State == WritableStreamState.Erroring)
                {
                    throw new JsThrow(writable.StoredError);
                }

                return JsValue.Object(TransformStreamDefaultControllerPerformTransform(controller, chunk));
            });
        }

        return TransformStreamDefaultControllerPerformTransform(controller, chunk);
    }

    public static JsPromise TransformStreamDefaultSinkAbortAlgorithm(TransformStream stream, JsValue reason)
    {
        var realm = stream.Realm;
        var controller = stream.Controller;
        if (controller.FinishPromise is { } finishing)
        {
            return finishing;
        }

        var readable = stream.Readable;
        var finishPromise = StreamPromises.New(realm);
        controller.FinishPromise = finishPromise;
        var cancelPromise = controller.CancelAlgorithm!(reason);
        TransformStreamDefaultControllerClearAlgorithms(controller);
        StreamPromises.Upon(realm, cancelPromise, _ =>
        {
            if (readable.State == ReadableStreamState.Errored)
            {
                StreamPromises.Reject(realm, finishPromise, readable.StoredError);
            }
            else
            {
                ReadableStreamOps.ReadableStreamDefaultControllerError((ReadableStreamDefaultController)readable.Controller, reason);
                StreamPromises.Resolve(realm, finishPromise, JsValue.Undefined);
            }
        }, r =>
        {
            ReadableStreamOps.ReadableStreamDefaultControllerError((ReadableStreamDefaultController)readable.Controller, r);
            StreamPromises.Reject(realm, finishPromise, r);
        });
        return finishPromise;
    }

    public static JsPromise TransformStreamDefaultSinkCloseAlgorithm(TransformStream stream)
    {
        var realm = stream.Realm;
        var controller = stream.Controller;
        if (controller.FinishPromise is { } finishing)
        {
            return finishing;
        }

        var readable = stream.Readable;
        var finishPromise = StreamPromises.New(realm);
        controller.FinishPromise = finishPromise;
        var flushPromise = controller.FlushAlgorithm!();
        TransformStreamDefaultControllerClearAlgorithms(controller);
        StreamPromises.Upon(realm, flushPromise, _ =>
        {
            if (readable.State == ReadableStreamState.Errored)
            {
                StreamPromises.Reject(realm, finishPromise, readable.StoredError);
            }
            else
            {
                ReadableStreamOps.ReadableStreamDefaultControllerClose((ReadableStreamDefaultController)readable.Controller);
                StreamPromises.Resolve(realm, finishPromise, JsValue.Undefined);
            }
        }, r =>
        {
            ReadableStreamOps.ReadableStreamDefaultControllerError((ReadableStreamDefaultController)readable.Controller, r);
            StreamPromises.Reject(realm, finishPromise, r);
        });
        return finishPromise;
    }

    public static JsPromise TransformStreamDefaultSourcePullAlgorithm(TransformStream stream)
    {
        TransformStreamSetBackpressure(stream, false);
        return stream.BackpressureChangePromise!;
    }

    public static JsPromise TransformStreamDefaultSourceCancelAlgorithm(TransformStream stream, JsValue reason)
    {
        var realm = stream.Realm;
        var controller = stream.Controller;
        if (controller.FinishPromise is { } finishing)
        {
            return finishing;
        }

        var writable = stream.Writable;
        var finishPromise = StreamPromises.New(realm);
        controller.FinishPromise = finishPromise;
        var cancelPromise = controller.CancelAlgorithm!(reason);
        TransformStreamDefaultControllerClearAlgorithms(controller);
        StreamPromises.Upon(realm, cancelPromise, _ =>
        {
            if (writable.State == WritableStreamState.Errored)
            {
                StreamPromises.Reject(realm, finishPromise, writable.StoredError);
            }
            else
            {
                WritableStreamOps.WritableStreamDefaultControllerErrorIfNeeded(writable.Controller, reason);
                TransformStreamUnblockWrite(stream);
                StreamPromises.Resolve(realm, finishPromise, JsValue.Undefined);
            }
        }, r =>
        {
            WritableStreamOps.WritableStreamDefaultControllerErrorIfNeeded(writable.Controller, r);
            TransformStreamUnblockWrite(stream);
            StreamPromises.Reject(realm, finishPromise, r);
        });
        return finishPromise;
    }
}
