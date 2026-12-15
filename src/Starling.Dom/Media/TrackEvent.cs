// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.15 <c>TrackEvent</c>: <c>addtrack</c> and <c>removetrack</c> at a track list.
/// <see cref="Track"/> is the track the event concerns, or null.</summary>
public sealed class TrackEvent(string type, EventInit init, AudioTrack? track) : Event(type, init)
{
    public AudioTrack? Track { get; } = track;
}
