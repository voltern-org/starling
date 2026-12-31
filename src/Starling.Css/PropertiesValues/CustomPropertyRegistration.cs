// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.PropertiesValues;

/// <summary>
/// The cascade's form of a valid <see cref="RegisteredProperty"/>.
/// <see cref="InitialValue"/> is null only for the universal syntax without an
/// <c>initial-value</c>, whose initial value is the guaranteed-invalid value.
/// </summary>
internal sealed record CustomPropertyRegistration(
    CustomPropertySyntax Syntax,
    bool Inherits,
    IReadOnlyList<CssComponentValue>? InitialValue)
{
    /// <summary>
    /// Returns null when the registration is invalid (CSS Properties and Values
    /// API 1 §2.1, §2.3): the syntax string does not parse, or the initial value
    /// does not match it or is not computationally independent.
    /// </summary>
    public static CustomPropertyRegistration? TryCreate(RegisteredProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (!CustomPropertySyntax.TryParse(property.Syntax, out var syntax))
        {
            return null;
        }

        if (string.IsNullOrEmpty(property.InitialValue))
        {
            return syntax.IsUniversal ? new CustomPropertyRegistration(syntax, property.Inherits, null) : null;
        }

        var initial = new CssParser(property.InitialValue).ParseComponentValueList();
        if (!IsComputationallyIndependent(initial) || !syntax.Matches(initial))
        {
            return null;
        }

        // §2.3: the initial value is computationally independent, so it
        // computes the same on every element.
        return new CustomPropertyRegistration(syntax, property.Inherits, syntax.Compute(initial, CssResolutionContext.Default, baseUrl: null));
    }

    // §2.3: the initial value may not depend on font metrics, the viewport or
    // other custom properties.
    private static bool IsComputationallyIndependent(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token: { Type: CssTokenType.Dimension } token }
                    when Enum.TryParse<CssLengthUnit>(token.Unit, ignoreCase: true, out var unit) && !unit.IsAbsolute():
                    return false;
                case CssFunction function when CssValueParser.IsSubstitutionFunction(function.Name) || TreeCounting.IsTreeCounting(function.Name)
                    || function.Name.Equals("random", StringComparison.OrdinalIgnoreCase):
                    return false;
                case CssFunction function when !IsComputationallyIndependent(function.Values):
                    return false;
                case CssSimpleBlock block when !IsComputationallyIndependent(block.Values):
                    return false;
            }
        }

        return true;
    }
}
