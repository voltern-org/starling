// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;

namespace Starling.Dom.Media;

/// <summary>
/// A media element that plays audible audio, as of the last frame: what an audio output mixes. Immutable, so an
/// audio thread may read it while the page thread runs.
/// </summary>
/// <param name="Element">The media element. Identifies the voice across frames.</param>
/// <param name="Spans">The resource's decoded audio by media time.</param>
/// <param name="Position">The playback position in seconds at the last frame.</param>
/// <param name="Rate">The playback rate. Positive.</param>
/// <param name="Volume">The output amplitude from 0 to 1, after <c>volume</c> and <c>muted</c>. Positive.</param>
public sealed record AudioVoice(Element Element, IReadOnlyList<AudioSpan> Spans, double Position, double Rate, double Volume);

/// <summary>One uninterrupted enabled interval of a captured track. A mixer that missed a disabled
/// interval must start a new cursor even if the device is unchanged.</summary>
public sealed class StreamAudioInput(AudioCaptureSource source)
{
    public AudioCaptureSource Source { get; } = source;
}

/// <summary>
/// A media element that plays the live audio of its <c>srcObject</c> stream, as of the last frame. Immutable, so an
/// audio thread may read it while the page thread runs.
/// </summary>
/// <param name="Element">The media element. Identifies the voice across frames.</param>
/// <param name="Inputs">One input per live, enabled audio track.</param>
/// <param name="Volume">The output amplitude from 0 to 1, after <c>volume</c> and <c>muted</c>. Positive.</param>
public sealed record StreamAudioVoice(Element Element, IReadOnlyList<StreamAudioInput> Inputs, double Volume);
