// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.15 <c>TrackEvent</c>: <c>addtrack</c> and <c>removetrack</c> at a track list.
/// <see cref="Track"/> is the <see cref="VideoTrack"/>, <see cref="AudioTrack"/> or <see cref="TextTrack"/> the event concerns, or null.</summary>
public sealed class TrackEvent : Event
{
    public TrackEvent(string type, EventInit init, AudioTrack? track) : base(type, init) => Track = track;

    public TrackEvent(string type, EventInit init, VideoTrack? track) : base(type, init) => Track = track;

    public TrackEvent(string type, EventInit init, TextTrack? track) : base(type, init) => Track = track;

    public object? Track { get; }
}
