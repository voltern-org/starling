// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Media;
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

    /// <summary>Binds the Media Source Extensions interfaces of a window. Each object is an event target.</summary>
    internal static void InstallWindow(JsRealm realm)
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
        foreach (var name in (ReadOnlySpan<string>)["MediaSource", "SourceBuffer", "SourceBufferList"])
        {
            Generated.DeclarativeMembersGenerated.Install(realm, name);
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
        () => new MediaSource(WindowBinding.AssociatedDocument(realm), CreateDecoder);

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
