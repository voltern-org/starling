// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Animations;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.WebAnimations;

/// <summary>An animation effect (Web Animations 1 §4.5): timing that maps
/// its animation's current time to an iteration progress.</summary>
public abstract class AnimationEffect
{
    private protected AnimationEffect(EffectTiming timing) => Timing = timing;

    public EffectTiming Timing { get; private set; }

    /// <summary>The animation this effect belongs to, or null.</summary>
    public WebAnimation? Animation { get; internal set; }

    /// <summary>The timing calculations at the animation's current time.</summary>
    public ComputedEffectTiming ComputedTiming
    {
        get
        {
            // Sampling reads this once per property and per frame target, at one time.
            var key = (Timing, Animation?.CurrentTime, Animation?.PlaybackRate ?? 1);
            if (_computed is { } cached && cached.Key == key)
            {
                return cached.Value;
            }

            var value = key.Timing.Compute(key.Item2, key.Item3);
            _computed = (key, value);
            return value;
        }
    }

    private ((EffectTiming Timing, double?, double) Key, ComputedEffectTiming Value)? _computed;

    /// <summary><c>updateTiming()</c>. Returns an error message for script to
    /// report as a <c>TypeError</c>, or null when the timing changed.</summary>
    public string? UpdateTiming(OptionalEffectTiming update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var timing = Timing.With(update, out var error);
        if (error is not null)
        {
            return error;
        }

        OnScriptTimingUpdate(update);
        SetTiming(timing);
        return null;
    }

    /// <summary>Replaces the timing without the script override bookkeeping.</summary>
    internal void SetTiming(EffectTiming timing)
    {
        Timing = timing;
        Animation?.OnEffectChanged();
    }

    private protected virtual void OnScriptTimingUpdate(OptionalEffectTiming update)
    {
    }

    /// <summary>Web Animations 1 §4.6.2: current (playing toward or in its active interval).</summary>
    public bool IsCurrent
    {
        get
        {
            var computed = ComputedTiming;
            if (computed.Phase == AnimationEffectPhase.Active)
            {
                return true;
            }

            if (Animation is not { } animation || animation.PlayState == AnimationPlayState.Finished)
            {
                return false;
            }

            var rate = animation.PlaybackRate;
            return (computed.Phase == AnimationEffectPhase.Before && rate > 0)
                || (computed.Phase == AnimationEffectPhase.After && rate < 0);
        }
    }

    /// <summary>Web Animations 1 §4.6.2: in effect (the active time is resolved).</summary>
    public bool IsInEffect => ComputedTiming.IsInEffect;
}

/// <summary>A keyframe effect (Web Animations 1 §5.3): keyframes applied to a
/// target element.</summary>
public class KeyframeEffect : AnimationEffect
{
    private Element? _target;
    private IReadOnlyList<EffectKeyframe> _keyframes;
    private string? _pseudoElement;
    private CompositeOperation _composite = CompositeOperation.Replace;

    public KeyframeEffect(Element? target, IReadOnlyList<EffectKeyframe> keyframes, EffectTiming timing)
        : base(timing)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        _target = target;
        _keyframes = keyframes;
    }

    /// <summary>A copy of <paramref name="source"/> with no animation
    /// (<c>new KeyframeEffect(source)</c>).</summary>
    public KeyframeEffect(KeyframeEffect source)
        : base(source?.Timing ?? throw new ArgumentNullException(nameof(source)))
    {
        _target = source.Target;
        _keyframes = source.Keyframes;
        PseudoElement = source.PseudoElement;
        Composite = source.Composite;
    }

    public Element? Target
    {
        get => _target;
        set
        {
            if (ReferenceEquals(_target, value))
            {
                return;
            }

            _target = value;
            Animation?.OnEffectChanged();
        }
    }

    /// <summary>The pseudo-element selector, such as <c>::before</c>, or
    /// null for an effect on the element itself.</summary>
    public string? PseudoElement
    {
        get => _pseudoElement;
        set
        {
            _pseudoElement = value;
            Animation?.OnEffectChanged();
        }
    }

    public CompositeOperation Composite
    {
        get => _composite;
        set
        {
            _composite = value;
            Animation?.OnEffectChanged();
        }
    }

    public virtual IReadOnlyList<EffectKeyframe> Keyframes => _keyframes;

    /// <summary>Replaces the keyframes (<c>setKeyframes()</c>).</summary>
    public virtual void SetKeyframes(IReadOnlyList<EffectKeyframe> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        _keyframes = keyframes;
        Animation?.OnEffectChanged();
    }

    /// <summary>The longhands that any keyframe sets.</summary>
    public IReadOnlyList<AnimatedProperty> TargetProperties() => Targets().Properties;

    /// <summary>True when a keyframe sets a custom property.</summary>
    public bool SetsCustomProperty => Targets().SetsCustomProperty;

    // Keyframes are replaced, never changed in place, so the list instance
    // identifies the properties it sets.
    private TargetSet Targets()
    {
        var keyframes = Keyframes;
        if (_targets is { } cached && ReferenceEquals(cached.Source, keyframes))
        {
            return cached;
        }

        var properties = new List<AnimatedProperty>();
        var seen = new HashSet<AnimatedProperty>();
        foreach (var frame in keyframes)
        {
            foreach (var property in frame.Properties)
            {
                foreach (var longhand in property.Longhands)
                {
                    if (seen.Add(longhand.Property))
                    {
                        properties.Add(longhand.Property);
                    }
                }
            }
        }

        _targets = new TargetSet(keyframes, properties, properties.Exists(static p => p is AnimatedProperty.Custom));
        return _targets;
    }

    private TargetSet? _targets;

    private sealed record TargetSet(IReadOnlyList<EffectKeyframe> Source, IReadOnlyList<AnimatedProperty> Properties, bool SetsCustomProperty);

    /// <summary>
    /// Web Animations 1 §5.3.4 "the effect value of a keyframe effect" for
    /// <paramref name="property"/> at the current iteration progress. A keyframe
    /// missing at offset 0 or 1 takes <paramref name="underlying"/>; with a
    /// null underlying value the nearest keyframe stands in. Returns null when
    /// the effect is not in effect or sets no value for the property.
    /// <paramref name="resolve"/> substitutes references in keyframe values;
    /// a null result drops that keyframe's value.
    /// </summary>
    public CssValue? Sample(AnimatedProperty property, CssValue? underlying, Func<CssValue, CssValue?>? resolve)
    {
        if (ComputedTiming.Progress is not { } progress)
        {
            return null;
        }

        return SampleAt(property, progress, underlying, resolve);
    }

    internal CssValue? SampleAt(AnimatedProperty property, double progress, CssValue? underlying, Func<CssValue, CssValue?>? resolve)
    {
        // A frame samples every animated element; a reentrant sample takes its own list.
        var frames = t_frames ?? [];
        t_frames = null;
        try
        {
            return SampleAt(property, progress, underlying, resolve, frames);
        }
        finally
        {
            frames.Clear();
            t_frames = frames;
        }
    }

    private protected virtual Easing ImplicitKeyframeEasing => Easing.Linear;

    [ThreadStatic]
    private static List<(double Offset, Easing Easing, CompositeOperation Composite, CssValue Value)>? t_frames;

    private CssValue? SampleAt(AnimatedProperty property, double progress, CssValue? underlying, Func<CssValue, CssValue?>? resolve,
        List<(double Offset, Easing Easing, CompositeOperation Composite, CssValue Value)> frames)
    {
        var keyframes = Keyframes;
        for (var i = 0; i < keyframes.Count; i++)
        {
            var frame = keyframes[i];
            if (FindValue(frame, property, resolve) is { } value)
            {
                // A direct sampler with no cascade resolver can still
                // cross the animation layer to the underlying style.
                if (resolve is null && value is CssKeyword { Name: "revert-layer" or "revert-rule" or "revert" } rollback)
                {
                    if (underlying is null || rollback.Name == "revert")
                    {
                        continue;
                    }
                    value = underlying;
                }
                frames.Add((frame.ComputedOffset, frame.Easing, frame.Composite ?? Composite, value));
            }
        }

        if (frames.Count == 0)
        {
            return null;
        }

        if (underlying is not null)
        {
            if (frames[0].Offset != 0)
            {
                frames.Insert(0, (0, ImplicitKeyframeEasing, CompositeOperation.Replace, underlying));
            }

            if (frames[^1].Offset != 1)
            {
                frames.Add((1, Easing.Linear, CompositeOperation.Replace, underlying));
            }
        }

        int startIndex;
        int? endIndex;
        if (progress < 0 && CountAt(frames, 0) > 1)
        {
            startIndex = 0;
            endIndex = null;
        }
        else if (progress >= 1 && CountAt(frames, 1) > 1)
        {
            startIndex = frames.Count - 1;
            endIndex = null;
        }
        else
        {
            startIndex = -1;
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i].Offset <= progress && frames[i].Offset < 1)
                {
                    startIndex = i;
                }
            }

            if (startIndex < 0)
            {
                startIndex = 0;
                for (var i = 0; i < frames.Count; i++)
                {
                    if (frames[i].Offset == 0)
                    {
                        startIndex = i;
                    }
                }
            }

            endIndex = startIndex + 1 < frames.Count ? startIndex + 1 : null;
        }

        var start = frames[startIndex];
        var startValue = Composited(property, start.Composite, underlying, start.Value);
        if (endIndex is not { } e)
        {
            return startValue;
        }

        var end = frames[e];
        var endValue = Composited(property, end.Composite, underlying, end.Value);
        var span = end.Offset - start.Offset;
        if (span <= 0)
        {
            return progress < end.Offset ? startValue : endValue;
        }

        var distance = (progress - start.Offset) / span;
        return Interpolator.Interpolate(property, startValue, endValue, start.Easing.Evaluate(distance));
    }

    private static int CountAt(List<(double Offset, Easing Easing, CompositeOperation Composite, CssValue Value)> frames, double offset)
    {
        var count = 0;
        foreach (var frame in frames)
        {
            if (frame.Offset == offset)
            {
                count++;
            }
        }

        return count;
    }

    private static CssValue Composited(AnimatedProperty property, CompositeOperation operation, CssValue? underlying, CssValue value)
    {
        if (underlying is null)
        {
            return value;
        }

        return operation switch
        {
            CompositeOperation.Add => Interpolator.Add(property, underlying, value),
            CompositeOperation.Accumulate => Interpolator.Accumulate(property, underlying, value),
            _ => value,
        };
    }

    private static CssValue? FindValue(EffectKeyframe frame, AnimatedProperty property, Func<CssValue, CssValue?>? resolve)
    {
        CssValue? found = null;
        var properties = frame.Properties;
        for (var i = 0; i < properties.Count; i++)
        {
            var longhands = properties[i].Longhands;
            for (var j = 0; j < longhands.Count; j++)
            {
                if (longhands[j].Property.Equals(property))
                {
                    found = longhands[j].Value;
                }
            }
        }

        if (found is null)
        {
            return null;
        }

        return resolve is null ? found : resolve(found);
    }
}
