namespace Starling.Paint.DisplayList;

/// <summary>An ordered, flat list of paint operations.</summary>
public sealed class DisplayList
{
    private readonly List<DisplayItem>? _builder;

    public DisplayList() => Items = _builder = [];

    internal DisplayList(DisplayItem[] snapshot) => Items = Array.AsReadOnly(snapshot);

    private List<DisplayItem> Builder => _builder ?? throw new InvalidOperationException("The display list is frozen.");

    public IReadOnlyList<DisplayItem> Items { get; }

    /// <summary>Set while a retained build measures one paint step: it collects the bounds of every
    /// item the step asks to add, culled or not.</summary>
    internal DisplayListBuilder.StepInk? Ink { get; set; }

    public void Add(DisplayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Builder.Add(item);
    }

    /// <summary>Inserts <paramref name="item"/> before the item at <paramref name="index"/>.</summary>
    internal void Insert(int index, DisplayItem item) => Builder.Insert(index, item);

    /// <summary>Puts <paramref name="item"/> in place of the item at <paramref name="index"/>.</summary>
    internal void Replace(int index, DisplayItem item) => Builder[index] = item;

    /// <summary>Removes the items added after the first <paramref name="count"/>.</summary>
    internal void TruncateTo(int count) => Builder.RemoveRange(count, Builder.Count - count);
}
