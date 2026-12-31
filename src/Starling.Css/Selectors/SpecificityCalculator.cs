namespace Starling.Css.Selectors;

public static class SpecificityCalculator
{
    public static Specificity Calculate(ComplexSelector selector)
    {
        var result = Specificity.Zero;
        var parts = selector.Parts;
        for (var i = 0; i < parts.Count; i++)
        {
            result += Calculate(parts[i].Compound);
        }

        return result;
    }

    public static Specificity Calculate(CompoundSelector selector)
    {
        var result = Specificity.Zero;
        var simples = selector.SimpleSelectors;
        for (var i = 0; i < simples.Count; i++)
        {
            result += simples[i] switch
            {
                IdSelector => new Specificity(1, 0, 0),
                ClassSelector or ClassPrefixSelector or AttributeSelector => new Specificity(0, 1, 0),
                PseudoClassSelector { Name: "where" } => Specificity.Zero,
                PseudoClassSelector pc when IsSpecificityReplacingPseudo(pc.Name) => MaxArg(pc),
                // nth-child/nth-last-child can carry NthArgument with an "of S" tail; its specificity adds.
                PseudoClassSelector { Name: "nth-child" or "nth-last-child", Argument: NthArgument { OfSelector: { } ofList } } =>
                    new Specificity(0, 1, 0) + MaxList(ofList),
                // CSS Shadow 1 §3.2.3: a pseudo-class plus its argument.
                PseudoClassSelector { Name: "host" or "host-context", Argument: SelectorList hostArgument } =>
                    new Specificity(0, 1, 0) + MaxList(hostArgument),
                PseudoClassSelector => new Specificity(0, 1, 0),
                // CSS Shadow 1 §3.2.4: a pseudo-element plus its argument.
                SlottedSelector slotted => new Specificity(0, 0, 1) + Calculate(slotted.Argument),
                NamedPseudoElementSelector { Argument: null, Classes.Count: 0 } => Specificity.Zero,
                TypeSelector or PseudoElementSelector => new Specificity(0, 0, 1),
                UniversalSelector or NestingSelector => Specificity.Zero,
                _ => Specificity.Zero,
            };
        }

        return result;
    }

    private static bool IsSpecificityReplacingPseudo(string name)
        => name is "is" or "not" or "has";

    private static Specificity MaxArg(PseudoClassSelector selector)
        => selector.Argument is SelectorList list ? MaxList(list) : Specificity.Zero;

    private static Specificity MaxList(SelectorList list)
    {
        var max = Specificity.Zero;
        var selectors = list.Selectors;
        for (var i = 0; i < selectors.Count; i++)
        {
            // An implicit :is() for a nested rule can hold the parent's
            // pseudo-element selectors. They cannot contribute to its match.
            if (selectors[i].TargetPseudoElement is not null)
            {
                continue;
            }
            var specificity = Calculate(selectors[i]);
            if (specificity.CompareTo(max) > 0)
            {
                max = specificity;
            }
        }
        return max;
    }
}
