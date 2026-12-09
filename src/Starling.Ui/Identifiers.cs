// SPDX-License-Identifier: Apache-2.0
namespace Starling.Ui;

/// <summary>The name a tree gives a text field. Fields with equal keys are the same field across trees.</summary>
public sealed record FieldKey
{
    public FieldKey(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public string Value { get; }
}

/// <summary>The name a tree gives a list item. Items with equal keys are the same item across trees.</summary>
public sealed record ItemKey
{
    public ItemKey(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public string Value { get; }
}

/// <summary>The name of what a button or list item asks for when it is pressed.</summary>
public sealed record ActionName
{
    public ActionName(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public string Value { get; }
}
