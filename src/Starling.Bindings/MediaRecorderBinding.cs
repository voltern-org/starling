// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Dom.Events;
using Starling.Html.MediaCapture;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net;

namespace Starling.Bindings;

/// <summary>MediaStream Recording §2.7 <c>RecordingState</c>.</summary>
internal enum RecordingState
{
    Unknown = 0,
    Inactive,
    Recording,
    Paused,
}

/// <summary>MediaStream Recording §2.3: methods change <see cref="State"/> at once and fire events as tasks.</summary>
internal sealed class MediaRecorder(JsRealm realm, MediaStream stream, string constrainedMimeType) : EventTarget
{
    public JsRealm Realm { get; } = realm;

    public MediaStream Stream { get; } = stream;

    /// <summary>The [[ConstrainedMimeType]] slot: the type the page asked for.</summary>
    public string ConstrainedMimeType { get; } = constrainedMimeType;

    public string MimeType { get; set; } = constrainedMimeType;

    public RecordingState State { get; set; } = RecordingState.Inactive;

    /// <summary>The [[ConstrainedBitsPerSecond]] slot: the aggregate target the page asked for, if any.</summary>
    public required int? ConstrainedBitsPerSecond { get; init; }

    public required int AudioBitsPerSecond { get; set; }

    public required int VideoBitsPerSecond { get; set; }

    public required string AudioBitrateMode { get; init; }

    /// <summary>Both video key frame interval options were given, which <c>start()</c> rejects.</summary>
    public required bool HasBothKeyFrameIntervals { get; init; }

    /// <summary>The recording that gathers data, from <c>start()</c> until the task that ends it.</summary>
    public MediaRecording? Recording { get; set; }

    /// <summary>True once a task that ends the current recording is queued.</summary>
    public bool EndQueued { get; set; }

    /// <summary>True while a task that takes a timeslice of data is queued.</summary>
    public bool SliceQueued { get; set; }
}

/// <summary>MediaStream Recording §3 <c>BlobEvent</c>.</summary>
internal sealed class BlobEvent(string type, EventInit init, WebBlob data, double timecode) : Event(type, init)
{
    public WebBlob Data { get; } = data;

    /// <summary>Milliseconds from the recording's first data to this event's first data.</summary>
    public double Timecode { get; } = timecode;
}

internal static partial class MediaRecorderBindings
{
    // §2.1 step 14 and §2.3 step 11: targets the User Agent deems reasonable. WAVE PCM and Motion JPEG have no
    // bitrate control, so these only report the request.
    private const int DefaultAudioBitsPerSecond = 128_000;
    private const int DefaultVideoBitsPerSecond = 2_500_000;

    private static partial Func<MediaRecorder> ConstructMediaRecorder(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "MediaRecorder", "constructor");
        var stream = IdlInterfaces.Unwrap<MediaStream>(args[0])
            ?? throw new JsThrow(realm.NewTypeError("Failed to construct 'MediaRecorder': parameter 1 is not of type 'MediaStream'."));

        // Web IDL converts dictionary members in lexicographic order.
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "MediaRecorderOptions");
        var modeValue = IdlMarshal.DictionaryMember(realm, options, "audioBitrateMode");
        var mode = modeValue.IsUndefined ? "variable" : IdlMarshal.ToDomString(realm, modeValue);
        if (mode is not ("constant" or "variable"))
        {
            throw new JsThrow(realm.NewTypeError($"Failed to construct 'MediaRecorder': '{mode}' is not a valid value for audioBitrateMode."));
        }

        var audioBits = UnsignedLong(realm, options, "audioBitsPerSecond");
        var bits = UnsignedLong(realm, options, "bitsPerSecond");
        var mimeValue = IdlMarshal.DictionaryMember(realm, options, "mimeType");
        var mimeType = mimeValue.IsUndefined ? "" : IdlMarshal.ToDomString(realm, mimeValue);
        var videoBits = UnsignedLong(realm, options, "videoBitsPerSecond");
        var keyFrameCount = UnsignedLong(realm, options, "videoKeyFrameIntervalCount");
        var keyFrameDurationValue = IdlMarshal.DictionaryMember(realm, options, "videoKeyFrameIntervalDuration");
        var hasKeyFrameDuration = !keyFrameDurationValue.IsUndefined;
        if (hasKeyFrameDuration)
        {
            IdlMarshal.ToDouble(realm, keyFrameDurationValue);
        }

        // §2.1 step 4.
        if (!MediaRecorderFormats.IsTypeSupported(mimeType, deferNewerCodecsCheck: true))
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", $"Failed to construct 'MediaRecorder': '{mimeType}' is not a type Starling records.");
        }

        // §2.1 step 15: the aggregate target goes to the kinds of the stream's live tracks.
        var (audioShare, videoShare) = bits is { } total
            ? SplitBits(total, HasLive(stream, "video"), HasLive(stream, "audio"))
            : (audioBits ?? DefaultAudioBitsPerSecond, videoBits ?? DefaultVideoBitsPerSecond);
        return () => new MediaRecorder(realm, stream, mimeType)
        {
            ConstrainedBitsPerSecond = bits,
            AudioBitsPerSecond = audioShare,
            VideoBitsPerSecond = videoShare,
            AudioBitrateMode = mode,
            HasBothKeyFrameIntervals = hasKeyFrameDuration && keyFrameCount is not null,
        };
    }

    // §2.1 step 15 and §2.3 step 9: without video, audio takes the whole target. With both kinds, audio takes half
    // of it, at most the default audio target, and video takes the rest, so the sum is the target.
    private static (int Audio, int Video) SplitBits(int total, bool video, bool audio)
    {
        var audioShare = !video ? total : audio ? Math.Min(DefaultAudioBitsPerSecond, total / 2) : 0;
        return (audioShare, total - audioShare);
    }

    private static bool HasLive(MediaStream stream, string kind)
    {
        foreach (var track in stream.Tracks)
        {
            if (track.ReadyState == MediaStreamTrackState.Live && track.Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    private static int? UnsignedLong(JsRealm realm, JsObject? options, string member)
    {
        var value = IdlMarshal.DictionaryMember(realm, options, member);
        return value.IsUndefined ? null : IdlMarshal.ToUnsignedLong(realm, value);
    }

    private static partial JsValue MediaRecorderStream(JsRealm realm, MediaRecorder self, JsObject wrapper)
        => IdlInterfaces.Wrap(realm, self.Stream);

    private static partial JsValue MediaRecorderState(JsRealm realm, MediaRecorder self, JsObject wrapper) => JsValue.String(self.State switch
    {
        RecordingState.Recording => "recording",
        RecordingState.Paused => "paused",
        _ => "inactive",
    });

    private static partial JsValue MediaRecorderAudioBitrateMode(JsRealm realm, MediaRecorder self, JsObject wrapper)
        => JsValue.String(self.AudioBitrateMode);

    private static partial JsValue MediaRecorderStaticIsTypeSupported(JsRealm realm, string @type)
        => JsValue.Boolean(MediaRecorderFormats.IsTypeSupported(@type, deferNewerCodecsCheck: false));

    // §2.3 start(timeslice).
    private static partial JsValue MediaRecorderStart(JsRealm realm, MediaRecorder self, JsObject wrapper, int? @timeslice)
    {
        if (self.State != RecordingState.Inactive)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The MediaRecorder is already recording.");
        }

        if (!self.Stream.Active)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "The MediaStream is inactive.");
        }

        if (self.HasBothKeyFrameIntervals)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "videoKeyFrameIntervalDuration and videoKeyFrameIntervalCount cannot both be set.");
        }

        MediaStreamTrack? videoTrack = null;
        AudioMediaStreamTrack? audioTrack = null;
        foreach (var track in self.Stream.Tracks)
        {
            if (track.ReadyState != MediaStreamTrackState.Live)
            {
                continue;
            }

            if (track.Kind == "video" && videoTrack is null)
            {
                videoTrack = track;
            }
            else if (track is AudioMediaStreamTrack audio && audioTrack is null)
            {
                audioTrack = audio;
            }
            else
            {
                throw DomExceptionBinding.Throw(realm, "NotSupportedError",
                    "Starling records at most one live audio track and one live video track.");
            }
        }

        var video = videoTrack is not null;

        // Step 9: the aggregate target goes to the tracks recorded.
        if (self.ConstrainedBitsPerSecond is { } total)
        {
            (self.AudioBitsPerSecond, self.VideoBitsPerSecond) = SplitBits(total, video, audioTrack is not null);
        }
        var encoder = CanvasBindings.HostForRealm(realm)?.Rasterizer;
        if (video && encoder is null)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "The window has no image encoder to record video with.");
        }

        self.State = RecordingState.Recording;
        self.EndQueued = false;
        self.SliceQueued = false;

        // Step 15.2: a codec the constructor deferred is one Starling cannot record.
        var tracks = !video ? RecordingTracks.Audio
            : audioTrack is null ? RecordingTracks.Video : RecordingTracks.AudioAndVideo;
        if (!MediaRecorderFormats.CanRecord(self.ConstrainedMimeType, tracks))
        {
            self.EndQueued = true;
            QueueTask(self, () =>
            {
                Inactivate(self);
                FireError(self, "NotSupportedError", $"Starling cannot record '{self.ConstrainedMimeType}'.");
                Fire(self, "stop");
            });
            return JsValue.Undefined;
        }

        MediaRecording recording = videoTrack is not null
            ? VideoRecording.Start(self.Stream, videoTrack, audioTrack, PerformanceTimelineBindings.TimelineFor(realm).Now(),
                image => encoder!.Encode(image, CanvasImageFormat.Jpeg, null))
            : MicrophoneRecording.Start(self.Stream, audioTrack!);
        self.Recording = recording;
        uint? slice = @timeslice is { } ms ? unchecked((uint)ms) : null;
        recording.Gathered += () =>
        {
            // Step 15.7: once a timeslice of data is gathered, a new blob starts. The task takes the data, so its event
            // keeps its place among those of requestData() and the end.
            if (slice is { } length && !self.SliceQueued && self.State != RecordingState.Inactive && ReferenceEquals(self.Recording, recording)
                && recording.ChunkMilliseconds >= length)
            {
                self.SliceQueued = true;
                QueueTask(self, () =>
                {
                    self.SliceQueued = false;
                    if (!self.EndQueued && ReferenceEquals(self.Recording, recording) && recording.ChunkMilliseconds > 0)
                    {
                        var (blob, timecode) = TakeBlob(self, recording, last: false);
                        FireData(self, blob, timecode);
                    }
                });
            }
        };
        recording.TrackEnded += () => QueueEnd(self, recording, error: null);
        recording.TrackSetChanged += () => QueueEnd(self, recording, error: "InvalidModificationError");
        QueueTask(self, () =>
        {
            if (ReferenceEquals(self.Recording, recording) && self.State != RecordingState.Inactive)
            {
                self.MimeType = MediaRecorderFormats.Extend(self.ConstrainedMimeType, recording.DefaultMimeType);
            }

            Fire(self, "start");
        });
        return JsValue.Undefined;
    }

    // §2.3 stop().
    private static partial JsValue MediaRecorderStop(JsRealm realm, MediaRecorder self, JsObject wrapper)
    {
        if (self.State == RecordingState.Inactive)
        {
            return JsValue.Undefined;
        }

        Inactivate(self);
        if (self.EndQueued || self.Recording is not { } recording)
        {
            return JsValue.Undefined;
        }

        self.EndQueued = true;
        QueueTask(self, () =>
        {
            recording.Stop();
            FinishRecording(self, recording);
        });
        return JsValue.Undefined;
    }

    // §2.3 pause().
    private static partial JsValue MediaRecorderPause(JsRealm realm, MediaRecorder self, JsObject wrapper)
    {
        if (self.State == RecordingState.Inactive)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The MediaRecorder is not recording.");
        }

        if (self.State == RecordingState.Paused)
        {
            return JsValue.Undefined;
        }

        self.State = RecordingState.Paused;
        var recording = self.Recording;
        QueueTask(self, () =>
        {
            if (recording is not null)
            {
                recording.Pull();
                recording.Paused = true;
            }

            Fire(self, "pause");
        });
        return JsValue.Undefined;
    }

    // §2.3 resume().
    private static partial JsValue MediaRecorderResume(JsRealm realm, MediaRecorder self, JsObject wrapper)
    {
        if (self.State == RecordingState.Inactive)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The MediaRecorder is not recording.");
        }

        if (self.State == RecordingState.Recording)
        {
            return JsValue.Undefined;
        }

        self.State = RecordingState.Recording;
        var recording = self.Recording;
        QueueTask(self, () =>
        {
            if (recording is not null)
            {
                // The samples captured while paused are dropped.
                recording.Pull();
                recording.Paused = false;
            }

            Fire(self, "resume");
        });
        return JsValue.Undefined;
    }

    // §2.3 requestData().
    private static partial JsValue MediaRecorderRequestData(JsRealm realm, MediaRecorder self, JsObject wrapper)
    {
        if (self.State == RecordingState.Inactive)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The MediaRecorder is not recording.");
        }

        var recording = self.Recording;
        QueueTask(self, () =>
        {
            if (recording is not null && ReferenceEquals(self.Recording, recording))
            {
                var (blob, timecode) = TakeBlob(self, recording, last: false);
                FireData(self, blob, timecode);
            }
        });
        return JsValue.Undefined;
    }

    // §2.3 step 15.5 and 15.8: the recorded track ended, or the stream's track set changed.
    private static void QueueEnd(MediaRecorder self, MediaRecording recording, string? error)
    {
        if (self.EndQueued || !ReferenceEquals(self.Recording, recording))
        {
            return;
        }

        self.EndQueued = true;
        QueueTask(self, () =>
        {
            // stop() and start() may have replaced the recording before this task ran.
            if (ReferenceEquals(self.Recording, recording))
            {
                Inactivate(self);
            }

            if (error is not null)
            {
                FireError(self, error, "The MediaStream's tracks changed during the recording.");
            }

            FinishRecording(self, recording);
        });
    }

    // Fires the last dataavailable, then stop.
    private static void FinishRecording(MediaRecorder self, MediaRecording recording)
    {
        var (blob, timecode) = TakeBlob(self, recording, last: true);
        if (ReferenceEquals(self.Recording, recording))
        {
            self.Recording = null;
        }

        FireData(self, blob, timecode);
        Fire(self, "stop");
    }

    private static (WebBlob Blob, double Timecode) TakeBlob(MediaRecorder self, MediaRecording recording, bool last)
    {
        // §3.2: time starts at zero for each recording, even if its last event follows another start().
        var timecode = recording.TakenMilliseconds;
        return (new WebBlob(recording.TakeChunk(last), MediaRecorderFormats.Extend(self.ConstrainedMimeType, recording.DefaultMimeType)), timecode);
    }

    // §2.3 "Inactivate the recorder".
    private static void Inactivate(MediaRecorder self)
    {
        self.MimeType = self.ConstrainedMimeType;
        self.State = RecordingState.Inactive;
    }

    private static void FireData(MediaRecorder self, WebBlob blob, double timecode)
        => self.DispatchEvent(new BlobEvent("dataavailable", default, blob, timecode) { IsTrusted = true });

    private static void Fire(MediaRecorder self, string type) => self.DispatchEvent(new Event(type) { IsTrusted = true });

    // §4.2 "fire an error event": an ErrorEvent whose error is the named DOMException.
    private static void FireError(MediaRecorder self, string name, string message)
    {
        var ev = new ErrorEventHost("error", default)
        {
            Message = message,
            Error = DomExceptionBinding.Make(self.Realm, name, message),
            IsTrusted = true,
        };
        ErrorReporting.TrackErrorEvent(self.Realm, ev);
        self.DispatchEvent(ev);
    }

    // The DOM manipulation task source of the recorder's window.
    private static void QueueTask(MediaRecorder self, Action task) => PopoverBindings.QueueTask(self.Realm, task);

    private static partial Func<BlobEvent> ConstructBlobEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "BlobEvent", "constructor");
        var (type, init) = EventsBindings.Arguments(realm, args, "BlobEvent", "BlobEventInit");
        var eventInit = init.EventInit();
        var data = init.Get("data");
        if (data.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'BlobEvent': required member data is undefined."));
        }

        var blob = IdlInterfaces.Unwrap<WebBlob>(data)
            ?? throw new JsThrow(realm.NewTypeError("Failed to construct 'BlobEvent': data is not of type 'Blob'."));
        var timecodeValue = init.Get("timecode");
        var timecode = timecodeValue.IsUndefined ? 0 : IdlMarshal.ToDouble(realm, timecodeValue);
        return () => new BlobEvent(type, eventInit, blob, timecode);
    }

    private static partial JsValue BlobEventData(JsRealm realm, BlobEvent self, JsObject wrapper)
        => IdlInterfaces.Wrap(realm, self.Data);
}
