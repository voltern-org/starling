// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>A ProcessingInstruction node. Its attribute map holds the
/// pseudo-attributes of its data.
/// <a href="https://dom.spec.whatwg.org/#interface-processinginstruction">DOM §4.13</a></summary>
public sealed class ProcessingInstruction : CharacterData
{
    private readonly OrderedDictionary<string, string> _attributes = new(StringComparer.Ordinal);

    // True while "update data from attributes" replaces the data, so the map
    // keeps names that the pseudo-attribute grammar cannot express.
    private bool _writingAttributes;

    /// <summary>DOM "initialize" a ProcessingInstruction node.</summary>
    /// <exception cref="DomException">InvalidCharacterError when
    /// <paramref name="target"/> is not an XML Name or <paramref name="data"/>
    /// contains <c>?&gt;</c>.</exception>
    public ProcessingInstruction(string target, string data) : base(ValidatedData(target, data))
    {
        Target = target;
        UpdateAttributesFromData();
    }

    // DOM "clone a single node" copies the target and the data without the
    // checks of "initialize", because a script can set data that contains "?>".
    private ProcessingInstruction(ProcessingInstruction source) : base(source.Data)
    {
        Target = source.Target;
        UpdateAttributesFromData();
    }

    public string Target { get; }

    public override NodeKind Kind => NodeKind.ProcessingInstruction;

    public override string NodeName => Target;

    internal ProcessingInstruction CopyFor(Document? document) => new(this) { OwnerDocument = document };

    public bool HasAttributes() => _attributes.Count > 0;

    /// <summary>The attribute names in the order of the data.</summary>
    public IReadOnlyList<string> GetAttributeNames() => [.. _attributes.Keys];

    /// <summary>The value of the attribute, or null when the map has no such
    /// name. Names are case-sensitive.</summary>
    public string? GetAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _attributes.TryGetValue(name, out var value) ? value : null;
    }

    public bool HasAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _attributes.ContainsKey(name);
    }

    /// <summary>Sets the attribute and rewrites the data from the map. An
    /// existing attribute keeps its position.</summary>
    /// <exception cref="DomException">InvalidCharacterError when
    /// <paramref name="name"/> is not a valid attribute local name.</exception>
    public void SetAttribute(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireValidAttributeLocalName(name);
        _attributes[name] = value;
        UpdateDataFromAttributes();
    }

    public void RemoveAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_attributes.Remove(name))
        {
            UpdateDataFromAttributes();
        }
    }

    /// <summary>Adds or removes the attribute and returns true when it is
    /// present afterwards. A null <paramref name="force"/> toggles it.</summary>
    /// <exception cref="DomException">InvalidCharacterError when
    /// <paramref name="name"/> is not a valid attribute local name.</exception>
    public bool ToggleAttribute(string name, bool? force)
    {
        RequireValidAttributeLocalName(name);
        if (!_attributes.ContainsKey(name))
        {
            if (force == false)
            {
                return false;
            }

            _attributes[name] = "";
            UpdateDataFromAttributes();
            return true;
        }

        if (force == true)
        {
            return true;
        }

        _attributes.Remove(name);
        UpdateDataFromAttributes();
        return false;
    }

    private protected override void OnDataReplaced()
    {
        if (!_writingAttributes)
        {
            UpdateAttributesFromData();
        }
    }

    private void UpdateAttributesFromData()
    {
        _attributes.Clear();
        if (!PseudoAttributes.TryParse(Data, _attributes))
        {
            _attributes.Clear();
        }
    }

    private void UpdateDataFromAttributes()
    {
        var data = new System.Text.StringBuilder();
        foreach (var (name, value) in _attributes)
        {
            if (data.Length > 0)
            {
                data.Append(' ');
            }

            data.Append(name).Append("=\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '&': data.Append("&amp;"); break;
                    case '<': data.Append("&lt;"); break;
                    case '>': data.Append("&gt;"); break;
                    case '"': data.Append("&quot;"); break;
                    default: data.Append(c); break;
                }
            }

            data.Append('"');
        }

        _writingAttributes = true;
        try
        {
            Data = data.ToString();
        }
        finally
        {
            _writingAttributes = false;
        }
    }

    private static void RequireValidAttributeLocalName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        DocumentFactories.ValidateAttributeName(name);
    }

    private static string ValidatedData(string target, string data)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(data);
        if (!PseudoAttributes.IsName(target))
        {
            throw DomException.Create("InvalidCharacterError", $"'{target}' is not a valid processing instruction target.");
        }

        if (data.Contains("?>", StringComparison.Ordinal))
        {
            throw DomException.Create("InvalidCharacterError", "Processing instruction data must not contain '?>'.");
        }

        return data;
    }
}
