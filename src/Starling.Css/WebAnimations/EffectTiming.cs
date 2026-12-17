// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Animations;

namespace Starling.Css.WebAnimations;

/// <summary>Web Animations 1 <c>FillMode</c>.</summary>
public enum FillMode { None, Forwards, Backwards, Both, Auto }

/// <summary>Web Animations 1 <c>PlaybackDirection</c>.</summary>
public enum PlaybackDirection { Normal, Reverse, Alternate, AlternateReverse }

/// <summary>Web Animations 1 §4.6.1 animation effect phases.</summary>
public enum AnimationEffectPhase { Idle, Before, Active, After }

/// <summary>An iteration duration: <c>auto</c> or a number of milliseconds.</summary>
public abstract record IterationDuration
{
    private IterationDuration()
    {
    }

    /// <summary><c>auto</c>, which a keyframe effect resolves to zero.</summary>
    public sealed record Auto : IterationDuration
    {
        public static Auto Value { get; } = new();
    }

    /// <summary>A duration in milliseconds. Positive infinity is allowed.</summary>
    public sealed record Milliseconds(double Value) : IterationDuration;
}

/// <summary>The timing properties of an animation effect (Web Animations 1
/// §4.5 and the <c>EffectTiming</c> dictionary). Times are milliseconds.
/// Build one with <see cref="Default"/> and <see cref="With"/>, which
/// validates every change.</summary>
public sealed record EffectTiming
{
    private EffectTiming()
    {
    }

    public static EffectTiming Default { get; } = new();

    public double Delay { get; private init; }

    public double EndDelay { get; private init; }

    public FillMode Fill { get; private init; } = FillMode.Auto;

    public double IterationStart { get; private init; }

    /// <summary>The iteration count; may be positive infinity.</summary>
    public double Iterations { get; private init; } = 1;

    public IterationDuration Duration { get; private init; } = IterationDuration.Auto.Value;

    public PlaybackDirection Direction { get; private init; } = PlaybackDirection.Normal;

    public Easing Easing { get; private init; } = Easing.Linear;

    /// <summary>The iteration duration in milliseconds, with <c>auto</c> as zero.</summary>
    public double IterationDurationMs => Duration is IterationDuration.Milliseconds ms ? ms.Value : 0;

    /// <summary>Web Animations 1 §4.6.3 active duration.</summary>
    public double ActiveDuration
    {
        get
        {
            var duration = IterationDurationMs;
            return duration == 0 || Iterations == 0 ? 0 : duration * Iterations;
        }
    }

    /// <summary>Web Animations 1 §4.6.4 end time.</summary>
    public double EndTime => Math.Max(Delay + ActiveDuration + EndDelay, 0);

    /// <summary>The fill mode that applies: <c>auto</c> means <c>none</c>
    /// for keyframe effects (Web Animations 1 §4.6.6).</summary>
    public FillMode ResolvedFill => Fill == FillMode.Auto ? FillMode.None : Fill;

    /// <summary>Applies the members that <paramref name="update"/> sets
    /// (Web Animations 1 §4.5.1 "update the timing properties"). Returns an
    /// error message instead when a value is out of range; script reports it
    /// as a <c>TypeError</c>.</summary>
    public EffectTiming With(OptionalEffectTiming update, out string? error)
    {
        ArgumentNullException.ThrowIfNull(update);
        error = Validate(update);
        if (error is not null)
        {
            return this;
        }

        return this with
        {
            Delay = update.Delay ?? Delay,
            EndDelay = update.EndDelay ?? EndDelay,
            Fill = update.Fill ?? Fill,
            IterationStart = update.IterationStart ?? IterationStart,
            Iterations = update.Iterations ?? Iterations,
            Duration = update.Duration ?? Duration,
            Direction = update.Direction ?? Direction,
            Easing = update.Easing ?? Easing,
        };
    }

    private static string? Validate(OptionalEffectTiming update)
    {
        if (update.Delay is { } delay && !double.IsFinite(delay))
        {
            return "delay must be a finite number.";
        }

        if (update.EndDelay is { } endDelay && !double.IsFinite(endDelay))
        {
            return "endDelay must be a finite number.";
        }

        if (update.IterationStart is { } start && (!double.IsFinite(start) || start < 0))
        {
            return "iterationStart must be a finite, non-negative number.";
        }

        if (update.Iterations is { } iterations && (double.IsNaN(iterations) || iterations < 0))
        {
            return "iterations must be a non-negative number.";
        }

        if (update.Duration is IterationDuration.Milliseconds { Value: var duration } && (double.IsNaN(duration) || duration < 0))
        {
            return "duration must be a non-negative number or \"auto\".";
        }

        return null;
    }

    /// <summary>Web Animations 1 §4.6 timing calculations at
    /// <paramref name="localTime"/>, for an animation whose playback rate is
    /// <paramref name="playbackRate"/>.</summary>
    public ComputedEffectTiming Compute(double? localTime, double playbackRate)
    {
        var activeDuration = ActiveDuration;
        var endTime = EndTime;
        var phase = Phase(localTime, playbackRate, activeDuration, endTime);
        var activeTime = ActiveTime(localTime, phase, activeDuration);
        double? overall = null;
        double? simple = null;
        double? currentIteration = null;
        double? progress = null;
        if (activeTime is { } active)
        {
            var duration = IterationDurationMs;
            var overallProgress = duration == 0
                ? (phase == AnimationEffectPhase.Before ? 0 : Iterations)
                : active / duration;
            overallProgress += IterationStart;
            overall = overallProgress;

            var simpleProgress = double.IsInfinity(overallProgress) ? IterationStart % 1 : overallProgress % 1;
            if (simpleProgress == 0 && phase is AnimationEffectPhase.Active or AnimationEffectPhase.After
                && active == activeDuration && Iterations != 0)
            {
                simpleProgress = 1;
            }

            simple = simpleProgress;
            currentIteration = phase == AnimationEffectPhase.After && double.IsPositiveInfinity(Iterations)
                ? double.PositiveInfinity
                : simpleProgress == 1 ? Math.Floor(overallProgress) - 1 : Math.Floor(overallProgress);

            var forwards = IsForwards(currentIteration.Value);
            var directed = forwards ? simpleProgress : 1 - simpleProgress;
            var before = phase == (forwards ? AnimationEffectPhase.Before : AnimationEffectPhase.After);
            progress = Easing.Function is StepsTimingFunction steps
                ? steps.Evaluate(directed, before)
                : Easing.Evaluate(directed);
        }

        return new ComputedEffectTiming(this, localTime, phase, activeTime, overall, simple, currentIteration, progress);
    }

    private bool IsForwards(double currentIteration)
    {
        if (Direction == PlaybackDirection.Normal)
        {
            return true;
        }

        if (Direction == PlaybackDirection.Reverse)
        {
            return false;
        }

        var d = currentIteration;
        if (Direction == PlaybackDirection.AlternateReverse)
        {
            d += 1;
        }

        return double.IsInfinity(d) || d % 2 == 0;
    }

    private AnimationEffectPhase Phase(double? localTime, double playbackRate, double activeDuration, double endTime)
    {
        if (localTime is not { } local)
        {
            return AnimationEffectPhase.Idle;
        }

        var backwards = playbackRate < 0;
        var beforeActive = Math.Max(Math.Min(Delay, endTime), 0);
        var activeAfter = Math.Max(Math.Min(Delay + activeDuration, endTime), 0);
        if (local < beforeActive || (backwards && local == beforeActive))
        {
            return AnimationEffectPhase.Before;
        }

        if (local > activeAfter || (!backwards && local == activeAfter))
        {
            return AnimationEffectPhase.After;
        }

        return AnimationEffectPhase.Active;
    }

    private double? ActiveTime(double? localTime, AnimationEffectPhase phase, double activeDuration)
    {
        if (localTime is not { } local)
        {
            return null;
        }

        var fill = ResolvedFill;
        return phase switch
        {
            AnimationEffectPhase.Before => fill is FillMode.Backwards or FillMode.Both ? Math.Max(local - Delay, 0) : null,
            AnimationEffectPhase.Active => local - Delay,
            AnimationEffectPhase.After => fill is FillMode.Forwards or FillMode.Both
                ? Math.Max(Math.Min(local - Delay, activeDuration), 0)
                : null,
            _ => null,
        };
    }
}

/// <summary>Changes for <see cref="EffectTiming.With"/>. A null member
/// leaves that timing property as it is.</summary>
public sealed record OptionalEffectTiming
{
    public double? Delay { get; init; }

    public double? EndDelay { get; init; }

    public FillMode? Fill { get; init; }

    public double? IterationStart { get; init; }

    public double? Iterations { get; init; }

    public IterationDuration? Duration { get; init; }

    public PlaybackDirection? Direction { get; init; }

    public Easing? Easing { get; init; }
}

/// <summary>The timing calculations of an effect at one local time
/// (Web Animations 1 §4.6 and <c>ComputedEffectTiming</c>).</summary>
public sealed record ComputedEffectTiming(
    EffectTiming Timing,
    double? LocalTime,
    AnimationEffectPhase Phase,
    double? ActiveTime,
    double? OverallProgress,
    double? SimpleIterationProgress,
    double? CurrentIteration,
    double? Progress)
{
    /// <summary>Web Animations 1 §4.6.2 "in effect": the active time is resolved.</summary>
    public bool IsInEffect => ActiveTime is not null;
}
