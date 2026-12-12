// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;
using Starling.Engine;

namespace Starling.Headless.Browse.Terminal;

internal enum TabCommand
{
    None = 0,
    New,
    Previous,
    Next,
    Close,
}

internal sealed class BrowseTabs(PageDriver first, BrowseState initial) : IDisposable
{
    internal sealed class Tab(PageDriver driver, BrowseState state, string? name)
    {
        public PageDriver Driver { get; } = driver;
        public BrowseState State { get; set; } = state;
        public string? Name { get; } = name;
    }

    private readonly List<Tab> _tabs = [new(first, initial, null)];
    private int _index;

    public PageDriver Driver => _tabs[_index].Driver;
    public BrowseState State => _tabs[_index].State;
    public bool HasMultiple => _tabs.Count > 1;

    public static TabCommand Shortcut(BrowseKey key) => key switch
    {
        BrowseKey.Chord('t', EventModifiers.Control) => TabCommand.New,
        BrowseKey.Chord('w', EventModifiers.Control or EventModifiers.Alt) => TabCommand.Close,
        BrowseKey.Chord('p', EventModifiers.Alt)
            or BrowseKey.Named { Key: NamedKey.PageUp or NamedKey.ShiftTab, Modifiers: EventModifiers.Control } => TabCommand.Previous,
        BrowseKey.Chord('n', EventModifiers.Alt)
            or BrowseKey.Named { Key: NamedKey.PageDown or NamedKey.Tab, Modifiers: EventModifiers.Control } => TabCommand.Next,
        _ => TabCommand.None,
    };

    public string Controls(int width)
    {
        var available = width - Toolbar.ButtonsWidth - Toolbar.QuitWidth - 1;
        if (HasMultiple)
        {
            var controls = $" ‹ {_index + 1}/{_tabs.Count} ›  ×  + ";
            if (controls.Length <= available)
            {
                return controls;
            }
        }

        return available >= Toolbar.ButtonWidth ? " + " : "";
    }

    public TabCommand Command(TerminalInput input, int width)
    {
        if (input is TerminalInput.Key key)
        {
            return Shortcut(key.Value);
        }

        if (input is not TerminalInput.Pointer { Value: PointerInput.Press { Button: MouseButton.Primary, Cell: { Row: 0, Column: var column } } })
        {
            return TabCommand.None;
        }

        var controls = Controls(width);
        var offset = column - (width - Toolbar.QuitWidth - controls.Length);
        if (offset < 0 || offset >= controls.Length)
        {
            return TabCommand.None;
        }

        return ((controls.Length - offset - 1) / Toolbar.ButtonWidth) switch
        {
            0 => TabCommand.New,
            1 => TabCommand.Close,
            2 => TabCommand.Next,
            _ => TabCommand.Previous,
        };
    }

    public Tab AddBackground(string url, BrowseView view)
    {
        var tab = NewTab(url, view, null);
        _tabs.Insert(_index + 1, tab);
        return tab;
    }

    private Tab NewTab(string url, BrowseView view, string? name)
    {
        var outline = new PageOutline("", url, [], HttpStatus: null);
        return new Tab(Driver.NewTab(), BrowseState.Create(outline).WithView(view), name);
    }

    // Only inactive tabs need a saved state. Their drivers retain the live document and scroll position.
    public bool Change(TabCommand command, BrowseState current, TabNavigation? request)
    {
        _tabs[_index].State = current;
        switch (command)
        {
            case TabCommand.New:
                if (request?.Name is { } name && _tabs.FindIndex(tab => tab.Name == name) is >= 0 and var existing)
                {
                    _index = existing;
                    break;
                }

                var created = NewTab(request?.Url ?? "about:blank", current.View, request?.Name);
                if (request is null)
                {
                    created.State = created.State.WithMode(new BrowseMode.EnteringUrl(""));
                }

                _tabs.Add(created);
                _index = _tabs.Count - 1;
                break;
            case TabCommand.Close:
                if (_tabs.Count == 1)
                {
                    return false;
                }

                Driver.Dispose();
                _tabs.RemoveAt(_index);
                _index = Math.Min(_index, _tabs.Count - 1);
                break;
            case TabCommand.Previous:
                _index = (_index + _tabs.Count - 1) % _tabs.Count;
                break;
            case TabCommand.Next:
                _index = (_index + 1) % _tabs.Count;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }

        return true;
    }

    public void Dispose()
    {
        foreach (var tab in _tabs)
        {
            if (tab.Driver != first)
            {
                tab.Driver.Dispose();
            }
        }
    }
}
