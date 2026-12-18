// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings.Streams;
using Starling.Common;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The converted <c>ReadableWritablePair</c> dictionary.</summary>
internal sealed record ReadableWritablePair(ReadableStream Readable, WritableStream Writable);

/// <summary>
/// Escape hatches of the Streams group, and the members the generator cannot
/// express: operations and attributes whose type is a promise (Web IDL turns
/// their exceptions into rejected promises and returns the stream's own
/// promise), and the async iterator of <c>ReadableStream</c>.
/// </summary>
internal static partial class StreamsBindings
{
    /// <summary>The value of a read that reached the end of the stream. Script
    /// never sees this object.</summary>
    private static readonly JsObject EndOfIteration = new(null);

    /// <summary>Installs the generated interfaces and the promise members.</summary>
    public static void InstallStreams(JsRealm realm)
    {
        if (!IdlInterfaces.TryBeginGroup(realm, "Streams.Promises"))
        {
            return;
        }

        ByteStreamSupport.CaptureIntrinsics(realm);
        Install(realm);
        InstallReadableStreamPromises(realm);
        InstallReaderPromises(realm);
        InstallWritableStreamPromises(realm);
    }

    private static void InstallReadableStreamPromises(JsRealm realm)
    {
        var prototype = IdlInterfaces.ExistingPrototype(realm, "ReadableStream");
        PromiseOperation(realm, prototype, "cancel", 0, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<ReadableStream>(realm, thisValue, "ReadableStream", "cancel");
            return ReadableStreamOps.IsReadableStreamLocked(self)
                ? StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot cancel a stream that already has a reader."))
                : ReadableStreamOps.ReadableStreamCancel(self, IdlMarshal.Argument(args, 0));
        });
        PromiseOperation(realm, prototype, "pipeTo", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<ReadableStream>(realm, thisValue, "ReadableStream", "pipeTo");
            IdlMarshal.RequireArguments(realm, args, 1, "ReadableStream", "pipeTo");
            var destination = IdlMarshal.ToInterface<WritableStream>(realm, args[0], "WritableStream");
            var options = ToStreamPipeOptions(realm, IdlMarshal.Argument(args, 1));
            if (ReadableStreamOps.IsReadableStreamLocked(self))
            {
                return StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot pipe a locked ReadableStream."));
            }

            if (WritableStreamOps.IsWritableStreamLocked(destination))
            {
                return StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot pipe to a locked WritableStream."));
            }

            return ReadableStreamOps.ReadableStreamPipeTo(self, destination, options.PreventClose, options.PreventAbort,
                options.PreventCancel, options.Signal);
        });
    }

    private static void InstallReaderPromises(JsRealm realm)
    {
        var defaultReader = IdlInterfaces.ExistingPrototype(realm, "ReadableStreamDefaultReader");
        PromiseGetter(realm, defaultReader, "closed", thisValue =>
            IdlMarshal.Receiver<ReadableStreamDefaultReader>(realm, thisValue, "ReadableStreamDefaultReader", "closed").ClosedPromise);
        PromiseOperation(realm, defaultReader, "cancel", 0, (thisValue, args) =>
            IdlMarshal.Receiver<ReadableStreamDefaultReader>(realm, thisValue, "ReadableStreamDefaultReader", "cancel").Cancel(IdlMarshal.Argument(args, 0)));
        PromiseOperation(realm, defaultReader, "read", 0, (thisValue, _) =>
            IdlMarshal.Receiver<ReadableStreamDefaultReader>(realm, thisValue, "ReadableStreamDefaultReader", "read").Read());

        var byobReader = IdlInterfaces.ExistingPrototype(realm, "ReadableStreamBYOBReader");
        PromiseGetter(realm, byobReader, "closed", thisValue =>
            IdlMarshal.Receiver<ReadableStreamBYOBReader>(realm, thisValue, "ReadableStreamBYOBReader", "closed").ClosedPromise);
        PromiseOperation(realm, byobReader, "cancel", 0, (thisValue, args) =>
            IdlMarshal.Receiver<ReadableStreamBYOBReader>(realm, thisValue, "ReadableStreamBYOBReader", "cancel").Cancel(IdlMarshal.Argument(args, 0)));
        PromiseOperation(realm, byobReader, "read", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<ReadableStreamBYOBReader>(realm, thisValue, "ReadableStreamBYOBReader", "read");
            IdlMarshal.RequireArguments(realm, args, 1, "ReadableStreamBYOBReader", "read");
            var view = ByteStreamSupport.ToArrayBufferView(realm, args[0]);
            var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "ReadableStreamBYOBReaderReadOptions");
            var min = IdlMarshal.DictionaryMember(realm, options, "min");
            return self.Read(view, min.IsUndefined ? 1 : IdlMarshal.ToUnsignedLongLongEnforceRange(realm, min));
        });
    }

    private static void InstallWritableStreamPromises(JsRealm realm)
    {
        var stream = IdlInterfaces.ExistingPrototype(realm, "WritableStream");
        PromiseOperation(realm, stream, "abort", 0, (thisValue, args) =>
            IdlMarshal.Receiver<WritableStream>(realm, thisValue, "WritableStream", "abort").Abort(IdlMarshal.Argument(args, 0)));
        PromiseOperation(realm, stream, "close", 0, (thisValue, _) =>
            IdlMarshal.Receiver<WritableStream>(realm, thisValue, "WritableStream", "close").Close());

        var writer = IdlInterfaces.ExistingPrototype(realm, "WritableStreamDefaultWriter");
        PromiseGetter(realm, writer, "closed", thisValue =>
            IdlMarshal.Receiver<WritableStreamDefaultWriter>(realm, thisValue, "WritableStreamDefaultWriter", "closed").ClosedPromise);
        PromiseGetter(realm, writer, "ready", thisValue =>
            IdlMarshal.Receiver<WritableStreamDefaultWriter>(realm, thisValue, "WritableStreamDefaultWriter", "ready").ReadyPromise);
        PromiseOperation(realm, writer, "abort", 0, (thisValue, args) =>
            IdlMarshal.Receiver<WritableStreamDefaultWriter>(realm, thisValue, "WritableStreamDefaultWriter", "abort").Abort(IdlMarshal.Argument(args, 0)));
        PromiseOperation(realm, writer, "close", 0, (thisValue, _) =>
            IdlMarshal.Receiver<WritableStreamDefaultWriter>(realm, thisValue, "WritableStreamDefaultWriter", "close").Close());
        PromiseOperation(realm, writer, "write", 0, (thisValue, args) =>
            IdlMarshal.Receiver<WritableStreamDefaultWriter>(realm, thisValue, "WritableStreamDefaultWriter", "write").Write(IdlMarshal.Argument(args, 0)));
    }

    /// <summary>Web IDL §3.7.4: an operation that returns a promise rejects it
    /// instead of throwing, including for a bad receiver or argument.</summary>
    private static void PromiseOperation(JsRealm realm, JsObject target, string name, int length, Func<JsValue, JsValue[], JsPromise> body) =>
        EventTargetBinding.DefineMethod(realm, target, name, (thisValue, args) =>
            JsValue.Object(StreamSupport.Catching(realm, () => body(thisValue, args))), length);

    /// <summary>Web IDL §3.7.6: an attribute getter of promise type rejects for a
    /// bad receiver instead of throwing.</summary>
    private static void PromiseGetter(JsRealm realm, JsObject target, string name, Func<JsValue, JsPromise> getter) =>
        EventTargetBinding.DefineAccessor(realm, target, name, (thisValue, _) =>
            JsValue.Object(StreamSupport.Catching(realm, () => getter(thisValue))));

    private sealed record StreamPipeOptions(bool PreventAbort, bool PreventCancel, bool PreventClose, AbortSignalObject? Signal);

    /// <summary>Web IDL conversion of a <c>StreamPipeOptions</c> dictionary.
    /// Members are read in lexicographic order.</summary>
    private static StreamPipeOptions ToStreamPipeOptions(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "StreamPipeOptions");
        bool preventAbort = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "preventAbort"));
        bool preventCancel = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "preventCancel"));
        bool preventClose = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "preventClose"));
        var signal = IdlMarshal.DictionaryMember(realm, dictionary, "signal");
        AbortSignalObject? abortSignal = null;
        if (!signal.IsUndefined)
        {
            abortSignal = signal.IsObject && signal.AsObject is AbortSignalObject s
                ? s
                : throw StreamSupport.TypeError(realm, "Failed to read the 'signal' property from 'StreamPipeOptions': The value is not of type 'AbortSignal'.");
        }

        return new StreamPipeOptions(preventAbort, preventCancel, preventClose, abortSignal);
    }

    /// <summary>Converts an optional <c>object</c> argument: undefined is
    /// missing, and any other non-object is a TypeError.</summary>
    private static JsValue OptionalObject(JsRealm realm, JsValue value, string name) =>
        value.IsUndefined || value.IsObject
            ? value
            : throw StreamSupport.TypeError(realm, $"The '{name}' argument is not an object.");

    private static partial Func<ReadableStream> ConstructReadableStream(JsRealm realm, JsValue[] args)
    {
        var underlyingSource = OptionalObject(realm, IdlMarshal.Argument(args, 0), "underlyingSource");
        var strategy = StreamSupport.ToQueuingStrategy(realm, IdlMarshal.Argument(args, 1));
        return () =>
        {
            var source = underlyingSource.IsUndefined ? JsValue.Null : underlyingSource;
            var underlyingSourceDict = UnderlyingSource.Convert(realm, source);
            var stream = new ReadableStream(realm);
            if (underlyingSourceDict.IsBytes)
            {
                if (strategy.Size is not null)
                {
                    throw StreamSupport.RangeError(realm, "The strategy for a byte stream cannot have a size function.");
                }

                var highWaterMark = StreamSupport.ExtractHighWaterMark(realm, strategy, 0);
                ReadableStreamOps.SetUpReadableByteStreamControllerFromUnderlyingSource(stream, source, underlyingSourceDict, highWaterMark);
            }
            else
            {
                var sizeAlgorithm = StreamSupport.ExtractSizeAlgorithm(realm, strategy);
                var highWaterMark = StreamSupport.ExtractHighWaterMark(realm, strategy, 1);
                ReadableStreamOps.SetUpReadableStreamDefaultControllerFromUnderlyingSource(stream, source, underlyingSourceDict,
                    highWaterMark, sizeAlgorithm);
            }

            return stream;
        };
    }

    private static partial JsValue ReadableStreamStaticFrom(JsRealm realm, JsValue @asyncIterable) =>
        IdlInterfaces.Wrap(realm, ReadableStreamOps.ReadableStreamFromIterable(realm, @asyncIterable));

    private static partial JsValue ReadableStreamGetReader(JsRealm realm, ReadableStream self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ReadableStreamGetReaderOptions");
        var mode = IdlMarshal.DictionaryMember(realm, options, "mode");
        if (mode.IsUndefined)
        {
            return IdlInterfaces.Wrap(realm, ReadableStreamOps.AcquireReadableStreamDefaultReader(self));
        }

        if (IdlMarshal.ToDomString(realm, mode) != "byob")
        {
            throw StreamSupport.TypeError(realm, "The provided value is not a valid ReadableStreamReaderMode.");
        }

        return IdlInterfaces.Wrap(realm, ReadableStreamOps.AcquireReadableStreamBYOBReader(self));
    }

    private static partial JsValue ReadableStreamPipeThrough(JsRealm realm, ReadableStream self, JsValue[] args)
    {
        var transform = ToReadableWritablePair(realm, args[0]);
        var options = ToStreamPipeOptions(realm, IdlMarshal.Argument(args, 1));
        if (ReadableStreamOps.IsReadableStreamLocked(self))
        {
            throw StreamSupport.TypeError(realm, "Cannot pipe a locked ReadableStream.");
        }

        if (WritableStreamOps.IsWritableStreamLocked(transform.Writable))
        {
            throw StreamSupport.TypeError(realm, "Cannot pipe to a locked WritableStream.");
        }

        var promise = ReadableStreamOps.ReadableStreamPipeTo(self, transform.Writable, options.PreventClose, options.PreventAbort,
            options.PreventCancel, options.Signal);
        StreamPromises.MarkAsHandled(promise);
        return IdlInterfaces.Wrap(realm, transform.Readable);
    }

    private static partial JsValue ReadableStreamTee(JsRealm realm, ReadableStream self, JsObject wrapper)
    {
        var (branch1, branch2) = ReadableStreamOps.ReadableStreamTee(self);
        return JsValue.Object(new JsArray(realm, [IdlInterfaces.Wrap(realm, branch1), IdlInterfaces.Wrap(realm, branch2)]));
    }

    private static partial Func<ReadableStreamDefaultReader> ConstructReadableStreamDefaultReader(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "ReadableStreamDefaultReader", "constructor");
        var stream = IdlMarshal.ToInterface<ReadableStream>(realm, args[0], "ReadableStream");
        return () =>
        {
            var reader = new ReadableStreamDefaultReader(realm);
            ReadableStreamOps.SetUpReadableStreamDefaultReader(reader, stream);
            return reader;
        };
    }

    private static partial Func<ReadableStreamBYOBReader> ConstructReadableStreamBYOBReader(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "ReadableStreamBYOBReader", "constructor");
        var stream = IdlMarshal.ToInterface<ReadableStream>(realm, args[0], "ReadableStream");
        return () =>
        {
            var reader = new ReadableStreamBYOBReader(realm);
            ReadableStreamOps.SetUpReadableStreamBYOBReader(reader, stream);
            return reader;
        };
    }

    private static partial JsValue ReadableStreamDefaultControllerDesiredSize(JsRealm realm, ReadableStreamDefaultController self, JsObject wrapper) =>
        StreamSupport.NullableNumber(self.DesiredSize);

    private static partial JsValue ReadableByteStreamControllerByobRequest(JsRealm realm, ReadableByteStreamController self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, self.GetByobRequest());

    private static partial JsValue ReadableByteStreamControllerDesiredSize(JsRealm realm, ReadableByteStreamController self, JsObject wrapper) =>
        StreamSupport.NullableNumber(self.DesiredSize);

    private static partial JsValue ReadableByteStreamControllerEnqueue(JsRealm realm, ReadableByteStreamController self, JsValue[] args)
    {
        self.Enqueue(ByteStreamSupport.ToArrayBufferView(realm, args[0]));
        return JsValue.Undefined;
    }

    private static partial JsValue ReadableStreamBYOBRequestView(JsRealm realm, ReadableStreamBYOBRequest self, JsObject wrapper) =>
        self.View is { } view ? JsValue.Object(view) : JsValue.Null;

    private static partial JsValue ReadableStreamBYOBRequestRespond(JsRealm realm, ReadableStreamBYOBRequest self, JsValue[] args)
    {
        self.Respond(IdlMarshal.ToUnsignedLongLongEnforceRange(realm, args[0]));
        return JsValue.Undefined;
    }

    private static partial JsValue ReadableStreamBYOBRequestRespondWithNewView(JsRealm realm, ReadableStreamBYOBRequest self, JsValue[] args)
    {
        self.RespondWithNewView(ByteStreamSupport.ToArrayBufferView(realm, args[0]));
        return JsValue.Undefined;
    }

    private static partial Func<WritableStream> ConstructWritableStream(JsRealm realm, JsValue[] args)
    {
        var underlyingSink = OptionalObject(realm, IdlMarshal.Argument(args, 0), "underlyingSink");
        var strategy = StreamSupport.ToQueuingStrategy(realm, IdlMarshal.Argument(args, 1));
        return () =>
        {
            var sink = underlyingSink.IsUndefined ? JsValue.Null : underlyingSink;
            var underlyingSinkDict = UnderlyingSink.Convert(realm, sink);
            if (underlyingSinkDict.HasType)
            {
                throw StreamSupport.RangeError(realm, "Invalid type is specified.");
            }

            var stream = new WritableStream(realm);
            var sizeAlgorithm = StreamSupport.ExtractSizeAlgorithm(realm, strategy);
            var highWaterMark = StreamSupport.ExtractHighWaterMark(realm, strategy, 1);
            WritableStreamOps.SetUpWritableStreamDefaultControllerFromUnderlyingSink(stream, sink, underlyingSinkDict, highWaterMark, sizeAlgorithm);
            return stream;
        };
    }

    private static partial Func<WritableStreamDefaultWriter> ConstructWritableStreamDefaultWriter(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "WritableStreamDefaultWriter", "constructor");
        var stream = IdlMarshal.ToInterface<WritableStream>(realm, args[0], "WritableStream");
        return () =>
        {
            var writer = new WritableStreamDefaultWriter(realm);
            WritableStreamOps.SetUpWritableStreamDefaultWriter(writer, stream);
            return writer;
        };
    }

    private static partial JsValue WritableStreamDefaultWriterDesiredSize(JsRealm realm, WritableStreamDefaultWriter self, JsObject wrapper) =>
        StreamSupport.NullableNumber(self.DesiredSize);

    private static partial JsValue WritableStreamDefaultControllerSignal(JsRealm realm, WritableStreamDefaultController self, JsObject wrapper) =>
        JsValue.Object(self.Signal);

    private static partial Func<TransformStream> ConstructTransformStream(JsRealm realm, JsValue[] args)
    {
        var transformer = OptionalObject(realm, IdlMarshal.Argument(args, 0), "transformer");
        var writableStrategy = StreamSupport.ToQueuingStrategy(realm, IdlMarshal.Argument(args, 1));
        var readableStrategy = StreamSupport.ToQueuingStrategy(realm, IdlMarshal.Argument(args, 2));
        return () => TransformStreamOps.Construct(realm, transformer.IsUndefined ? JsValue.Null : transformer, writableStrategy, readableStrategy);
    }

    private static partial JsValue TransformStreamDefaultControllerDesiredSize(JsRealm realm, TransformStreamDefaultController self, JsObject wrapper) =>
        StreamSupport.NullableNumber(self.DesiredSize);

    /// <summary>Web IDL conversion of a <c>QueuingStrategyInit</c> dictionary.</summary>
    private static double ToQueuingStrategyInit(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "QueuingStrategyInit");
        return AbstractOperations.ToNumber(realm, IdlMarshal.RequiredMember(realm, dictionary, "QueuingStrategyInit", "highWaterMark"));
    }

    private static partial Func<ByteLengthQueuingStrategy> ConstructByteLengthQueuingStrategy(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "ByteLengthQueuingStrategy", "constructor");
        double highWaterMark = ToQueuingStrategyInit(realm, args[0]);
        return () => new ByteLengthQueuingStrategy(highWaterMark);
    }

    private static partial JsValue ByteLengthQueuingStrategyHighWaterMark(JsRealm realm, ByteLengthQueuingStrategy self, JsObject wrapper) =>
        JsValue.Number(self.HighWaterMark);

    private static partial JsValue ByteLengthQueuingStrategySize(JsRealm realm, ByteLengthQueuingStrategy self, JsObject wrapper) =>
        ByteLengthQueuingStrategy.SizeFunction(realm);

    private static partial Func<CountQueuingStrategy> ConstructCountQueuingStrategy(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "CountQueuingStrategy", "constructor");
        double highWaterMark = ToQueuingStrategyInit(realm, args[0]);
        return () => new CountQueuingStrategy(highWaterMark);
    }

    private static partial JsValue CountQueuingStrategyHighWaterMark(JsRealm realm, CountQueuingStrategy self, JsObject wrapper) =>
        JsValue.Number(self.HighWaterMark);

    private static partial JsValue CountQueuingStrategySize(JsRealm realm, CountQueuingStrategy self, JsObject wrapper) =>
        CountQueuingStrategy.SizeFunction(realm);

    private static partial Func<CompressionStream> ConstructCompressionStream(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "CompressionStream", "constructor");
        var format = IdlMarshal.ToDomString(realm, args[0]);
        return () => new CompressionStream(realm, format);
    }

    private static partial Func<DecompressionStream> ConstructDecompressionStream(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "DecompressionStream", "constructor");
        var format = IdlMarshal.ToDomString(realm, args[0]);
        return () => new DecompressionStream(realm, format);
    }

    private static partial Func<Streams.TextEncoderStream> ConstructTextEncoderStream(JsRealm realm, JsValue[] args) =>
        () => new Streams.TextEncoderStream(realm);

    private static partial Func<Streams.TextDecoderStream> ConstructTextDecoderStream(JsRealm realm, JsValue[] args)
    {
        var label = IdlMarshal.Argument(args, 0);
        string encoding = label.IsUndefined ? "utf-8" : IdlMarshal.ToDomString(realm, label);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "TextDecoderOptions");
        bool fatal = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "fatal"));
        bool ignoreBom = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "ignoreBOM"));
        return () =>
        {
            TextDecoder decoder;
            try
            {
                decoder = new TextDecoder(encoding, fatal, ignoreBom);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw StreamSupport.RangeError(realm, "Unsupported TextDecoderStream encoding.");
            }

            return new Streams.TextDecoderStream(realm, decoder);
        };
    }

    /// <summary>A default asynchronous iterator object of <c>ReadableStream</c>
    /// (Web IDL §3.7.10.1).</summary>
    private sealed class ReadableStreamAsyncIterator(JsObject prototype, ReadableStreamDefaultReader reader, bool preventCancel) : JsObject(prototype)
    {
        public ReadableStreamDefaultReader Reader { get; } = reader;

        public bool PreventCancel { get; } = preventCancel;

        public bool IsFinished { get; set; }

        public JsPromise? OngoingPromise { get; set; }
    }

    private static partial void InstallReadableStreamIterable(JsRealm realm, JsObject prototype)
    {
        var iteratorPrototype = new JsObject(realm.AsyncIteratorPrototype);
        EventTargetBinding.DefineMethod(realm, iteratorPrototype, "next", (thisValue, _) => AsyncIteratorNext(realm, thisValue), 0);
        EventTargetBinding.DefineMethod(realm, iteratorPrototype, "return", (thisValue, args) =>
            AsyncIteratorReturn(realm, thisValue, IdlMarshal.Argument(args, 0)), 1);
        iteratorPrototype.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("ReadableStream AsyncIterator"), writable: false, enumerable: false, configurable: true));

        var values = new JsNativeFunction(realm, "values", 0, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<ReadableStream>(realm, thisValue, "ReadableStream", "values");
            var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "ReadableStreamIteratorOptions");
            bool preventCancel = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "preventCancel"));
            var reader = ReadableStreamOps.AcquireReadableStreamDefaultReader(self);
            return JsValue.Object(new ReadableStreamAsyncIterator(iteratorPrototype, reader, preventCancel));
        });
        prototype.DefineOwnProperty("values", EventTargetBinding.IdlOperationProperty(JsValue.Object(values)));
        prototype.DefineOwnProperty(SymbolCtor.AsyncIterator, PropertyDescriptor.BuiltinMethod(JsValue.Object(values)));
    }

    /// <summary>The <c>next()</c> method of the asynchronous iterator prototype.</summary>
    private static JsValue AsyncIteratorNext(JsRealm realm, JsValue thisValue)
    {
        if (!thisValue.IsObject || thisValue.AsObject is not ReadableStreamAsyncIterator iterator)
        {
            return JsValue.Object(StreamPromises.RejectedWith(realm, realm.NewTypeError("next() called on an object that is not a ReadableStream async iterator.")));
        }

        JsPromise NextSteps()
        {
            if (iterator.IsFinished)
            {
                return StreamPromises.ResolvedWith(realm, StreamSupport.ReadResult(realm, JsValue.Undefined, done: true));
            }

            var nextPromise = GetNextIterationResult(realm, iterator.Reader);
            return StreamPromises.Transform(realm, nextPromise, next =>
            {
                iterator.OngoingPromise = null;
                if (next.IsObject && ReferenceEquals(next.AsObject, EndOfIteration))
                {
                    iterator.IsFinished = true;
                    return StreamSupport.ReadResult(realm, JsValue.Undefined, done: true);
                }

                return StreamSupport.ReadResult(realm, next, done: false);
            }, reason =>
            {
                iterator.OngoingPromise = null;
                iterator.IsFinished = true;
                throw new JsThrow(reason);
            });
        }

        iterator.OngoingPromise = iterator.OngoingPromise is { } ongoing
            ? AfterOngoing(realm, ongoing, NextSteps)
            : NextSteps();
        return JsValue.Object(iterator.OngoingPromise);
    }

    /// <summary>The <c>return(value)</c> method of the asynchronous iterator prototype.</summary>
    private static JsValue AsyncIteratorReturn(JsRealm realm, JsValue thisValue, JsValue value)
    {
        if (!thisValue.IsObject || thisValue.AsObject is not ReadableStreamAsyncIterator iterator)
        {
            return JsValue.Object(StreamPromises.RejectedWith(realm, realm.NewTypeError("return() called on an object that is not a ReadableStream async iterator.")));
        }

        JsPromise ReturnSteps()
        {
            if (iterator.IsFinished)
            {
                return StreamPromises.ResolvedWith(realm, StreamSupport.ReadResult(realm, value, done: true));
            }

            iterator.IsFinished = true;
            return AsyncIteratorReturnAlgorithm(realm, iterator, value);
        }

        iterator.OngoingPromise = iterator.OngoingPromise is { } ongoing
            ? AfterOngoing(realm, ongoing, ReturnSteps)
            : ReturnSteps();
        return JsValue.Object(StreamPromises.Transform(realm, iterator.OngoingPromise, _ => StreamSupport.ReadResult(realm, value, done: true)));
    }

    /// <summary>Runs <paramref name="steps"/> once <paramref name="ongoing"/>
    /// settles either way, and returns a promise for their result.</summary>
    private static JsPromise AfterOngoing(JsRealm realm, JsPromise ongoing, Func<JsPromise> steps) =>
        StreamPromises.Transform(realm, ongoing, _ => JsValue.Object(steps()), _ => JsValue.Object(steps()));

    /// <summary>The steps to get the next iteration result of a ReadableStream.</summary>
    private static JsPromise GetNextIterationResult(JsRealm realm, ReadableStreamDefaultReader reader)
    {
        var promise = StreamPromises.New(realm);
        ReadableStreamOps.ReadableStreamDefaultReaderRead(reader, new ReadRequest(
            chunk => StreamPromises.Resolve(realm, promise, chunk),
            () =>
            {
                ReadableStreamOps.ReadableStreamDefaultReaderRelease(reader);
                StreamPromises.Resolve(realm, promise, JsValue.Object(EndOfIteration));
            },
            e =>
            {
                ReadableStreamOps.ReadableStreamDefaultReaderRelease(reader);
                StreamPromises.Reject(realm, promise, e);
            }));
        return promise;
    }

    /// <summary>The asynchronous iterator return algorithm of a ReadableStream.</summary>
    private static JsPromise AsyncIteratorReturnAlgorithm(JsRealm realm, ReadableStreamAsyncIterator iterator, JsValue arg)
    {
        var reader = iterator.Reader;
        if (!iterator.PreventCancel)
        {
            var result = ReadableStreamOps.ReadableStreamReaderGenericCancel(reader, arg);
            ReadableStreamOps.ReadableStreamDefaultReaderRelease(reader);
            return result;
        }

        ReadableStreamOps.ReadableStreamDefaultReaderRelease(reader);
        return StreamPromises.ResolvedWithUndefined(realm);
    }
}
