// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Dom.Media;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// Web IDL §3.2.18 enumeration values index these keyword arrays from 1, after each C# enum's Unknown member.
internal static partial class MediaSourceBindings
{
    private static readonly string[] ReadyStates = ["closed", "open", "ended"];
    private static readonly string[] EndOfStreamErrors = ["network", "decode"];
    private static readonly string[] AppendModes = ["segments", "sequence"];

    // The event loop of each dedicated worker realm, which a worker MediaSource queues its tasks on from any thread.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, Action<Action>> WorkerQueues = [];

    // The sources each dedicated worker realm constructed, which learn when the worker ends.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, List<MediaSource>> WorkerSources = [];

    /// <summary>Binds the Media Source Extensions interfaces of a window. Each object is an event target.</summary>
    internal static void InstallWindow(JsRealm realm)
    {
        RegisterWrappers(realm);
        foreach (var name in (ReadOnlySpan<string>)["MediaSource", "SourceBuffer", "SourceBufferList"])
        {
            Generated.DeclarativeMembersGenerated.Install(realm, name);
        }
    }

    /// <summary>Binds the Media Source Extensions interfaces of a dedicated worker. <paramref name="queueTask"/>
    /// queues a task on the worker's event loop from any thread. The worker's declarative members install the event
    /// handlers.</summary>
    internal static void InstallDedicatedWorker(JsRealm realm, Action<Action> queueTask)
    {
        WorkerQueues.AddOrUpdate(realm, queueTask);
        RegisterWrappers(realm);
        InstallWorkerTimeRanges(realm);
    }

    // SourceBuffer.buffered returns a TimeRanges in a dedicated worker, but the HTML Standard exposes TimeRanges only
    // in windows. A worker therefore gets the prototype and its members without a global interface object.
    private static void InstallWorkerTimeRanges(JsRealm realm)
    {
        var prototype = IdlInterfaces.DefineWithoutInterfaceObject<TimeRanges>(realm, "TimeRanges", null);
        IdlInterfaces.Getter(realm, prototype, "length", thisValue =>
            JsValue.Number(unchecked((uint)IdlMarshal.Receiver<TimeRanges>(realm, thisValue, "TimeRanges", "length").Length)));
        IdlInterfaces.Operation(realm, prototype, "start", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<TimeRanges>(realm, thisValue, "TimeRanges", "start");
            IdlMarshal.RequireArguments(realm, args, 1, "TimeRanges", "start");
            return JsValue.Number(self.Start(IdlMarshal.ToUnsignedLong(realm, IdlMarshal.Argument(args, 0))));
        });
        IdlInterfaces.Operation(realm, prototype, "end", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<TimeRanges>(realm, thisValue, "TimeRanges", "end");
            IdlMarshal.RequireArguments(realm, args, 1, "TimeRanges", "end");
            return JsValue.Number(self.End(IdlMarshal.ToUnsignedLong(realm, IdlMarshal.Argument(args, 0))));
        });
    }

    /// <summary>The dedicated worker of <paramref name="realm"/> ended, on its thread: its sources stop serving their
    /// media elements.</summary>
    internal static void ShutdownDedicatedWorker(JsRealm realm)
    {
        if (WorkerSources.TryGetValue(realm, out var sources))
        {
            foreach (var source in sources)
            {
                source.WorkerEnded();
            }
        }
    }

    private static void RegisterWrappers(JsRealm realm)
    {
        RegisterEventTarget<MediaSource>(realm);
        RegisterEventTarget<SourceBuffer>(realm);
        IdlInterfaces.RegisterWrapper<SourceBufferList>(realm, (prototype, list) =>
        {
            var wrapper = SourceBufferListProperties.Wrap(realm, prototype, list);
            EventTargetBinding.BindWrapper(wrapper, list);
            return wrapper;
        });
        Install(realm);

        // §3.6 canConstructInDedicatedWorker is a static attribute, which the generator does not bind.
        if (realm.GlobalObject.Get("MediaSource") is { IsObject: true } constructor)
        {
            IdlInterfaces.Getter(realm, constructor.AsObject, "canConstructInDedicatedWorker", static _ => JsValue.True);
        }
    }

    private static void RegisterEventTarget<T>(JsRealm realm) where T : EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });

    private static partial Func<MediaSource> ConstructMediaSource(JsRealm realm, JsValue[] args) =>
        WorkerQueues.TryGetValue(realm, out var queueTask)
            ? () =>
            {
                var source = MediaSource.InDedicatedWorker(queueTask, CreateDecoder);
                source.DecodeContainer = DecodeContainer;
                WorkerSources.GetOrCreateValue(realm).Add(source);
                return source;
            }
            : () => new MediaSource(WindowBinding.AssociatedDocument(realm), CreateDecoder) { DecodeContainer = DecodeContainer };

    private static (DecodedAudio? Audio, DecodedVideo? Video) DecodeContainer(byte[] bytes)
    {
        try
        {
            var media = ContainerMediaDecoder.Decode(bytes, true, CancellationToken.None);
            return (media.Audio, media.Video);
        }
        catch (MediaDecodeException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>The media provider object of a <c>srcObject</c> value that is a Media Source Extensions object, or
    /// null for any other value.</summary>
    internal static object? ToMediaProvider(JsValue value) =>
        IdlInterfaces.Unwrap<MediaSource>(value) as object ?? IdlInterfaces.Unwrap<MediaSourceHandle>(value);

    // Each run of continuous frames gets its own decoder, which keeps the Layer III bit reservoir.
    private static MpegAudioFrameDecoder CreateDecoder()
    {
        var decoder = new Mp3FrameDecoder();
        return frame =>
        {
            try
            {
                return decoder.DecodeFrame(frame);
            }
            catch (MediaDecodeException ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        };
    }

    private static partial JsValue MediaSourceStaticIsTypeSupported(JsRealm realm, string @type) =>
        JsValue.Boolean(MediaSource.IsTypeSupported(@type));

    private static partial JsValue MediaSourceReadyState(JsRealm realm, MediaSource self, JsObject wrapper) =>
        JsValue.String(ReadyStates[(int)self.ReadyState - 1]);

    private static partial JsValue GetMediaSourceDuration(JsRealm realm, MediaSource self, JsObject wrapper) =>
        JsValue.Number(self.Duration);

    private static partial void SetMediaSourceDuration(JsRealm realm, MediaSource self, JsObject wrapper, JsValue value) =>
        self.SetDuration(AbstractOperations.ToNumber(realm, value));

    private static partial JsValue MediaSourceEndOfStream(JsRealm realm, MediaSource self, JsValue[] args)
    {
        var value = IdlMarshal.Argument(args, 0);
        EndOfStreamError? error = value.IsUndefined ? null : (EndOfStreamError)ToEnum(realm, value, EndOfStreamErrors, "EndOfStreamError");
        self.EndOfStream(error);
        return JsValue.Undefined;
    }

    private static partial JsValue GetSourceBufferMode(JsRealm realm, SourceBuffer self, JsObject wrapper) =>
        JsValue.String(AppendModes[(int)self.Mode - 1]);

    // Web IDL §3.7.6 attribute setter: a string that is not an enumeration value is ignored.
    private static partial void SetSourceBufferMode(JsRealm realm, SourceBuffer self, JsObject wrapper, JsValue value)
    {
        var index = Array.IndexOf(AppendModes, IdlMarshal.ToDomString(realm, value));
        if (index >= 0)
        {
            self.SetMode((AppendMode)(index + 1));
        }
    }

    private static partial JsValue GetSourceBufferTimestampOffset(JsRealm realm, SourceBuffer self, JsObject wrapper) =>
        JsValue.Number(self.TimestampOffset);

    private static partial void SetSourceBufferTimestampOffset(JsRealm realm, SourceBuffer self, JsObject wrapper, JsValue value) =>
        self.SetTimestampOffset(IdlMarshal.ToDouble(realm, value));

    private static partial JsValue GetSourceBufferAppendWindowStart(JsRealm realm, SourceBuffer self, JsObject wrapper) =>
        JsValue.Number(self.AppendWindowStart);

    private static partial void SetSourceBufferAppendWindowStart(JsRealm realm, SourceBuffer self, JsObject wrapper, JsValue value) =>
        self.SetAppendWindowStart(IdlMarshal.ToDouble(realm, value));

    private static partial JsValue GetSourceBufferAppendWindowEnd(JsRealm realm, SourceBuffer self, JsObject wrapper) =>
        JsValue.Number(self.AppendWindowEnd);

    private static partial void SetSourceBufferAppendWindowEnd(JsRealm realm, SourceBuffer self, JsObject wrapper, JsValue value) =>
        self.SetAppendWindowEnd(AbstractOperations.ToNumber(realm, value));

    private static partial JsValue SourceBufferAppendBuffer(JsRealm realm, SourceBuffer self, JsValue[] args)
    {
        self.AppendBuffer(IdlMarshal.ToBufferSource(realm, args[0]).ReadBytes);
        return JsValue.Undefined;
    }

    private static int ToEnum(JsRealm realm, JsValue value, string[] keywords, string typeName)
    {
        var index = Array.IndexOf(keywords, IdlMarshal.ToDomString(realm, value));
        return index >= 0
            ? index + 1
            : throw new JsThrow(realm.NewTypeError($"The value is not a valid {typeName} value."));
    }
}
