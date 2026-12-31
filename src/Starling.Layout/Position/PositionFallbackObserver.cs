// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout.Position;

// CSS Anchor Positioning 1 §6.5.1. Observe at the resize-observer boundary.
// Intermediate layout reads must not commit the option they happen to choose.
internal sealed class PositionFallbackObserver
{
    private static readonly ConditionalWeakTable<Element, List<Choice>> Choices = new();
    private readonly HashSet<Element> _recorded = [];

    private sealed record Choice(PseudoElement? Pseudo, int Option, Element? ContainingBlock,
        ComputedStyle Basis, List<object?>? Rules);

    internal bool HasChoices => _recorded.Count != 0;

    internal void Snapshot(StyleEngine? engine, Dictionary<Element, Box.Box> boxes,
        Dictionary<(Element Element, PseudoElement Pseudo), Box.Box> generated)
    {
        foreach (var element in _recorded)
        {
            Choices.Remove(element);
        }
        _recorded.Clear();

        foreach (var (element, box) in boxes)
        {
            Record(element, null, box);
        }
        foreach (var ((element, pseudo), box) in generated)
        {
            Record(element, pseudo, box);
        }

        void Record(Element element, PseudoElement? pseudo, Box.Box box)
        {
            if (box.AnchorLayout is not { Option: >= -1 } winner || box.Style is not { } basis
                || basis.Get(PropertyId.PositionTryFallbacks) is not CssValueList options)
            {
                return;
            }

            List<object?>? rules = null;
            foreach (var option in options.Values)
            {
                if (option is CssPositionOption { Name: { } name })
                {
                    (rules ??= []).Add(engine?.PositionRuleDeclarations(name, basis));
                }
            }
            Choices.GetOrCreateValue(element).Add(new Choice(pseudo, winner.Option, box.ContainingBlockBox?.Element, basis, rules));
            _recorded.Add(element);
        }
    }

    // A base style is option -1. Return -2 when the choices need a fresh search.
    internal static int Read(Box.Box box, ComputedStyle basis, StyleEngine? engine)
    {
        var element = box.Element ?? box.Generated?.Origin ?? box.BackdropOf;
        if (element is null || !Choices.TryGetValue(element, out var choices))
        {
            return -2;
        }
        var pseudo = box.BackdropOf is null ? box.GeneratedFor : PseudoElement.Backdrop;
        foreach (var choice in choices)
        {
            if (choice.Pseudo != pseudo || choice.ContainingBlock != box.ContainingBlockBox?.Element
                || !SameOptions(choice.Basis, basis))
            {
                continue;
            }
            if (choice.Rules is { } rules && basis.Get(PropertyId.PositionTryFallbacks) is CssValueList options)
            {
                var i = 0;
                foreach (var option in options.Values)
                {
                    if (option is CssPositionOption { Name: { } name }
                        && !ReferenceEquals(rules[i++], engine?.PositionRuleDeclarations(name, basis)))
                    {
                        return -2;
                    }
                }
            }
            return choice.Option;
        }
        return -2;
    }

    private static bool SameOptions(ComputedStyle before, ComputedStyle after)
    {
        if (ReferenceEquals(before, after))
        {
            return true;
        }
        ReadOnlySpan<PropertyId> sensitive = [
            PropertyId.Position, PropertyId.PositionTryFallbacks, PropertyId.PositionTryOrder,
            PropertyId.PositionAnchor, PropertyId.PositionArea, PropertyId.JustifySelf, PropertyId.AlignSelf,
            PropertyId.Top, PropertyId.Bottom, PropertyId.Left, PropertyId.Right,
            PropertyId.MarginTop, PropertyId.MarginBottom, PropertyId.MarginLeft, PropertyId.MarginRight,
            PropertyId.Width, PropertyId.Height, PropertyId.MinWidth, PropertyId.MinHeight,
            PropertyId.MaxWidth, PropertyId.MaxHeight,
        ];
        foreach (var id in sensitive)
        {
            if (!before.SameValue(id, after)
                && (before.CanApplyPositionFallback(id) || after.CanApplyPositionFallback(id)))
            {
                return false;
            }
        }
        return true;
    }
}
