// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Media;

/// <summary>Media Source Extensions §4 <c>MediaSourceHandle</c>: a transferable proxy that attaches a
/// <see cref="MediaSource"/> of a dedicated worker to a media element through <c>srcObject</c>.</summary>
public sealed class MediaSourceHandle
{
    internal MediaSourceHandle(MediaSource source) => Source = source;

    internal MediaSource Source { get; }

    /// <summary>[[Detached]]: this object was transferred.</summary>
    internal bool Detached { get; private set; }

    /// <summary>[[has ever been assigned as srcobject]], which blocks a later transfer.</summary>
    internal bool AssignedAsSrcObject { get; private set; }

    /// <summary>Queues a task on the event loop of the element whose <c>srcObject</c> holds this handle.</summary>
    internal Action<Action>? PostToElement { get; private set; }

    /// <summary>§4.1 transfer steps can run.</summary>
    internal bool CanTransfer => !Detached && !AssignedAsSrcObject;

    /// <summary>§4.1 transfer-receiving steps: a new handle to the same source.</summary>
    internal MediaSourceHandle ForReceiver() => new(Source);

    /// <summary>§4.1 transfer steps: this object can no longer attach or transfer.</summary>
    internal void MarkDetached() => Detached = true;

    /// <summary>§10.3 the <c>srcObject</c> setter's synchronous step.</summary>
    /// <param name="postToElement">Queues a task on the element's event loop from any thread.</param>
    internal void AssignAsSrcObject(Action<Action> postToElement)
    {
        AssignedAsSrcObject = true;
        PostToElement = postToElement;
    }
}
