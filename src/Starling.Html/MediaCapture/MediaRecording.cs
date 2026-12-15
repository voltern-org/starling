// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.MediaCapture;

/// <summary>
/// MediaStream Recording: the data a <c>MediaRecorder</c> gathers from the tracks of a stream, as one file in
/// chunks. Every member runs on the page's script thread.
/// </summary>
public abstract class MediaRecording
{
    private protected MediaRecording()
    {
    }

    /// <summary>The MIME type of the data, with its codecs, for a page that named no codec.</summary>
    public abstract string DefaultMimeType { get; }

    /// <summary>While true, the recording drops the media it receives, so the file has no gap to fill.</summary>
    public abstract bool Paused { get; set; }

    /// <summary>The media time of the data not yet taken, in milliseconds.</summary>
    public abstract double ChunkMilliseconds { get; }

    /// <summary>The media time of the data already taken, in milliseconds, which places the next chunk on the
    /// recording's timeline.</summary>
    public abstract double TakenMilliseconds { get; }

    /// <summary>Runs after the recording adds media, also inside <see cref="TakeChunk"/>. A handler must not take
    /// data synchronously, or the data the caller takes is empty.</summary>
    public event Action? Gathered;

    /// <summary>Runs once when a track joins or leaves the stream. The recording then gathers nothing.</summary>
    public event Action? TrackSetChanged;

    /// <summary>Runs once when a recorded track ends. The recording then gathers nothing.</summary>
    public event Action? TrackEnded;

    /// <summary>Reads the media the tracks captured since the last read.</summary>
    public abstract void Pull();

    /// <summary>Returns the data gathered since the last call and starts a new chunk. The chunks of a recording
    /// join into one file. When the first chunk is also the <paramref name="last"/> one, its header sizes are
    /// exact.</summary>
    public abstract byte[] TakeChunk(bool last);

    /// <summary>Stops gathering after a last read. Taking data still works.</summary>
    public abstract void Stop();

    private protected void OnGathered() => Gathered?.Invoke();

    private protected void OnTrackSetChanged() => TrackSetChanged?.Invoke();

    private protected void OnTrackEnded() => TrackEnded?.Invoke();
}
