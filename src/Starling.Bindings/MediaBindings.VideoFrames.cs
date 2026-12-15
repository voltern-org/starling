// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>WICG <c>HTMLVideoElement.requestVideoFrameCallback()</c>: callbacks that run in the rendering steps of the
/// frame that presents a new video frame, before the animation frame callbacks.</summary>
internal static partial class MediaBindings
{
    private static readonly ConditionalWeakTable<Document, DocumentCallbacks> VideoFrameCallbacks = [];

    private static partial JsValue HTMLVideoElementRequestVideoFrameCallback(JsRealm realm, Element self, JsValue[] args)
    {
        var callback = args[0];
        if (!AbstractOperations.IsCallable(callback))
        {
            throw new JsThrow(realm.NewTypeError(
                "Failed to execute 'requestVideoFrameCallback' on 'HTMLVideoElement': The callback provided as parameter 1 is not a function."));
        }

        // The identifier counts per document, so a handle names one callback of the document.
        var document = self.OwnerDocument ?? throw new InvalidOperationException("An element always has a node document.");
        var callbacks = VideoFrameCallbacks.GetValue(document, static _ => new DocumentCallbacks());
        var handle = ++callbacks.LastHandle;
        if (!callbacks.Pending.TryGetValue(self, out var list))
        {
            list = [];
            callbacks.Pending.Add(self, list);
        }

        list.Add(new VideoFrameCallback(handle, callback));
        return JsValue.Number(handle);
    }

    private static partial JsValue HTMLVideoElementCancelVideoFrameCallback(JsRealm realm, Element self, JsObject wrapper, int @handle)
    {
        if (self.OwnerDocument is { } document && VideoFrameCallbacks.TryGetValue(document, out var callbacks)
            && callbacks.Pending.TryGetValue(self, out var list))
        {
            foreach (var entry in list)
            {
                if (entry.Handle == unchecked((uint)@handle))
                {
                    entry.Canceled = true;
                }
            }
        }

        return JsValue.Undefined;
    }

    /// <summary>WICG <c>requestVideoFrameCallback</c> §4.2 "run the video frame request callbacks" for each video
    /// element of <paramref name="document"/> that presented a new frame in this rendering step.</summary>
    internal static void RunVideoFrameCallbacks(JsRuntime runtime, Document document, double now)
    {
        HtmlVideoFrames.PresentFrames(document, now);
        if (!VideoFrameCallbacks.TryGetValue(document, out var callbacks) || callbacks.Pending.Count == 0)
        {
            return;
        }

        foreach (var (video, list) in callbacks.Pending.ToArray())
        {
            if (list.Count == 0 || HtmlVideoFrames.LastPresentation(video) is not { } presented
                || (callbacks.LastPresented.TryGetValue(video, out var last) && presented.PresentedFrames == last.Value))
            {
                continue;
            }

            callbacks.LastPresented.AddOrUpdate(video, new StrongBox<uint>(presented.PresentedFrames));
            callbacks.Pending.Remove(video);
            var realm = runtime.Realm;
            var metadata = Metadata(realm, presented);
            foreach (var entry in list)
            {
                if (!entry.Canceled)
                {
                    Invoke(runtime, entry.Callback, now, metadata);
                }
            }
        }
    }

    private static JsValue Metadata(JsRealm realm, VideoFramePresentation presented)
    {
        var metadata = new JsObject(realm.ObjectPrototype);
        metadata.Set("presentationTime", JsValue.Number(presented.PresentationTimeMs));

        // Starling has no compositor of its own, so the frame shows with this rendering step's paint.
        metadata.Set("expectedDisplayTime", JsValue.Number(presented.PresentationTimeMs));
        metadata.Set("width", JsValue.Number(presented.Width));
        metadata.Set("height", JsValue.Number(presented.Height));
        metadata.Set("mediaTime", JsValue.Number(presented.MediaTime));
        metadata.Set("presentedFrames", JsValue.Number(presented.PresentedFrames));
        return JsValue.Object(metadata);
    }

    private static void Invoke(JsRuntime runtime, JsValue callback, double now, JsValue metadata)
    {
        var realm = runtime.Realm;
        runtime.WithActiveVm(() =>
        {
            try
            {
                AbstractOperations.Call(realm.ActiveVm, callback, JsValue.Undefined, [JsValue.Number(now), metadata]);
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                ErrorReporting.ReportCallbackException(realm, ex, "Uncaught (in video frame callback)");
            }
        });
    }

    private sealed class VideoFrameCallback(uint handle, JsValue callback)
    {
        public uint Handle => handle;

        public JsValue Callback => callback;

        public bool Canceled { get; set; }
    }

    private sealed class DocumentCallbacks
    {
        public uint LastHandle { get; set; }

        // Elements stay alive while a callback waits, as an animation frame callback keeps its closure.
        public Dictionary<Element, List<VideoFrameCallback>> Pending { get; } = new(ReferenceEqualityComparer.Instance);

        // WICG "last presented frame identifier" of each element that ran callbacks.
        public ConditionalWeakTable<Element, StrongBox<uint>> LastPresented { get; } = [];
    }
}
