// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Animations;
using Starling.Css.Parser;
using Starling.Css.Values;

namespace Starling.Css.WebAnimations;

/// <summary>An easing function (CSS Easing 1) with its serialization, as
/// <c>getTiming().easing</c> and <c>getKeyframes()</c> return it.</summary>
public sealed record Easing(TimingFunction Function, string Text)
{
    public static Easing Linear { get; } = new(TimingFunction.Linear, "linear");

    public double Evaluate(double progress) => Function.Evaluate(progress);

    /// <summary>Parses <paramref name="text"/> as an <c>&lt;easing-function&gt;</c>.
    /// False for anything else, including CSS-wide keywords and <c>var()</c>.</summary>
    public static bool TryParse(string text, out Easing easing)
    {
        ArgumentNullException.ThrowIfNull(text);
        easing = Linear;
        CssValue value;
        try
        {
            var components = new CssParser(text).ParseComponentValueList();
            if (components.Count == 0)
            {
                return false;
            }

            value = CssValueParser.Parse(components);
        }
        catch (FormatException)
        {
            return false;
        }

        switch (value)
        {
            case CssKeyword keyword:
                return TryKeyword(keyword.Name, out easing);
            case CssFunctionValue function:
                return TryFunction(function, out easing);
            default:
                return false;
        }
    }

    /// <summary>The easing of a CSS <c>transition-timing-function</c> or
    /// <c>animation-timing-function</c> value, which the cascade already validated.</summary>
    public static Easing FromTimingFunction(TimingFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return new Easing(function, Serialize(function));
    }

    private static bool TryKeyword(string name, out Easing easing)
    {
        Easing? parsed = name.ToLowerInvariant() switch
        {
            "linear" => Linear,
            "ease" => new Easing(TimingFunction.Ease, "ease"),
            "ease-in" => new Easing(TimingFunction.EaseIn, "ease-in"),
            "ease-out" => new Easing(TimingFunction.EaseOut, "ease-out"),
            "ease-in-out" => new Easing(TimingFunction.EaseInOut, "ease-in-out"),
            "step-start" => new Easing(new StepsTimingFunction(1, StepPosition.JumpStart), "steps(1, start)"),
            "step-end" => new Easing(new StepsTimingFunction(1, StepPosition.JumpEnd), "steps(1)"),
            _ => null,
        };
        easing = parsed ?? Linear;
        return parsed is not null;
    }

    private static bool TryFunction(CssFunctionValue function, out Easing easing)
    {
        easing = Linear;
        var args = Arguments(function);
        if (function.Name.Equals("cubic-bezier", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count != 4 || !AllNumbers(args, out var n) || n[0] is < 0 or > 1 || n[2] is < 0 or > 1)
            {
                return false;
            }

            easing = new Easing(new CubicBezierTimingFunction(n[0], n[1], n[2], n[3]),
                $"cubic-bezier({Number(n[0])}, {Number(n[1])}, {Number(n[2])}, {Number(n[3])})");
            return true;
        }

        if (function.Name.Equals("steps", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count is < 1 or > 2 || args[0] is not CssNumber { Value: var count }
                || count < 1 || count != Math.Floor(count) || count > int.MaxValue)
            {
                return false;
            }

            var position = StepPosition.JumpEnd;
            var keyword = "";
            if (args.Count == 2)
            {
                if (args[1] is not CssKeyword { Name: var name })
                {
                    return false;
                }

                keyword = name.ToLowerInvariant();
                switch (keyword)
                {
                    case "start" or "jump-start":
                        position = StepPosition.JumpStart;
                        break;
                    case "end" or "jump-end":
                        position = StepPosition.JumpEnd;
                        break;
                    case "jump-none":
                        position = StepPosition.JumpNone;
                        break;
                    case "jump-both":
                        position = StepPosition.JumpBoth;
                        break;
                    default:
                        return false;
                }
            }

            if (position == StepPosition.JumpNone && count < 2)
            {
                return false;
            }

            var steps = (int)count;
            var text = position == StepPosition.JumpEnd
                ? $"steps({steps})"
                : $"steps({steps}, {keyword})";
            easing = new Easing(new StepsTimingFunction(steps, position), text);
            return true;
        }

        if (function.Name.Equals("linear", StringComparison.OrdinalIgnoreCase))
        {
            if (TimingFunction.FromCss(function) is not LinearEasingFunction linear)
            {
                return false;
            }

            easing = new Easing(linear, Serialize(linear));
            return true;
        }

        return false;
    }

    private static List<CssValue> Arguments(CssFunctionValue function)
    {
        var args = new List<CssValue>(function.Arguments.Count);
        foreach (var arg in function.Arguments)
        {
            // The value parser keeps each top-level comma as an empty keyword.
            if (arg is not CssKeyword { Name: "" })
            {
                args.Add(arg);
            }
        }

        return args;
    }

    private static bool AllNumbers(List<CssValue> args, out double[] numbers)
    {
        numbers = new double[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not CssNumber { Value: var value } || !double.IsFinite(value))
            {
                return false;
            }

            numbers[i] = value;
        }

        return true;
    }

    private static string Serialize(TimingFunction function)
    {
        if (function == TimingFunction.Linear)
        {
            return "linear";
        }

        if (function == TimingFunction.Ease)
        {
            return "ease";
        }

        if (function == TimingFunction.EaseIn)
        {
            return "ease-in";
        }

        if (function == TimingFunction.EaseOut)
        {
            return "ease-out";
        }

        if (function == TimingFunction.EaseInOut)
        {
            return "ease-in-out";
        }

        return function switch
        {
            CubicBezierTimingFunction c => $"cubic-bezier({Number(c.X1)}, {Number(c.Y1)}, {Number(c.X2)}, {Number(c.Y2)})",
            StepsTimingFunction { Position: StepPosition.JumpEnd } s => $"steps({s.StepCount})",
            StepsTimingFunction s => $"steps({s.StepCount}, {StepKeyword(s.Position)})",
            LinearEasingFunction l => Serialize(l),
            _ => "linear",
        };
    }

    private static string StepKeyword(StepPosition position) => position switch
    {
        StepPosition.JumpStart => "start",
        StepPosition.JumpNone => "jump-none",
        StepPosition.JumpBoth => "jump-both",
        _ => "end",
    };

    internal static string Serialize(LinearEasingFunction function)
    {
        var text = new StringBuilder("linear(");
        var first = true;
        foreach (var (input, output) in function.Points)
        {
            if (!first)
            {
                text.Append(", ");
            }

            first = false;
            var percent = Math.Round(input * 100, 6, MidpointRounding.AwayFromZero);
            text.Append(Number(output)).Append(' ').Append(Number(percent)).Append('%');
        }

        return text.Append(')').ToString();
    }

    internal static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
