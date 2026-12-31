// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>The arrow, Home, End, PageUp and PageDown keys of focused controls that are not text: radio groups,
/// range, number, date and time inputs, and drop-down selects. Each change fires <c>input</c> and
/// <c>change</c>, as in Chrome and Firefox.</summary>
internal static class HtmlControlKeys
{
    /// <summary>Runs the key's default action at <paramref name="control"/>. Returns true when the control used
    /// the key. <paramref name="dispatch"/> fires the events of each change.</summary>
    public static bool Run(Element control, string key, Action<EventTarget, Event> dispatch)
    {
        if (HtmlDialog.IsInert(control) || HtmlFormControls.IsActuallyDisabled(control))
        {
            return false;
        }

        return control.LocalName switch
        {
            "select" => RunSelect(control, key, dispatch),
            "input" => HtmlFormControls.InputType(control) switch
            {
                "radio" => RunRadio(control, key, dispatch),
                "range" => RunRange(control, key, dispatch),
                "number" or "date" or "time" or "datetime-local" or "month" or "week" => RunSpin(control, key, dispatch),
                _ => false,
            },
            "audio" or "video" => HtmlMediaControls.RunKey(control, key),
            _ => false,
        };
    }

    /// <summary>True when <paramref name="keydown"/> opens the picker of a focused drop-down select: Space, F4, or
    /// Alt with ArrowDown or ArrowUp, as in Chrome on Windows and Linux.</summary>
    public static bool OpensPicker(Element control, KeyboardEvent keydown)
    {
        if (control is not { LocalName: "select", Namespace: Element.HtmlNamespace } || !HtmlSelectPicker.CanShow(control)
            || keydown.CtrlKey || keydown.MetaKey)
        {
            return false;
        }

        return keydown.Key switch
        {
            " " or "F4" => !keydown.AltKey,
            "ArrowDown" or "ArrowUp" => keydown.AltKey,
            _ => false,
        };
    }

    // [HTML] 4.10.5.1.18 radio button state: the arrow keys move focus through the group and check the button
    // they reach, wrapping at the ends and skipping disabled buttons.
    private static bool RunRadio(Element radio, string key, Action<EventTarget, Event> dispatch)
    {
        var forward = key switch
        {
            "ArrowDown" or "ArrowRight" => true,
            "ArrowUp" or "ArrowLeft" => false,
            _ => (bool?)null,
        };
        if (forward is not { } next)
        {
            return false;
        }

        var group = RadioGroup(radio);
        var index = group.IndexOf(radio);
        for (var step = 1; step < group.Count; step++)
        {
            var candidate = group[((index + (next ? step : -step)) % group.Count + group.Count) % group.Count];
            if (HtmlFormControls.IsActuallyDisabled(candidate) || HtmlDialog.IsInert(candidate))
            {
                continue;
            }

            HtmlFocus.FocusFromUser(candidate, FocusTrigger.Keyboard, dispatch);
            if (!HtmlFormControls.Checked(candidate))
            {
                HtmlFormControls.SetChecked(candidate, true);
                HtmlActivation.FireInputAndChange(candidate, dispatch);
            }

            return true;
        }

        return true;
    }

    // The radio's group in tree order, with the radio itself.
    private static List<Element> RadioGroup(Element radio)
    {
        var members = new HashSet<Element>(HtmlFormControls.OtherRadioGroupMembers(radio), ReferenceEqualityComparer.Instance) { radio };
        var group = new List<Element>(members.Count);
        foreach (var element in HtmlFormControls.TreeRoot(radio).DescendantElements())
        {
            if (members.Contains(element))
            {
                group.Add(element);
            }
        }

        return group;
    }

    // Chrome and Firefox: Right and Up step up, Left and Down step down, PageUp and PageDown move a tenth of the
    // range, and Home and End go to the minimum and maximum.
    private static bool RunRange(Element range, string key, Action<EventTarget, Event> dispatch)
    {
        const string type = "range";
        var min = HtmlInputTypes.Minimum(range, type) ?? 0;
        var max = Math.Max(min, HtmlInputTypes.Maximum(range, type) ?? 100);
        var step = UserStep(range, type);
        var value = HtmlInputTypes.StringToNumber(type, HtmlFormControls.Value(range)) ?? min;
        var page = Math.Max(step, (max - min) / 10);
        if (key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown")
        {
            bool horizontal = key is "ArrowLeft" or "ArrowRight";
            if (range.OwnerDocument?.ReverseSliderArrow?.Invoke(range, horizontal)
                ?? (horizontal && HtmlDirectionality.IsRightToLeft(range)))
            {
                step = -step;
            }
        }
        double? target = key switch
        {
            "ArrowRight" or "ArrowUp" => value + step,
            "ArrowLeft" or "ArrowDown" => value - step,
            "PageUp" => value + page,
            "PageDown" => value - page,
            "Home" => min,
            "End" => max,
            _ => null,
        };
        if (target is not { } t)
        {
            return false;
        }

        if (HtmlFormControls.SetRangeValueFromUser(range, t))
        {
            HtmlActivation.FireInputAndChange(range, dispatch);
        }
        return true;
    }

    // [HTML] 4.10.5.5: the user can step a number, date or time input up and down; step="any" steps by the
    // default step.
    private static bool RunSpin(Element input, string key, Action<EventTarget, Event> dispatch)
    {
        var up = key switch
        {
            "ArrowUp" => true,
            "ArrowDown" => false,
            _ => (bool?)null,
        };
        if (up is not { } stepUp || input.HasAttribute("readonly"))
        {
            return up is not null;
        }

        var type = HtmlInputTypes.TypeOf(input);
        var step = UserStep(input, type);
        var stepBase = HtmlInputTypes.StepBase(input, type);
        var min = HtmlInputTypes.Minimum(input, type);
        var max = HtmlInputTypes.Maximum(input, type);
        // [HTML] stepUp(): a value that does not parse counts as 0.
        var current = HtmlInputTypes.StringToNumber(type, HtmlFormControls.Value(input)) ?? 0;
        var steps = (current - stepBase) / step;
        var aligned = Math.Abs(steps - Math.Round(steps)) < 1e-9;
        var value = stepBase + (aligned ? Math.Round(steps) + (stepUp ? 1 : -1) : stepUp ? Math.Ceiling(steps) : Math.Floor(steps)) * step;

        if (min is { } low && value < low)
        {
            value = stepBase + Math.Ceiling((low - stepBase) / step) * step;
        }

        if (max is { } high && value > high)
        {
            value = stepBase + Math.Floor((high - stepBase) / step) * step;
        }

        SetFromUser(input, type, value, dispatch);
        return true;
    }

    private static double UserStep(Element input, string type)
        => HtmlInputTypes.AllowedStep(input, type) ?? HtmlInputTypes.DefaultStepValue(type);

    private static void SetFromUser(Element input, string type, double number, Action<EventTarget, Event> dispatch)
    {
        if (!double.IsFinite(number) || HtmlInputTypes.NumberToString(type, number) is not { } text)
        {
            return;
        }

        var before = HtmlFormControls.Value(input);
        HtmlFormControls.SetValueFromUser(input, text);
        input.FormState.UncommittedEditBaseline = null;
        if (!string.Equals(before, HtmlFormControls.Value(input), StringComparison.Ordinal))
        {
            HtmlActivation.FireInputAndChange(input, dispatch);
        }
    }

    // Chrome and Firefox on Windows and Linux: the arrows, Home and End choose the previous, next, first or last
    // enabled option of a closed single-choice select.
    private static bool RunSelect(Element select, string key, Action<EventTarget, Event> dispatch)
    {
        if (select.HasAttribute("multiple") || key is not ("ArrowDown" or "ArrowUp" or "Home" or "End"))
        {
            return false;
        }

        var current = HtmlFormControls.SelectedOptions(select) is [var selected, ..] ? selected : null;
        var target = key switch
        {
            "ArrowDown" => HtmlSelectPicker.Step(select, current, 1),
            "ArrowUp" => current is null ? null : HtmlSelectPicker.Step(select, current, -1),
            "Home" => HtmlSelectPicker.Step(select, null, 1),
            _ => HtmlSelectPicker.Step(select, null, -1),
        };
        if (target is not null && !ReferenceEquals(target, current))
        {
            HtmlFormControls.SetSelectedIndex(select, HtmlFormControls.OptionIndex(target));
            HtmlActivation.FireInputAndChange(select, dispatch);
        }

        return true;
    }
}
