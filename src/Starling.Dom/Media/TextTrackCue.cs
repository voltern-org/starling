// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>HTML §4.8.11.11.5 <c>TextTrackCue</c>: one timed cue of a text track. Times are in seconds.</summary>
public abstract class TextTrackCue : EventTarget
{
    private double _startTime;
    private double _endTime;

    private protected TextTrackCue(double startTime, double endTime)
    {
        _startTime = startTime;
        _endTime = endTime;
    }

    /// <summary>The track whose list of cues holds the cue, or null.</summary>
    public TextTrack? Track { get; internal set; }

    public string CueId { get; set; } = "";

    /// <summary>Setting the time runs "time marches on" for the media element of the cue's track.</summary>
    public double StartTime
    {
        get => _startTime;
        set
        {
            _startTime = value;
            Track?.CueTimesChanged();
        }
    }

    /// <summary>Positive infinity for an unbounded cue. Setting negative infinity or NaN throws a TypeError.</summary>
    public double EndTime
    {
        get => _endTime;
        set
        {
            if (double.IsNaN(value) || double.IsNegativeInfinity(value))
            {
                throw new WebIdlTypeError("Failed to set the 'endTime' property on 'TextTrackCue': The provided value is not a valid end time.");
            }

            _endTime = value;
            Track?.CueTimesChanged();
        }
    }

    public bool PauseOnExit { get; set; }

    /// <summary>The text track cue active flag.</summary>
    internal bool Active { get; set; }

    /// <summary>When the cue was last added to a list of cues. Orders cues with equal times.</summary>
    internal long AddedOrder { get; set; }

    /// <summary>HTML text track cue order within one track: start time, then end time latest first, then the
    /// order in which the cues were added.</summary>
    internal static int CompareInTrack(TextTrackCue x, TextTrackCue y)
    {
        var order = x._startTime.CompareTo(y._startTime);
        if (order != 0)
        {
            return order;
        }

        order = y._endTime.CompareTo(x._endTime);
        return order != 0 ? order : x.AddedOrder.CompareTo(y.AddedOrder);
    }
}

/// <summary>HTML §4.8.11.11.5 <c>TextTrackCueList</c>: a live view of a track's cues, or of its active cues, in
/// text track cue order.</summary>
public sealed class TextTrackCueList
{
    private readonly IReadOnlyList<TextTrackCue> _cues;
    private readonly bool _activeOnly;

    internal TextTrackCueList(IReadOnlyList<TextTrackCue> cues, bool activeOnly)
    {
        _cues = cues;
        _activeOnly = activeOnly;
    }

    public int Length
    {
        get
        {
            if (!_activeOnly)
            {
                return _cues.Count;
            }

            var count = 0;
            foreach (var cue in _cues)
            {
                if (cue.Active)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>The cue at <paramref name="index"/>, or null past the end.</summary>
    public TextTrackCue? Item(int index)
    {
        if (index < 0)
        {
            return null;
        }

        foreach (var cue in _cues)
        {
            if (!_activeOnly || cue.Active)
            {
                if (index == 0)
                {
                    return cue;
                }

                index--;
            }
        }

        return null;
    }

    /// <summary>The first cue whose identifier is <paramref name="cueId"/>, or null. The empty string matches
    /// no cue.</summary>
    public TextTrackCue? GetCueById(string cueId)
    {
        if (cueId.Length == 0)
        {
            return null;
        }

        foreach (var cue in _cues)
        {
            if ((!_activeOnly || cue.Active) && cue.CueId == cueId)
            {
                return cue;
            }
        }

        return null;
    }
}
