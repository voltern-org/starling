// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;

namespace Starling.Dom;

/// <summary>HTML §6.10. A window groups close requests by user activation.
/// Event listeners can destroy watchers or create new ones while a group runs.</summary>
internal sealed class HtmlCloseWatcher : EventTarget
{
    private static readonly ConditionalWeakTable<Document, Manager> Managers = [];

    private readonly Manager _manager;
    private List<HtmlCloseWatcher>? _group;
    private bool _runningCancel;

    internal Action? OnDestroy { get; set; }
    internal Func<bool>? Enabled { get; init; }
    internal Func<bool, Action<EventTarget, Event>, bool>? CancelAction { get; init; }
    internal Action<Action<EventTarget, Event>>? CloseAction { get; init; }

    internal HtmlCloseWatcher(Document document)
    {
        _manager = For(document);
        _group = _manager.Establish(this);
    }

    private static Manager For(Document document) => Managers.GetValue(document, static owner => new Manager(owner));

    internal static void Configure(Document owner, Func<Document, bool> fullyActive, Action<Document> consumeHistory)
    {
        var manager = For(owner);
        manager.FullyActive = fullyActive;
        manager.ConsumeHistory = consumeHistory;
    }

    internal static void NotifyActivation(Document owner) => For(owner).Step(ActionKind.Activate);

    internal static bool FullyActive(Document owner)
        => Managers.TryGetValue(owner, out var manager) ? manager.Active : !owner.WindowDiscarded;

    internal static void ConsumeHistoryActivation(Document owner)
    {
        if (Managers.TryGetValue(owner, out var manager))
        {
            manager.Step(ActionKind.Consume);
        }
    }

    internal static bool Process(Document owner, Action<EventTarget, Event> dispatch)
        => Managers.TryGetValue(owner, out var manager) && manager.Process(dispatch);

    private bool Active => _group is not null && (Enabled?.Invoke() ?? true) && _manager.Active;

    public void RequestClose() => Request(requireActivation: false, EventDispatch.Direct);

    internal bool Request(bool requireActivation, Action<EventTarget, Event> dispatch)
    {
        if (_runningCancel || !Active)
        {
            return true;
        }

        var cancelable = !requireActivation || _manager.Step(ActionKind.CanPrevent);
        bool proceed;
        _runningCancel = true;
        try
        {
            if (CancelAction is { } cancel)
            {
                proceed = cancel(cancelable, dispatch);
            }
            else
            {
                var e = new Event("cancel", new EventInit(Cancelable: cancelable)) { IsTrusted = true };
                dispatch(this, e);
                proceed = !e.DefaultPrevented;
            }
        }
        finally
        {
            _runningCancel = false;
        }
        if (!proceed)
        {
            _manager.Prevent();
            return false;
        }

        Close(dispatch);
        return true;
    }

    public void Close() => Close(EventDispatch.Direct);

    private void Close(Action<EventTarget, Event> dispatch)
    {
        if (!Active)
        {
            return;
        }

        Destroy();
        if (CloseAction is { } close)
        {
            close(dispatch);
        }
        else
        {
            dispatch(this, new Event("close") { IsTrusted = true });
        }
    }

    public void Destroy()
    {
        if (_group is not { } group)
        {
            return;
        }

        _group = null;
        _manager.Remove(this, group);
        OnDestroy?.Invoke();
        OnDestroy = null;
    }

    private enum ActionKind { Activate = 1, Establish, CanPrevent, Consume, Finish }

    private sealed class Manager(Document owner)
    {
        private readonly List<List<HtmlCloseWatcher>> _groups = [];
        // Allowed groups, next interaction grants a group, history activation, group count.
        private readonly int[] _state = [1, 1, 0, 0];

        public Func<Document, bool>? FullyActive { get; set; }
        public Action<Document>? ConsumeHistory { get; set; }
        public bool Active => FullyActive?.Invoke(owner) ?? !owner.WindowDiscarded;

        public List<HtmlCloseWatcher> Establish(HtmlCloseWatcher watcher)
        {
            if (Step(ActionKind.Establish))
            {
                _groups.Add([]);
            }
            var group = _groups[^1];
            group.Add(watcher);
            return group;
        }

        public void Remove(HtmlCloseWatcher watcher, List<HtmlCloseWatcher> group)
        {
            group.Remove(watcher);
            if (group.Count == 0)
            {
                _groups.Remove(group);
            }
        }

        public void Prevent()
        {
            Step(ActionKind.Consume);
            ConsumeHistory?.Invoke(owner);
        }

        public bool Process(Action<EventTarget, Event> dispatch)
        {
            var processed = false;
            if (_groups.Count != 0)
            {
                var snapshot = _groups[^1].ToArray();
                for (var i = snapshot.Length - 1; i >= 0; --i)
                {
                    var watcher = snapshot[i];
                    processed |= watcher.Enabled?.Invoke() ?? true;
                    if (!watcher.Request(requireActivation: true, dispatch))
                    {
                        break;
                    }
                }
            }

            Step(ActionKind.Finish);
            return processed;
        }

        public bool Step(ActionKind action)
        {
            _state[3] = _groups.Count;
#if STARLING_BLOOD_ENGINE
            if (Starling.Codecs.BloodNative.HtmlCloseWatcher((int)action, _state) is { } result)
            {
                return result;
            }
#endif
            switch (action)
            {
                case ActionKind.Activate:
                    if (_state[1] != 0 && _state[0] < int.MaxValue)
                    {
                        _state[0]++;
                    }
                    _state[1] = 0;
                    _state[2] = 1;
                    break;
                case ActionKind.Establish:
                    _state[1] = 1;
                    return _groups.Count < _state[0];
                case ActionKind.CanPrevent:
                    return _groups.Count < _state[0] && _state[2] != 0;
                case ActionKind.Consume:
                    _state[2] = 0;
                    break;
                case ActionKind.Finish:
                    _state[0] = Math.Max(1, _state[0] - 1);
                    break;
            }
            return true;
        }
    }
}
