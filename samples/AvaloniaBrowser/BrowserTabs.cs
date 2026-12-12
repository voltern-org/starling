// SPDX-License-Identifier: Apache-2.0
namespace Starling.Samples.AvaloniaBrowser;

internal sealed class BrowserTabs<T>(Func<T> create) : IAsyncDisposable where T : class, IAsyncDisposable
{
    private readonly List<(string? Name, T Tab)> _tabs = [(null, create())];
    private int _active;

    public T Active => _tabs[_active].Tab;

    public bool HasSingleTab => _tabs.Count == 1;

    public T OpenBackground()
    {
        var tab = create();
        _tabs.Add((null, tab));
        return tab;
    }

    public T Open(string? name)
    {
        var index = name is null ? -1 : _tabs.FindIndex(entry => entry.Name == name);
        if (index < 0)
        {
            index = _tabs.Count;
            _tabs.Add((name, create()));
        }
        _active = index;
        return Active;
    }

    public void Select(T tab) => _active = IndexOf(tab);

    public void Cycle(int direction) => _active = (_active + direction + _tabs.Count) % _tabs.Count;

    public ValueTask CloseAsync(T tab)
    {
        if (HasSingleTab)
        {
            throw new InvalidOperationException("Close the window with its last tab.");
        }

        var index = IndexOf(tab);
        _tabs.RemoveAt(index);
        if (index < _active || _active == _tabs.Count)
        {
            _active--;
        }
        return tab.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_tabs.Select(entry => entry.Tab.DisposeAsync().AsTask()));
        _tabs.Clear();
    }

    private int IndexOf(T tab)
    {
        var index = _tabs.FindIndex(entry => entry.Tab == tab);
        return index >= 0 ? index : throw new ArgumentException("Tab is not open.", nameof(tab));
    }
}
