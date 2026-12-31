// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Css.WebAnimations;

/// <summary>Web Animations 1 <c>AnimationPlayState</c>.</summary>
public enum AnimationPlayState { Idle, Running, Paused, Finished }

/// <summary>Web Animations 1 <c>AnimationReplaceState</c>.</summary>
public enum AnimationReplaceState { Active, Removed, Persisted }

/// <summary>
/// An animation (Web Animations 1 §4.4): plays an effect against a timeline.
/// This class implements the timing model: the hold time, pending play and
/// pause tasks that complete on the next frame, auto-rewind, the finished
/// state and its notification. Times are milliseconds.
/// </summary>
/// <remarks>Members run on the page's script thread. Script-facing members
/// are virtual so CSS animations and transitions can record that script took
/// control of them.</remarks>
public class WebAnimation
{
    private enum PendingTask { None, Play, Pause }

    private AnimationEffect? _effect;
    private WebTimeline? _timeline;
    private double? _startTime;
    private double? _holdTime;
    private double? _previousCurrentTime;
    private double? _pendingPlaybackRate;
    private PendingTask _pendingTask;
    private int _finishNotification;
    private bool _finishNotificationQueued;

    public WebAnimation(DocumentAnimations home, AnimationEffect? effect, WebTimeline? timeline)
    {
        ArgumentNullException.ThrowIfNull(home);
        Home = home;
        Sequence = home.NextSequence();
        Ready = new AnimationPromise(this, AnimationPromiseState.Fulfilled);
        Finished = new AnimationPromise(this, AnimationPromiseState.Pending);
        SetTimeline(timeline);
        SetEffect(effect);
    }

    /// <summary>The document state that tracks this animation, queues its
    /// microtasks and samples its effect.</summary>
    public DocumentAnimations Home { get; }

    /// <summary>Position in the global animation list (Web Animations 1 §5.4.2).</summary>
    public long Sequence { get; private protected set; }

    public string Id { get; set; } = string.Empty;

    public double PlaybackRate { get; private set; } = 1;

    public AnimationReplaceState ReplaceState { get; private set; } = AnimationReplaceState.Active;

    /// <summary>The current ready promise (Web Animations 1 §4.4.13).</summary>
    public AnimationPromise Ready { get; private set; }

    /// <summary>The current finished promise (Web Animations 1 §4.4.14).</summary>
    public AnimationPromise Finished { get; private set; }

    /// <summary>True while a play or pause task waits for the next frame.</summary>
    public bool Pending => _pendingTask != PendingTask.None;

    public double? StartTime => _startTime;

    public AnimationEffect? Effect => _effect;

    public WebTimeline? Timeline => _timeline;

    /// <summary>The playback rate that applies once pending tasks complete.</summary>
    public double EffectivePlaybackRate => _pendingPlaybackRate ?? PlaybackRate;

    /// <summary>The associated effect end (Web Animations 1 §4.5.4).</summary>
    public double EffectEnd => _effect?.Timing.EndTime ?? 0;

    /// <summary>Web Animations 1 §4.4.4 current time; null when unresolved.</summary>
    public double? CurrentTime => _holdTime ?? TimelineCurrentTime();

    /// <summary>Web Animations 2 <c>overallProgress</c>: the current time as a
    /// fraction of the effect end, clamped to [0, 1]. Null without an effect
    /// or a resolved current time.</summary>
    public double? OverallProgress
    {
        get
        {
            if (_effect is null || CurrentTime is not { } current)
            {
                return null;
            }

            var end = EffectEnd;
            if (end == 0)
            {
                return current < 0 ? 0 : 1;
            }

            return Math.Clamp(current / end, 0, 1);
        }
    }

    private double? TimelineCurrentTime() =>
        _timeline?.CurrentTime is { } time && _startTime is { } start ? (time - start) * PlaybackRate : null;

    /// <summary>Web Animations 1 §4.4.17 play state.</summary>
    public AnimationPlayState PlayState
    {
        get
        {
            var current = CurrentTime;
            if (current is null && _startTime is null && _pendingTask == PendingTask.None)
            {
                return AnimationPlayState.Idle;
            }

            if (_pendingTask == PendingTask.Pause || (_startTime is null && _pendingTask != PendingTask.Play))
            {
                return AnimationPlayState.Paused;
            }

            var rate = EffectivePlaybackRate;
            if (current is { } time && ((rate > 0 && time >= EffectEnd) || (rate < 0 && time <= 0)))
            {
                return AnimationPlayState.Finished;
            }

            return AnimationPlayState.Running;
        }
    }

    /// <summary>Web Animations 1 §4.4.1 "set the timeline of an animation".</summary>
    public virtual void SetTimeline(WebTimeline? timeline)
    {
        if (ReferenceEquals(timeline, _timeline))
        {
            return;
        }

        _timeline = timeline;
        if (_startTime is not null)
        {
            _holdTime = null;
        }

        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Web Animations 1 §4.4.2 "set the associated effect of an animation".</summary>
    public virtual void SetEffect(AnimationEffect? effect)
    {
        if (ReferenceEquals(effect, _effect))
        {
            return;
        }

        if (effect?.Animation is { } previous)
        {
            previous.SetEffect(null);
        }

        if (_effect is not null)
        {
            _effect.Animation = null;
        }

        _effect = effect;
        if (effect is not null)
        {
            effect.Animation = this;
        }

        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Web Animations 1 §4.4.4 "set the current time". Returns false
    /// without a change when <paramref name="seekTime"/> is null and the
    /// current time is resolved; script reports that as a <c>TypeError</c>.</summary>
    public virtual bool TrySetCurrentTime(double? seekTime)
    {
        if (!SilentlySetCurrentTime(seekTime))
        {
            return false;
        }

        if (_pendingTask == PendingTask.Pause)
        {
            _holdTime = seekTime;
            ApplyPendingPlaybackRate();
            _startTime = null;
            _pendingTask = PendingTask.None;
            Ready.Resolve();
        }

        UpdateFinishedState(didSeek: true, synchronouslyNotify: false);
        Changed();
        return true;
    }

    /// <summary>Web Animations 1 §4.4.5 "set the start time".</summary>
    public virtual void SetStartTime(double? startTime)
    {
        var timelineTime = _timeline?.CurrentTime;
        if (timelineTime is null && startTime is not null)
        {
            _holdTime = null;
        }

        var previousCurrentTime = CurrentTime;
        ApplyPendingPlaybackRate();
        _startTime = startTime;
        if (startTime is not null)
        {
            if (PlaybackRate != 0)
            {
                _holdTime = null;
            }
        }
        else
        {
            _holdTime = previousCurrentTime;
        }

        if (_pendingTask != PendingTask.None)
        {
            _pendingTask = PendingTask.None;
            Ready.Resolve();
        }

        UpdateFinishedState(didSeek: true, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Web Animations 1 §4.4.16 "set the playback rate".</summary>
    public virtual void SetPlaybackRate(double rate)
    {
        _pendingPlaybackRate = null;
        var previousTime = CurrentTime;
        PlaybackRate = rate;
        if (previousTime is not null)
        {
            TrySetCurrentTime(previousTime);
        }

        Changed();
    }

    /// <summary><c>play()</c>: Web Animations 1 §4.4.8 with auto-rewind.</summary>
    /// <exception cref="DomException">InvalidStateError when the animation
    /// would rewind to an infinite effect end.</exception>
    public virtual void Play() => PlayCore(autoRewind: true);

    /// <summary><c>pause()</c>: Web Animations 1 §4.4.10.</summary>
    /// <exception cref="DomException">InvalidStateError when the current time
    /// is unresolved, the rate is negative and the effect end is infinite.</exception>
    public virtual void Pause() => PauseCore();

    /// <summary><c>finish()</c>: Web Animations 1 §4.4.15.</summary>
    /// <exception cref="DomException">InvalidStateError for a zero rate, or a
    /// positive rate with an infinite effect end.</exception>
    public virtual void Finish()
    {
        var rate = EffectivePlaybackRate;
        if (rate == 0 || (rate > 0 && double.IsPositiveInfinity(EffectEnd)))
        {
            throw DomException.Create("InvalidStateError",
                rate == 0 ? "Cannot finish an animation with a playback rate of zero." : "Cannot finish an animation with an infinite effect end.");
        }

        ApplyPendingPlaybackRate();
        var limit = PlaybackRate > 0 ? EffectEnd : 0;
        SilentlySetCurrentTime(limit);
        if (_startTime is null && _timeline?.CurrentTime is { } timelineTime)
        {
            _startTime = timelineTime - limit / PlaybackRate;
        }

        if (_pendingTask == PendingTask.Pause && _startTime is not null)
        {
            _holdTime = null;
            _pendingTask = PendingTask.None;
            Ready.Resolve();
        }

        if (_pendingTask == PendingTask.Play && _startTime is not null)
        {
            _pendingTask = PendingTask.None;
            Ready.Resolve();
        }

        UpdateFinishedState(didSeek: true, synchronouslyNotify: true);
        Changed();
    }

    /// <summary><c>cancel()</c>: Web Animations 1 §4.4.11.</summary>
    public virtual void Cancel()
    {
        if (PlayState != AnimationPlayState.Idle)
        {
            ResetPendingTasks();
            Finished.Reject();
            Finished = new AnimationPromise(this, AnimationPromiseState.Pending);
            var timelineTime = _timeline?.CurrentTime;
            QueuePlaybackEvent("cancel", currentTime: null, timelineTime,
                timelineTime is { } time ? _timeline!.ToOriginRelative(time) : null);
        }

        _holdTime = null;
        _startTime = null;
        Changed();
    }

    /// <summary><c>reverse()</c>: Web Animations 1 §4.4.18.</summary>
    /// <exception cref="DomException">InvalidStateError without an active
    /// timeline, or when the animation would rewind to an infinite effect end.</exception>
    public virtual void Reverse()
    {
        if (_timeline is not { IsActive: true })
        {
            throw DomException.Create("InvalidStateError", "Cannot reverse an animation with no active timeline.");
        }

        var original = _pendingPlaybackRate;
        _pendingPlaybackRate = -EffectivePlaybackRate;
        try
        {
            PlayCore(autoRewind: true);
        }
        catch (DomException)
        {
            _pendingPlaybackRate = original;
            throw;
        }
    }

    /// <summary><c>updatePlaybackRate()</c>: Web Animations 1 §4.4.16.2.</summary>
    public virtual void UpdatePlaybackRate(double rate)
    {
        var previousPlayState = PlayState;
        _pendingPlaybackRate = rate;
        if (_pendingTask != PendingTask.None)
        {
            Changed();
            return;
        }

        switch (previousPlayState)
        {
            case AnimationPlayState.Idle:
            case AnimationPlayState.Paused:
                ApplyPendingPlaybackRate();
                break;
            case AnimationPlayState.Finished:
                var timelineTime = _timeline?.CurrentTime;
                var unconstrained = TimelineCurrentTime();
                if (timelineTime is { } tt)
                {
                    _startTime = rate == 0 || unconstrained is not { } current ? tt : tt - current / rate;
                }

                ApplyPendingPlaybackRate();
                UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
                break;
            default:
                PlayCore(autoRewind: false);
                break;
        }

        Changed();
    }

    /// <summary><c>persist()</c>: keeps a replaced animation in effect.</summary>
    public void Persist()
    {
        ReplaceState = AnimationReplaceState.Persisted;
        Changed();
    }

    internal void MarkRemoved()
    {
        ReplaceState = AnimationReplaceState.Removed;
        QueuePlaybackEvent("remove", CurrentTime, _timeline?.CurrentTime,
            _timeline?.CurrentTime is { } time ? _timeline.ToOriginRelative(time) : null);
        Changed();
    }

    /// <summary>Web Animations 1 §4.4.8 "play an animation".</summary>
    private protected void PlayCore(bool autoRewind)
    {
        var abortedPause = _pendingTask == PendingTask.Pause;
        var hasPendingReadyPromise = false;
        double? seekTime = null;
        var current = CurrentTime;
        var rate = EffectivePlaybackRate;
        var end = EffectEnd;
        if (autoRewind)
        {
            if (rate >= 0 && (current is null || current < 0 || current >= end))
            {
                seekTime = 0;
            }
            else if (rate < 0 && (current is null || current <= 0 || current > end))
            {
                if (double.IsPositiveInfinity(end))
                {
                    throw DomException.Create("InvalidStateError", "Cannot play a reversed animation with an infinite effect end.");
                }

                seekTime = end;
            }
        }

        if (seekTime is null && _startTime is null && current is null)
        {
            seekTime = 0;
        }

        if (seekTime is not null)
        {
            _holdTime = seekTime;
        }

        if (_holdTime is not null)
        {
            _startTime = null;
        }

        if (_pendingTask != PendingTask.None)
        {
            _pendingTask = PendingTask.None;
            hasPendingReadyPromise = true;
        }

        if (_holdTime is null && seekTime is null && !abortedPause && _pendingPlaybackRate is null)
        {
            Changed();
            return;
        }

        if (!hasPendingReadyPromise)
        {
            Ready = new AnimationPromise(this, AnimationPromiseState.Pending);
        }

        _pendingTask = PendingTask.Play;
        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Web Animations 1 §4.4.10 "pause an animation".</summary>
    private protected void PauseCore()
    {
        if (_pendingTask == PendingTask.Pause || PlayState == AnimationPlayState.Paused)
        {
            return;
        }

        if (CurrentTime is null)
        {
            if (PlaybackRate >= 0)
            {
                _holdTime = 0;
            }
            else if (double.IsPositiveInfinity(EffectEnd))
            {
                throw DomException.Create("InvalidStateError", "Cannot pause a reversed animation with an infinite effect end.");
            }
            else
            {
                _holdTime = EffectEnd;
            }
        }

        var hasPendingReadyPromise = false;
        if (_pendingTask == PendingTask.Play)
        {
            _pendingTask = PendingTask.None;
            hasPendingReadyPromise = true;
        }

        if (!hasPendingReadyPromise)
        {
            Ready = new AnimationPromise(this, AnimationPromiseState.Pending);
        }

        _pendingTask = PendingTask.Pause;
        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Completes a pending play or pause task at the timeline's
    /// current time, as the next frame would. False when the timeline is
    /// missing or inactive, so the task keeps waiting.</summary>
    internal bool TryCompletePendingTask()
    {
        if (_pendingTask == PendingTask.None || _timeline?.CurrentTime is not { } readyTime)
        {
            return false;
        }

        if (_pendingTask == PendingTask.Play)
        {
            if (_holdTime is { } hold)
            {
                ApplyPendingPlaybackRate();
                _startTime = PlaybackRate == 0 ? readyTime : readyTime - hold / PlaybackRate;
                if (PlaybackRate != 0)
                {
                    _holdTime = null;
                }
            }
            else if (_startTime is { } start && _pendingPlaybackRate is not null)
            {
                var currentTimeToMatch = (readyTime - start) * PlaybackRate;
                ApplyPendingPlaybackRate();
                if (PlaybackRate == 0)
                {
                    _holdTime = currentTimeToMatch;
                    _startTime = readyTime;
                }
                else
                {
                    _startTime = readyTime - currentTimeToMatch / PlaybackRate;
                }
            }
        }
        else
        {
            if (_startTime is { } start && _holdTime is null)
            {
                _holdTime = (readyTime - start) * PlaybackRate;
            }

            ApplyPendingPlaybackRate();
            _startTime = null;
        }

        _pendingTask = PendingTask.None;
        Ready.Resolve();
        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
        return true;
    }

    /// <summary>Re-evaluates the finished state as the timeline advances.</summary>
    internal void Tick() => UpdateFinishedState(didSeek: false, synchronouslyNotify: false);

    /// <summary>Called when the effect's timing, target or keyframes change.</summary>
    internal void OnEffectChanged()
    {
        UpdateFinishedState(didSeek: false, synchronouslyNotify: false);
        Changed();
    }

    /// <summary>Records a state change: the document re-indexes the
    /// animation and the host repaints.</summary>
    private protected void Changed() => Home.OnAnimationChanged(this);

    private bool SilentlySetCurrentTime(double? seekTime)
    {
        if (seekTime is not { } seek)
        {
            return CurrentTime is null;
        }

        var timelineTime = _timeline?.CurrentTime;
        if (_holdTime is not null || _startTime is null || timelineTime is null || PlaybackRate == 0)
        {
            _holdTime = seek;
        }
        else
        {
            _startTime = timelineTime.Value - seek / PlaybackRate;
        }

        if (timelineTime is null)
        {
            _startTime = null;
        }

        _previousCurrentTime = null;
        return true;
    }

    private void ApplyPendingPlaybackRate()
    {
        if (_pendingPlaybackRate is { } rate)
        {
            PlaybackRate = rate;
            _pendingPlaybackRate = null;
        }
    }

    private void ResetPendingTasks()
    {
        if (_pendingTask == PendingTask.None)
        {
            return;
        }

        _pendingTask = PendingTask.None;
        ApplyPendingPlaybackRate();
        Ready.Reject();
        Ready = new AnimationPromise(this, AnimationPromiseState.Fulfilled);
    }

    private void UpdateFinishedState(bool didSeek, bool synchronouslyNotify)
    {
        var unconstrained = didSeek ? CurrentTime : TimelineCurrentTime();
        if (unconstrained is { } time && _startTime is not null && _pendingTask == PendingTask.None)
        {
            var end = EffectEnd;
            if (PlaybackRate > 0 && time >= end)
            {
                _holdTime = didSeek ? time : _previousCurrentTime is { } previous ? Math.Max(previous, end) : end;
            }
            else if (PlaybackRate < 0 && time <= 0)
            {
                _holdTime = didSeek ? time : _previousCurrentTime is { } previous ? Math.Min(previous, 0) : 0;
            }
            else if (PlaybackRate != 0 && _timeline?.CurrentTime is { } timelineTime)
            {
                if (didSeek && _holdTime is { } hold)
                {
                    _startTime = timelineTime - hold / PlaybackRate;
                }

                _holdTime = null;
            }
        }

        _previousCurrentTime = CurrentTime;
        var finished = PlayState == AnimationPlayState.Finished;
        if (finished && Finished.State == AnimationPromiseState.Pending)
        {
            if (synchronouslyNotify)
            {
                _finishNotification++;
                _finishNotificationQueued = false;
                RunFinishNotificationSteps(synchronous: true);
            }
            else if (!_finishNotificationQueued)
            {
                _finishNotificationQueued = true;
                var token = _finishNotification;
                Home.QueueMicrotask(() =>
                {
                    if (token == _finishNotification)
                    {
                        _finishNotificationQueued = false;
                        RunFinishNotificationSteps();
                    }
                });
            }
        }

        if (!finished && Finished.State == AnimationPromiseState.Fulfilled)
        {
            Finished = new AnimationPromise(this, AnimationPromiseState.Pending);
        }
    }

    private void RunFinishNotificationSteps(bool synchronous = false)
    {
        if (PlayState != AnimationPlayState.Finished)
        {
            return;
        }

        Finished.Resolve();
        double? scheduled = null;
        if (PlaybackRate != 0 && _startTime is { } start && double.IsFinite(EffectEnd) && _timeline is { } timeline)
        {
            // finish() just sought the positive-rate effect to its end. Adding
            // the duration back to the adjusted start can lose fractional
            // milliseconds and put a subsequent cancel() before this event.
            var endTime = synchronous && PlaybackRate > 0 && timeline.CurrentTime is { } now
                ? now : EffectEnd / PlaybackRate + start;
            scheduled = timeline.ToOriginRelative(endTime);
        }

        QueuePlaybackEvent("finish", CurrentTime, _timeline?.CurrentTime, scheduled);
        Changed();
    }

    private void QueuePlaybackEvent(string type, double? currentTime, double? timelineTime, double? scheduledTime)
    {
        var record = new AnimationPlaybackEventRecord(this, type, currentTime, timelineTime, scheduledTime);
        if (_timeline?.Document is { } document)
        {
            document.QueuePlaybackEvent(record);
        }
        else
        {
            Home.QueueTask(() => Home.DispatchPlaybackEvent(record));
        }
    }
}
