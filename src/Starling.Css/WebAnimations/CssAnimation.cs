// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Animations;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.WebAnimations;

/// <summary>
/// An animation that <c>animation-name</c> created (CSS Animations 2 §4).
/// Style updates its timing and play state until script takes over a member:
/// after <c>play()</c> or <c>pause()</c>, <c>animation-play-state</c> no
/// longer applies; after <c>updateTiming()</c>, the members script set stay;
/// after <c>setKeyframes()</c>, the <c>@keyframes</c> rule no longer applies.
/// </summary>
public sealed class CssAnimation : WebAnimation
{
    private bool _playStateFromScript;

    internal CssAnimation(DocumentAnimations home, Element owner, string? pseudo, AnimationDeclaration declaration,
        int nameIndex, Func<AnimationDeclaration, KeyframesRule?> keyframes)
        : base(home, effect: null, home.Timeline)
    {
        AnimationName = declaration.Name;
        NameScope = declaration.NameScope;
        OwningElement = owner;
        OwningPseudoElement = pseudo;
        NameIndex = nameIndex;
        SetEffect(new CssAnimationEffect(owner, declaration, keyframes) { PseudoElement = pseudo });
        PlayCore(autoRewind: true);
        TryCompletePendingTask();
        if (declaration.PlayState == Animations.AnimationPlayState.Paused)
        {
            PauseCore();
            TryCompletePendingTask();
        }
    }

    /// <summary>The <c>animation-name</c> that created this animation.</summary>
    public string AnimationName { get; }

    internal ShadowRoot? NameScope { get; }

    /// <summary>The element whose style created this animation.</summary>
    public Element? OwningElement { get; private set; }

    internal string? OwningPseudoElement { get; private set; }

    /// <summary>The position of the name in <c>animation-name</c>, which
    /// orders animations of one element.</summary>
    public int NameIndex { get; internal set; }

    /// <summary>False when no <c>@keyframes</c> rule has the name and script
    /// set no keyframes. Such a name creates no running animation.</summary>
    public bool HasKeyframes => Effect is not CssAnimationEffect effect || effect.HasKeyframes;

    /// <summary>True after script called <c>cancel()</c>. Style does not
    /// restart the animation while its name stays listed.</summary>
    public bool CanceledByScript { get; private set; }

    public override void Play()
    {
        _playStateFromScript = true;
        CanceledByScript = false;
        base.Play();
    }

    public override void Pause()
    {
        _playStateFromScript = true;
        base.Pause();
    }

    public override void Reverse()
    {
        _playStateFromScript = true;
        base.Reverse();
    }

    public override void Cancel()
    {
        CanceledByScript = true;
        NotifyCanceling();
        base.Cancel();
    }

    /// <summary>
    /// Called before the animation leaves a running, paused or finished state for idle,
    /// while its current time still holds the time it is canceled at.
    /// </summary>
    internal Action<CssAnimation>? Canceling { get; set; }

    private void NotifyCanceling()
    {
        if (PlayState != WebAnimations.AnimationPlayState.Idle)
        {
            Canceling?.Invoke(this);
        }
    }

    /// <summary>Applies a changed <c>animation-*</c> declaration for the same name.</summary>
    internal void UpdateFromStyle(AnimationDeclaration declaration)
    {
        if (Effect is CssAnimationEffect effect)
        {
            effect.UpdateFromStyle(declaration);
        }

        if (_playStateFromScript || CanceledByScript)
        {
            return;
        }

        var paused = declaration.PlayState == Animations.AnimationPlayState.Paused;
        if (paused && PlayState != WebAnimations.AnimationPlayState.Paused)
        {
            PauseCore();
            TryCompletePendingTask();
        }
        else if (!paused && PlayState == WebAnimations.AnimationPlayState.Paused)
        {
            PlayCore(autoRewind: false);
            TryCompletePendingTask();
        }
    }

    /// <summary>Stops the animation because its name left <c>animation-name</c>.</summary>
    internal void CancelFromStyle()
    {
        NotifyCanceling();
        Canceling = null;
        base.Cancel();
        OwningElement = null;
        OwningPseudoElement = null;
        Sequence = 0;
    }

    // CSS Animations 2 §2.2. A disassociated animation joins the global
    // animation list when script first takes it out of idle.
    internal void RegisterIfFree()
    {
        if (OwningElement is null && Sequence == 0 && PlayState != AnimationPlayState.Idle)
        {
            Sequence = Home.NextSequence();
        }
    }
}

/// <summary>The keyframe effect of a <see cref="CssAnimation"/>: its
/// keyframes come from the <c>@keyframes</c> rule of the same name, and its
/// timing from the <c>animation-*</c> properties.</summary>
internal sealed class CssAnimationEffect : KeyframeEffect
{
    private readonly Func<AnimationDeclaration, KeyframesRule?> _lookup;
    private readonly HashSet<string> _scriptTiming = new(StringComparer.Ordinal);
    private AnimationDeclaration _declaration;
    private bool _scriptKeyframes;
    private KeyframesRule? _convertedRule;
    private Easing _convertedEasing = Easing.Linear;
    private IReadOnlyList<EffectKeyframe> _converted = [];

    public CssAnimationEffect(Element target, AnimationDeclaration declaration, Func<AnimationDeclaration, KeyframesRule?> lookup)
        : base(target, [], TimingFrom(EffectTiming.Default, declaration, []))
    {
        _lookup = lookup;
        _declaration = declaration;
        Composite = declaration.Composition;
    }

    public bool HasKeyframes => _scriptKeyframes || _lookup(_declaration) is not null;

    internal ShadowRoot? RuleScope => _scriptKeyframes ? null : _convertedRule?.Scope;

    public override IReadOnlyList<EffectKeyframe> Keyframes
    {
        get
        {
            if (_scriptKeyframes)
            {
                return base.Keyframes;
            }

            var rule = _lookup(_declaration);
            if (rule is null)
            {
                return [];
            }

            if (!ReferenceEquals(rule, _convertedRule) || !Equals(_convertedEasing.Function, _declaration.TimingFunction))
            {
                _convertedEasing = Easing.FromTimingFunction(_declaration.TimingFunction);
                _converted = Convert(rule, _convertedEasing);
                _convertedRule = rule;
            }

            return _converted;
        }
    }

    private protected override Easing ImplicitKeyframeEasing => _scriptKeyframes ? Easing.Linear : _convertedEasing;

    public override void SetKeyframes(IReadOnlyList<EffectKeyframe> keyframes)
    {
        _scriptKeyframes = true;
        base.SetKeyframes(keyframes);
    }

    public void UpdateFromStyle(AnimationDeclaration declaration)
    {
        // A layout primes every animation from its style again; one whose
        // declaration and timing hold has not changed.
        var timing = TimingFrom(Timing, declaration, _scriptTiming);
        if (_declaration.Equals(declaration) && timing.Equals(Timing))
        {
            return;
        }

        if (_declaration.Composition != declaration.Composition)
        {
            Composite = declaration.Composition;
        }

        _declaration = declaration;
        SetTiming(timing);
    }

    private protected override void OnScriptTimingUpdate(OptionalEffectTiming update)
    {
        Mark(update.Delay is not null, "delay");
        Mark(update.Duration is not null, "duration");
        Mark(update.Iterations is not null, "iterations");
        Mark(update.Direction is not null, "direction");
        Mark(update.Fill is not null, "fill");
        Mark(update.EndDelay is not null, "endDelay");
        Mark(update.IterationStart is not null, "iterationStart");
        Mark(update.Easing is not null, "easing");

        void Mark(bool set, string member)
        {
            if (set)
            {
                _scriptTiming.Add(member);
            }
        }
    }

    private static EffectTiming TimingFrom(EffectTiming current, AnimationDeclaration declaration, HashSet<string> fromScript)
    {
        var update = new OptionalEffectTiming
        {
            Delay = fromScript.Contains("delay") ? null : declaration.DelayMs,
            Duration = fromScript.Contains("duration") ? null : new IterationDuration.Milliseconds(Math.Max(0, declaration.DurationMs)),
            Iterations = fromScript.Contains("iterations") ? null : Math.Max(0, double.IsNaN(declaration.IterationCount) ? 1 : declaration.IterationCount),
            Direction = fromScript.Contains("direction") ? null : declaration.Direction switch
            {
                AnimationDirection.Reverse => PlaybackDirection.Reverse,
                AnimationDirection.Alternate => PlaybackDirection.Alternate,
                AnimationDirection.AlternateReverse => PlaybackDirection.AlternateReverse,
                _ => PlaybackDirection.Normal,
            },
            Fill = fromScript.Contains("fill") ? null : declaration.FillMode switch
            {
                AnimationFillMode.Forwards => FillMode.Forwards,
                AnimationFillMode.Backwards => FillMode.Backwards,
                AnimationFillMode.Both => FillMode.Both,
                _ => FillMode.None,
            },
        };
        var timing = current.With(update, out var error);
        return error is null ? timing : current;
    }

    // CSS Animations 2 §4.3: the keyframe timing function applies per
    // keyframe; a keyframe without its own uses animation-timing-function.
    private static List<EffectKeyframe> Convert(KeyframesRule rule, Easing fallback)
    {
        var frames = new List<EffectKeyframe>(rule.Frames.Count);
        foreach (var frame in rule.Frames)
        {
            var properties = new List<KeyframeProperty>(frame.Declarations.Count);
            CompositeOperation? composite = null;
            foreach (var declaration in frame.Declarations)
            {
                if (declaration.Property == "animation-composition" && declaration.Value is CssKeyword keyword)
                {
                    composite = keyword.Name switch
                    {
                        "add" => CompositeOperation.Add,
                        "accumulate" => CompositeOperation.Accumulate,
                        _ => CompositeOperation.Replace,
                    };
                }
                else if (declaration.Value is CssCustomPropertyValue && AnimatedProperty.IsCustomName(declaration.Property))
                {
                    properties.Add(KeyframeProperty.FromValue(new AnimatedProperty.Custom(declaration.Property), declaration.Value));
                }
                else if (PropertyRegistry.TryGetPropertyId(declaration.Property, out var id))
                {
                    properties.Add(KeyframeProperty.FromValue(id, declaration.Value));
                }
            }

            var easing = frame.SegmentTimingFunction is { } segment ? Easing.FromTimingFunction(segment) : fallback;
            frames.Add(new EffectKeyframe(frame.Offset, frame.Offset, easing, composite, properties));
        }

        return frames;
    }
}

/// <summary>An animation that a <c>transition</c> created (CSS Transitions 2 §4).</summary>
public sealed class CssTransition : WebAnimation
{
    internal CssTransition(DocumentAnimations home, Element owner, AnimatedProperty property, CssValue from, CssValue to, double durationMs, double delayMs, TimingFunction easing)
        : base(home, effect: null, home.Timeline)
    {
        OwningElement = owner;
        Property = property;
        From = from;
        To = to;
        TransitionProperty = property.Name;
        var timing = EffectTiming.Default.With(new OptionalEffectTiming
        {
            Duration = new IterationDuration.Milliseconds(durationMs),
            Delay = delayMs,
            Fill = FillMode.Backwards,
            Easing = Easing.FromTimingFunction(easing),
        }, out _);
        SetEffect(new KeyframeEffect(owner,
        [
            new EffectKeyframe(null, 0, Easing.Linear, null, [KeyframeProperty.FromValue(property, from)]),
            new EffectKeyframe(null, 1, Easing.Linear, null, [KeyframeProperty.FromValue(property, to)]),
        ], timing));
        PlayCore(autoRewind: true);
        TryCompletePendingTask();
    }

    /// <summary>The transitioned property's name.</summary>
    public string TransitionProperty { get; }

    public AnimatedProperty Property { get; }

    public CssValue From { get; }

    public CssValue To { get; }

    /// <summary>The element whose style change started the transition.</summary>
    public Element? OwningElement { get; }
}
