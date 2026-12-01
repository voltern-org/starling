// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Layout.Box;

namespace Starling.Engine;

public sealed partial class PageSession
{
    private Element? _pointerTarget;

    public Task<PageState> ScrollToAsync(double x, double y, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            ValidatePoint(x, y);
            RequirePage().ScrollState.WriteRoot(x, y);
            return State();
        }, ct);

    public Task<PageState> ScrollAsync(double x, double y, double deltaX, double deltaY, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            ValidatePoint(x, y);
            ValidatePoint(deltaX, deltaY);
            var page = RequirePage();
            if (!ScrollController.TryScroll(page.ScrollState, Hit(x, y).Box, deltaX, deltaY, precise: true))
            {
                var root = page.ScrollState.Root;
                page.ScrollState.WriteRoot(root.OffsetX + deltaX, root.OffsetY + deltaY);
            }
            return State();
        }, ct);

    public Task<PageState> FocusAsync(string selector, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            Focus(First(selector));
            Relayout();
            return State();
        }, ct);

    public Task<PageState> MoveAsync(double x, double y, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            var target = Target(Hit(x, y).Box);
            if (target != _pointerTarget)
            {
                if (_pointerTarget is { } previous)
                {
                    Dispatch(previous, new MouseEvent("mouseout", new EventInit(Bubbles: true))
                    { ClientX = x, ClientY = y, RelatedTarget = target });
                }
                if (target is not null)
                {
                    Dispatch(target, new MouseEvent("mouseover", new EventInit(Bubbles: true))
                    { ClientX = x, ClientY = y, RelatedTarget = _pointerTarget });
                }
                _pointerTarget = target;
            }
            if (target is not null)
            {
                Dispatch(target, new MouseEvent("mousemove", new EventInit(Bubbles: true)) { ClientX = x, ClientY = y });
            }
            Relayout();
            return State();
        }, ct);

    public Task<Result<PageState, RenderError>> ClickAsync(double x, double y, CancellationToken ct = default)
        => RunAsync(() => ClickElementAsync(Target(Hit(x, y).Box), x, y, ct), ct);

    public Task<Result<PageState, RenderError>> ClickAsync(string selector, CancellationToken ct = default)
        => RunAsync(() => ClickElementAsync(First(selector), 0, 0, ct), ct);

    public Task<PageState> TypeTextAsync(string text, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(text);
            var target = RequirePage().Document.FocusedElement
                ?? throw new InvalidOperationException("No element is focused.");
            if (!HtmlFormControls.IsTextControl(target))
            {
                throw new InvalidOperationException("The focused element is not a text control.");
            }
            EditText(target, text, "insertText");
            Relayout();
            return State();
        }, ct);

    public Task<PageState> PressKeyAsync(string key, bool shift = false, bool ctrl = false,
        bool alt = false, bool meta = false, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            var page = RequirePage();
            EventTarget target = page.Document.FocusedElement ?? (EventTarget)page.Document;
            KeyboardEvent Key(string type) => new(type, new EventInit(Bubbles: true, Cancelable: true))
            { Key = key, ShiftKey = shift, CtrlKey = ctrl, AltKey = alt, MetaKey = meta };
            var down = Key("keydown");
            Dispatch(target, down);
            if (!down.DefaultPrevented && target is Element el && HtmlFormControls.IsTextControl(el)
                && !ctrl && !alt && !meta)
            {
                if (key == "Backspace")
                {
                    EditText(el, "", "deleteContentBackward");
                }
                else if (key == "Delete")
                {
                    EditText(el, "", "deleteContentForward");
                }
                else if (key.Length == 1)
                {
                    EditText(el, key, "insertText");
                }
                else if (key == "Enter" && el.LocalName == "textarea")
                {
                    EditText(el, "\n", "insertLineBreak");
                }
            }
            Dispatch(target, Key("keyup"));
            Relayout();
            return State();
        }, ct);

    private async Task<Result<PageState, RenderError>> ClickElementAsync(Element? target, double x, double y, CancellationToken ct)
    {
        if (target is null || target.HasAttribute("disabled"))
        {
            return Result<PageState, RenderError>.Ok(State());
        }
        var down = new MouseEvent("mousedown", new EventInit(Bubbles: true, Cancelable: true)) { ClientX = x, ClientY = y };
        Dispatch(target, down);
        if (!down.DefaultPrevented && (HtmlFormControls.IsFormControl(target) || target.HasAttribute("tabindex")))
        {
            Focus(target);
        }
        Dispatch(target, new MouseEvent("mouseup", new EventInit(Bubbles: true, Cancelable: true)) { ClientX = x, ClientY = y });
        var click = new MouseEvent("click", new EventInit(Bubbles: true, Cancelable: true)) { ClientX = x, ClientY = y };
        Dispatch(target, click);
        if (!click.DefaultPrevented)
        {
            for (var anchor = target; anchor is not null; anchor = anchor.ParentElement)
            {
                if (anchor.LocalName == "a" && anchor.GetAttribute("href") is { } href)
                {
                    var url = LinkResolver.Resolve(href, RequirePage().Url);
                    if (url is not null)
                    {
                        return await LoadAsync(url, 0, reload: false, ct).ConfigureAwait(false);
                    }
                    break;
                }
            }
        }
        Relayout();
        return Result<PageState, RenderError>.Ok(State());
    }

    private void Focus(Element target)
    {
        var doc = RequirePage().Document;
        if (target.HasAttribute("disabled") || doc.FocusedElement == target)
        {
            return;
        }
        var old = doc.FocusedElement;
        doc.FocusedElement = target;
        if (old is not null)
        {
            Dispatch(old, new FocusEvent("blur") { RelatedTarget = target });
            Dispatch(old, new FocusEvent("focusout", new EventInit(Bubbles: true)) { RelatedTarget = target });
        }
        if (HtmlFormControls.IsTextControl(target))
        {
            var end = HtmlFormControls.Value(target).Length;
            HtmlFormControls.SetSelectionRange(target, end, end, "none");
        }
        Dispatch(target, new FocusEvent("focus") { RelatedTarget = old });
        Dispatch(target, new FocusEvent("focusin", new EventInit(Bubbles: true)) { RelatedTarget = old });
    }

    private void EditText(Element target, string text, string inputType)
    {
        if (target.HasAttribute("readonly") || target.HasAttribute("disabled"))
        {
            return;
        }
        var before = new InputEvent("beforeinput", new EventInit(Bubbles: true, Cancelable: true))
        { Data = text.Length == 0 ? null : text, InputType = inputType };
        Dispatch(target, before);
        if (before.DefaultPrevented)
        {
            return;
        }
        var value = HtmlFormControls.Value(target);
        var start = Math.Clamp(target.SelectionStart, 0, value.Length);
        var end = Math.Clamp(target.SelectionEnd, start, value.Length);
        if (start == end && inputType == "deleteContentBackward" && start > 0)
        {
            start--;
            if (start > 0 && char.IsLowSurrogate(value[start]) && char.IsHighSurrogate(value[start - 1]))
            {
                start--;
            }
        }
        else if (start == end && inputType == "deleteContentForward" && end < value.Length)
        {
            end++;
            if (end < value.Length && char.IsHighSurrogate(value[end - 1]) && char.IsLowSurrogate(value[end]))
            {
                end++;
            }
        }
        HtmlFormControls.SetValue(target, string.Concat(value.AsSpan(0, start), text, value.AsSpan(end)));
        HtmlFormControls.SetSelectionRange(target, start + text.Length, start + text.Length, "none");
        Dispatch(target, new InputEvent("input", new EventInit(Bubbles: true)) { Data = before.Data, InputType = inputType });
    }

    private void Dispatch(EventTarget target, Event evt)
    {
        if (RequirePage().Scripting is { } scripting)
        {
            scripting.DispatchEvent(target, evt);
        }
        else
        {
            target.DispatchEvent(evt);
        }
    }

    private BoxHitTester.HitResult Hit(double x, double y)
    {
        ValidatePoint(x, y);
        var page = RequirePage();
        var scroll = page.ScrollState.Root;
        return BoxHitTester.HitTest(page.Root, x + scroll.OffsetX, y + scroll.OffsetY,
            scroll.OffsetX, scroll.OffsetY, page.ScrollOffsetLookup, page.StickyShiftLookup);
    }

    private static Element? Target(Box? box)
    {
        for (; box is not null; box = box.Parent)
        {
            if (box.Element is { } element)
            {
                return element;
            }
        }
        return null;
    }

    private static void ValidatePoint(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(x), "Coordinates must be finite.");
        }
    }
}
