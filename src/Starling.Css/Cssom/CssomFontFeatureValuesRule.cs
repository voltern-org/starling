// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Starling.Css.FontLoading;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cssom;

/// <summary>A live @font-feature-values rule (CSS Fonts 4 §12.2).</summary>
public sealed class CssomFontFeatureValuesRule : CssomRule
{
    private readonly FontFeatureValues _values;
    private readonly CssomFontFeatureValuesMap?[] _maps;
    private IReadOnlyList<CssComponentValue> _prelude;
    private CssRule? _cascade;

    private CssomFontFeatureValuesRule(AtRule source, FontFeatureValues values)
    {
        _values = values;
        _maps = new CssomFontFeatureValuesMap?[values.Blocks.Length];
        _prelude = source.Prelude;
        _cascade = source;
    }

    internal static CssomFontFeatureValuesRule? TryCreate(AtRule source)
        => FontFeatureValues.Parse(source) is { } values ? new CssomFontFeatureValuesRule(source, values) : null;

    public override ushort Type => 14;

    public string FontFamily
    {
        get => string.Join(", ", _values.Families.Select(static name => FontFamilyValueParser.Serialize(new CssString(name))));
        set
        {
            if (FontValueReader.Parse(value) is { } prelude && FontFeatureValues.ParseFamilies(prelude) is { } families)
            {
                _prelude = prelude;
                _values.Families = families;
                Invalidate();
            }
        }
    }

    public CssomFontFeatureValuesMap Annotation => Map(FontFeatureGroup.Annotation);
    public CssomFontFeatureValuesMap Ornaments => Map(FontFeatureGroup.Ornaments);
    public CssomFontFeatureValuesMap Stylistic => Map(FontFeatureGroup.Stylistic);
    public CssomFontFeatureValuesMap Swash => Map(FontFeatureGroup.Swash);
    public CssomFontFeatureValuesMap CharacterVariant => Map(FontFeatureGroup.CharacterVariant);
    public CssomFontFeatureValuesMap Styleset => Map(FontFeatureGroup.Styleset);

    private CssomFontFeatureValuesMap Map(FontFeatureGroup group)
        => _maps[(int)group] ??= new CssomFontFeatureValuesMap(group,
            _values.Blocks[(int)group] ??= new(StringComparer.Ordinal), Invalidate);

    private void Invalidate()
    {
        _cascade = null;
        NotifyChanged();
    }

    internal override CssRule CascadeRule => _cascade ??= BuildRule();

    private AtRule BuildRule()
    {
        var blocks = new List<CssRule>();
        for (var i = 1; i < _values.Blocks.Length; i++)
        {
            if (_values.Blocks[i] is not { Count: > 0 } entries)
            {
                continue;
            }

            var declarations = new List<CssDeclaration>(entries.Count);
            foreach (var (name, indexes) in entries)
            {
                var values = new CssComponentValue[indexes.Length];
                for (var j = 0; j < indexes.Length; j++)
                {
                    values[j] = new CssTokenValue(new CssToken(CssTokenType.Number, Number: indexes[j], IsInteger: true));
                }

                declarations.Add(new CssDeclaration(name, values));
            }

            blocks.Add(new AtRule(FontFeatureValues.Name((FontFeatureGroup)i), [], [], declarations) { HasBlock = true });
        }

        CssDeclaration[] descriptors = _values.Display is { } display
            ? [new CssDeclaration("font-display", [new CssTokenValue(new CssToken(CssTokenType.Ident, display))])]
            : [];
        return new AtRule("font-feature-values", _prelude, blocks, descriptors) { HasBlock = true };
    }

    internal override string Serialize()
    {
        var text = new StringBuilder("@font-feature-values ").Append(FontFamily).Append(" { ");
        if (_values.Display is { } display)
        {
            text.Append("font-display: ").Append(display).Append("; ");
        }

        for (var i = 1; i < _values.Blocks.Length; i++)
        {
            if (_values.Blocks[i] is not { Count: > 0 } entries)
            {
                continue;
            }

            text.Append('@').Append(FontFeatureValues.Name((FontFeatureGroup)i)).Append(" { ");
            foreach (var (name, indexes) in entries)
            {
                text.Append(SelectorSerializer.SerializeIdent(name)).Append(':');
                foreach (var index in indexes)
                {
                    text.Append(' ').Append(index.ToString(CultureInfo.InvariantCulture));
                }
                text.Append("; ");
            }
            text.Append("} ");
        }

        return text.Append('}').ToString();
    }
}

/// <summary>Feature names and their indexes for one block type in a CSSFontFeatureValuesRule.</summary>
public sealed class CssomFontFeatureValuesMap
{
    private readonly FontFeatureGroup _group;
    private readonly OrderedDictionary<string, ImmutableArray<uint>> _entries;
    private readonly Action _changed;

    internal CssomFontFeatureValuesMap(FontFeatureGroup group, OrderedDictionary<string, ImmutableArray<uint>> entries, Action changed)
    {
        _group = group;
        _entries = entries;
        _changed = changed;
    }

    public int Count => _entries.Count;

    public IEnumerable<KeyValuePair<string, ImmutableArray<uint>>> Entries => _entries;

    public bool TryGetValue(string name, out ImmutableArray<uint> indexes) => _entries.TryGetValue(name, out indexes);

    public void Set(string name, ImmutableArray<uint> indexes)
    {
        if (indexes.IsDefaultOrEmpty || indexes.Length > FontFeatureValues.MaxIndexes(_group))
        {
            throw DomException.Create("InvalidAccessError", $"Invalid number of indexes for @{FontFeatureValues.Name(_group)}.");
        }

        _entries[name] = indexes;
        _changed();
    }

    public bool Delete(string name)
    {
        if (!_entries.Remove(name))
        {
            return false;
        }

        _changed();
        return true;
    }

    public void Clear()
    {
        if (_entries.Count != 0)
        {
            _entries.Clear();
            _changed();
        }
    }
}
