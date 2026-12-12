// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Dom.Events;
using Starling.Engine;
using Starling.Js.Hosting;
using Starling.Net;

namespace Starling.Headless.Browse;

/// <summary>
/// Drives one live page in a <see cref="BrowserSession"/> with its JavaScript
/// realm kept running, and turns it into an accessibility outline. Row indexes
/// refer to the outline most recently returned. Every call that changes the
/// page returns its outline as it is afterwards.
/// </summary>
internal sealed class PageDriver : IDisposable
{
    // Page scripts get this many frames after each load or action to run timers,
    // microtasks and fetch completions before the outline is taken.
    private const int SettleFrames = 12;

    // Keys arrive faster than whole settles, so they give scripts fewer frames.
    private const int KeySettleFrames = 2;
    private const int FrameMs = 16;
    private const double LinePixels = 80;

    // A page scroll keeps this much of the previous viewport in view.
    private const double PageOverlap = 0.1;

    private readonly BrowserSession _session;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Page time only advances while the driver pumps, so timers do not pile up
    // while the user reads the outline.
    private readonly Stopwatch _scriptClock = new();
    private PageScripting? _clockOwner;

    private PageFrame _frame = PageFrame.Unscaled(new ViewportSize(1280, 800));
    private RenderOptions _options;
    private OpenPage? _open;

    // Click activation reports the link or form submission it starts here, and the driver loads it after dispatch.
    private Document? _activationDocument;
    private Navigation? _pendingNavigation;

    // The input of the open page's document. It outlives relayouts, so held buttons and press targets carry over.
    private PageInput? _input;
    private Document? _inputDocument;

    // The CLI has no session clipboard of its own, so copy and paste keys share one for the driver's life.
    private readonly SessionClipboard _clipboard = new();

    // The clipboard change that TakeCopiedText last reported, or that a paste made.
    private long _clipboardSeen;

    // Page time stands still between actions, so double clicks and type-ahead runs are timed on the user's clock.
    private readonly Stopwatch _userClock = Stopwatch.StartNew();

    private readonly ViewportEditing _editing = new();

    public PageDriver(ILoggerFactory loggerFactory, LocalFileAccess localFiles)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(localFiles);
        _session = new BrowserSession(loggerFactory);
        _options = new RenderOptions(new ViewportSize(1280, 800), 16f) { LocalFiles = localFiles };
    }

    public bool HasPage => _open is not null;

    public Task<DriveResult> OpenAsync(string url, CancellationToken ct)
        => GatedAsync(() => NavigateAsync(url, ct), ct);

    public Task<DriveResult> BackAsync(CancellationToken ct)
        => GatedAsync(() => _session.History.CanGoBack
            ? LoadAsync(
                onFirstPaint => _session.BackInteractiveAsync(_options, ct, onFirstPaint),
                undoHistory: () => _session.History.Forward(),
                ct)
            : Task.FromResult<DriveResult>(new DriveResult.Failed("There is no previous page.")), ct);

    public Task<DriveResult> ForwardAsync(CancellationToken ct)
        => GatedAsync(() => _session.History.CanGoForward
            ? LoadAsync(
                onFirstPaint => _session.ForwardInteractiveAsync(_options, ct, onFirstPaint),
                undoHistory: () => _session.History.Back(),
                ct)
            : Task.FromResult<DriveResult>(new DriveResult.Failed("There is no next page.")), ct);

    public Task<DriveResult> ReloadAsync(CancellationToken ct)
        => GatedAsync(() => _session.History.Current is null
            ? Task.FromResult<DriveResult>(new DriveResult.Failed("No page is open."))
            : LoadAsync(
                onFirstPaint => _session.ReloadInteractiveAsync(_options, ct, onFirstPaint),
                undoHistory: null,
                ct), ct);

    /// <summary>Follows a link, presses a button, or toggles a checkbox or radio button.</summary>
    public Task<DriveResult> ActivateAsync(int row, CancellationToken ct)
        => GatedAsync(() => ActivateCoreAsync(row, ct), ct);

    /// <summary>Replaces the text of a <see cref="RowKind.Field"/> row.</summary>
    public Task<DriveResult> SetTextAsync(int row, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        return GatedAsync(() => SetTextCoreAsync(row, text, ct), ct);
    }

    /// <summary>
    /// Sets the viewport the page lays out in, its device scale and the size of
    /// its pictures, now and for later loads. Returns null when no page is open
    /// or the frame is unchanged.
    /// </summary>
    public Task<DriveResult?> ResizeAsync(PageFrame frame, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return GatedAsync(() => ResizeCoreAsync(frame, ct), ct);
    }

    /// <summary>Presses the primary button, which moves focus and starts a selection.</summary>
    public Task<DriveResult> PressAsync(ViewportPoint point, EventModifiers modifiers, CancellationToken ct)
        => GatedAsync(() => PressCoreAsync(point, modifiers, ct), ct);

    /// <summary>Releases the primary button, then follows the link or sends the form its click activates.</summary>
    public Task<DriveResult> ReleaseAsync(ViewportPoint point, CancellationToken ct)
        => GatedAsync(() => ReleaseCoreAsync(point, ct), ct);

    /// <summary>Moves the pointer, which extends a selection while the button is held. Returns null when the DOM did
    /// not change.</summary>
    public Task<DriveResult?> HoverAsync(ViewportPoint point, CancellationToken ct)
        => GatedAsync(() => HoverCoreAsync(point, ct), ct);

    /// <summary>Presses each key in turn, then follows the link or sends the form a key activates. Keys after one
    /// that starts a navigation are dropped.</summary>
    public Task<DriveResult> PressKeysAsync(IReadOnlyList<PageKey> keys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return GatedAsync(() => PressKeysCoreAsync(keys, ct), ct);
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard and presses the paste key.</summary>
    public Task<DriveResult> PasteAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        return GatedAsync(() => PasteCoreAsync(text, ct), ct);
    }

    /// <summary>Presses the copy key, which copies the selection unless the page cancels it.</summary>
    public Task<DriveResult> CopyAsync(CancellationToken ct)
        => GatedAsync(() => PressKeysCoreAsync([new PageKey("c", ShortcutModifier)], ct), ct);

    /// <summary>Focuses the element of a row as the keyboard would.</summary>
    public Task<DriveResult> FocusAsync(int row, CancellationToken ct)
        => GatedAsync(() => FocusCoreAsync(row, ct), ct);

    /// <summary>
    /// The clipboard's text when the page has written to the clipboard since the last call, else null. A paste
    /// through <see cref="PasteAsync"/> does not count as a write.
    /// </summary>
    public string? TakeCopiedText()
    {
        var count = _clipboard.ChangeCount;
        if (count == _clipboardSeen)
        {
            return null;
        }

        _clipboardSeen = count;
        return _clipboard.ReadText();
    }

    // The modifier of the platform's copy, cut and paste shortcuts, which pages check for.
    private static EventModifiers ShortcutModifier => OperatingSystem.IsMacOS() ? EventModifiers.Meta : EventModifiers.Control;

    /// <summary>Returns null when no page is open.</summary>
    public async Task<PagePicture?> PictureAsync(PictureScroll scroll, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scroll);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_open is not { } open)
            {
                return null;
            }

            var page = open.Page;
            var root = page.ScrollState.Root;
            var target = Math.Clamp(ScrollTarget(open.Outline, scroll, root.OffsetY, page.Viewport.Height), 0, root.MaxOffsetY);
            page.ScrollState.WriteRoot(root.OffsetX, target);

            // A picture is a rendering opportunity: the page runs a frame for the scroll, and takes up finished loads.
            if (await PumpAsync(page, settleFrames: 0, ct).ConfigureAwait(false)
                || page.Document.LayoutInvalidationVersion != open.LaidOutVersion || page.ResourcesChangedSinceLayout)
            {
                page = (await SettleAsync(open, domChanged: true, settleFrames: 0, ct).ConfigureAwait(false)).Page;
            }

            var frame = _frame;
            using var bitmap = _session.RenderViewport(page, (float)frame.Scale, _editing, ScrollbarMode.Overlay);
            var width = Math.Min(frame.PictureWidth, bitmap.Width);
            var height = Math.Min(frame.PictureHeight, bitmap.Height);
            return new PagePicture(Rows(bitmap.Rgba, bitmap.Width, width, height), width, height, frame.Scale);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _open?.Page.Dispose();
        _open = null;
        _session.Dispose();
        _gate.Dispose();
    }

    private static double ScrollTarget(BuiltOutline outline, PictureScroll scroll, double current, double viewportHeight)
    {
        switch (scroll)
        {
            case PictureScroll.Stay:
                return current;
            case PictureScroll.Lines lines:
                return current + (lines.Count * LinePixels);
            case PictureScroll.Pages pages:
                return current + (pages.Count * viewportHeight * (1 - PageOverlap));
            case PictureScroll.Top:
                return 0;
            case PictureScroll.Bottom:
                return double.MaxValue;
            case PictureScroll.ToRow toRow:
                if ((uint)toRow.Row >= (uint)outline.Rows.Count)
                {
                    return current;
                }

                var bounds = outline.Rows[toRow.Row].Bounds;
                var visible = bounds.Y >= current && bounds.Y + bounds.Height <= current + viewportHeight;
                return visible ? current : bounds.Y - (viewportHeight / 3);
            default:
                throw new InvalidOperationException($"Unknown scroll {scroll}.");
        }
    }

    private async Task<T> GatedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DriveResult> LoadAsync(
        Func<Action<LaidOutPage>, Task<Result<LaidOutPage, RenderError>>> load,
        Action? undoHistory,
        CancellationToken ct)
    {
        // A non-null first-paint sink selects the engine path that keeps the page's
        // JavaScript realm alive. The first-paint page is ours to dispose when the
        // engine returns a reflowed successor instead.
        LaidOutPage? firstPaint = null;
        Result<LaidOutPage, RenderError> result;
        try
        {
            result = await load(page => firstPaint = page).ConfigureAwait(false);
        }
        catch
        {
            firstPaint?.Dispose();
            undoHistory?.Invoke();
            throw;
        }

        if (result.IsErr)
        {
            firstPaint?.Dispose();
            undoHistory?.Invoke();
            return new DriveResult.Failed(result.Error.Message);
        }

        var loaded = result.Value;
        if (firstPaint is not null && !ReferenceEquals(firstPaint, loaded))
        {
            firstPaint.Dispose();
        }

        _open?.Page.Dispose();
        _open = null;
        return Loaded(await SettleAsync(loaded, loaded.Document.LayoutInvalidationVersion, false, SettleFrames, ct).ConfigureAwait(false));
    }

    private async Task<DriveResult> ActivateCoreAsync(int row, CancellationToken ct)
    {
        if (Row(row) is not { } found)
        {
            return NoSuchRow(row);
        }

        var (open, target) = found;
        if (target.Row.Kind is not (RowKind.Link or RowKind.Button or RowKind.Toggle))
        {
            return new DriveResult.Failed($"Row {row} cannot be activated.");
        }

        if (target.Element.HasAttribute("disabled"))
        {
            return new DriveResult.Failed($"Row {row} is disabled.");
        }

        var document = WatchClick(open.Page.Document);
        var before = document.MutationVersion;
        var click = Input(open).Activate(target.Element);
        return await AfterClickAsync(open, target.Element, click, document.MutationVersion != before, ct).ConfigureAwait(false);
    }

    private async Task<DriveResult> AfterClickAsync(OpenPage open, Element activated, PointerEvent? click, bool domChanged,
        CancellationToken ct)
    {
        var navigation = _pendingNavigation;
        _pendingNavigation = null;
        switch (navigation)
        {
            case Navigation.Link link:
                return await FollowAsync(open, link, domChanged, ct).ConfigureAwait(false);
            case Navigation.Submit submit:
                return await SubmitAsync(open.Page, submit.Form, submit.Submitter, ct).ConfigureAwait(false);
        }

        if (click is not { DefaultPrevented: true } && UnsentFormProblem(activated) is { } problem)
        {
            return new DriveResult.Failed($"Form not sent: {problem}");
        }

        return Loaded(await SettleAsync(open, domChanged, SettleFrames, ct).ConfigureAwait(false));
    }

    // The painted bitmap goes back to the painter, so the picture keeps its own copy.
    private static byte[] Rows(byte[] rgba, int sourceWidth, int width, int height)
    {
        var rows = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(rgba, row * sourceWidth * 4, rows, row * width * 4, width * 4);
        }

        return rows;
    }

    private async Task<DriveResult?> ResizeCoreAsync(PageFrame frame, CancellationToken ct)
    {
        if (frame == _frame)
        {
            return null;
        }

        _frame = frame;
        _options = _options with { Viewport = frame.Viewport, DeviceScaleFactor = frame.Scale };
        if (_open is not { } open)
        {
            return null;
        }

        var successor = _session.RelayoutCurrent(open.Page, _options);
        open.Page.Dispose();
        _open = null;
        successor.Scripting?.Resize(frame.Viewport.Width, frame.Viewport.Height);
        var settled = await SettleAsync(successor, successor.Document.LayoutInvalidationVersion, false, SettleFrames, ct)
            .ConfigureAwait(false);
        return Loaded(settled);
    }

    private async Task<DriveResult> PressCoreAsync(ViewportPoint point, EventModifiers modifiers, CancellationToken ct)
    {
        if (_open is not { } open)
        {
            return new DriveResult.Failed("No page is open.");
        }

        var document = open.Page.Document;
        var before = document.MutationVersion;
        Input(open).Press(Pointer(point) with { Modifiers = modifiers });

        // A press moves focus and the selection, which need a new picture but not the frames that a click gets.
        return Loaded(await SettleAsync(_open ?? open, document.MutationVersion != before, settleFrames: 0, ct).ConfigureAwait(false));
    }

    private async Task<DriveResult> ReleaseCoreAsync(ViewportPoint point, CancellationToken ct)
    {
        if (_open is not { } open)
        {
            return new DriveResult.Failed("No page is open.");
        }

        var document = WatchClick(open.Page.Document);
        var before = document.MutationVersion;
        var click = Input(open).Release(Pointer(point));
        var domChanged = document.MutationVersion != before;
        open = _open ?? open;
        return click?.Target is Element target
            ? await AfterClickAsync(open, target, click, domChanged, ct).ConfigureAwait(false)
            : Loaded(await SettleAsync(open, domChanged, SettleFrames, ct).ConfigureAwait(false));
    }

    private async Task<DriveResult> PressKeysCoreAsync(IReadOnlyList<PageKey> keys, CancellationToken ct)
    {
        if (_open is not { } open)
        {
            return new DriveResult.Failed("No page is open.");
        }

        var document = WatchClick(open.Page.Document);
        var before = document.MutationVersion;
        var input = Input(open);
        foreach (var key in keys)
        {
            LayOutAgainIfChanged();
            input.PressKey(key.Key, key.Modifiers);
            if (_pendingNavigation is not null)
            {
                break;
            }
        }

        return await AfterKeysAsync(open, document.MutationVersion != before, ct).ConfigureAwait(false);
    }

    // Caret moves measure the layout, so a key after an edit in the same batch needs the text that edit made.
    private void LayOutAgainIfChanged()
    {
        if (_open is not { } open || open.Page.Document.LayoutInvalidationVersion == open.LaidOutVersion)
        {
            return;
        }

        var successor = _session.RelayoutCurrent(open.Page, _options);
        open.Page.Dispose();
        _open = open with { Page = successor, LaidOutVersion = successor.Document.LayoutInvalidationVersion };
    }

    private async Task<DriveResult> PasteCoreAsync(string text, CancellationToken ct)
    {
        if (_open is not { } open)
        {
            return new DriveResult.Failed("No page is open.");
        }

        _clipboard.WriteText(text);
        _clipboardSeen = _clipboard.ChangeCount;
        var document = WatchClick(open.Page.Document);
        var before = document.MutationVersion;
        Input(open).PressKey("v", ShortcutModifier);
        return await AfterKeysAsync(open, document.MutationVersion != before, ct).ConfigureAwait(false);
    }

    private async Task<DriveResult> AfterKeysAsync(OpenPage open, bool domChanged, CancellationToken ct)
    {
        open = _open ?? open;
        var navigation = _pendingNavigation;
        _pendingNavigation = null;
        return navigation switch
        {
            Navigation.Link link => await FollowAsync(open, link, domChanged, ct).ConfigureAwait(false),
            Navigation.Submit submit => await SubmitAsync(open.Page, submit.Form, submit.Submitter, ct).ConfigureAwait(false),
            _ => Loaded(await SettleAsync(open, domChanged, KeySettleFrames, ct).ConfigureAwait(false)),
        };
    }

    private async Task<DriveResult> FocusCoreAsync(int row, CancellationToken ct)
    {
        if (Row(row) is not { } found)
        {
            return NoSuchRow(row);
        }

        var (open, target) = found;
        var document = open.Page.Document;
        var before = document.MutationVersion;
        Input(open).Focus(target.Element, FocusTrigger.Keyboard);
        return Loaded(await SettleAsync(_open ?? open, document.MutationVersion != before, settleFrames: 0, ct).ConfigureAwait(false));
    }

    private async Task<DriveResult?> HoverCoreAsync(ViewportPoint point, CancellationToken ct)
    {
        if (_open is not { } open)
        {
            return null;
        }

        var document = open.Page.Document;
        var before = document.MutationVersion;
        Input(open).Move(Pointer(point));
        var domChanged = document.MutationVersion != before;
        open = _open ?? open;

        // Pointer moves arrive many times a second, so they skip the settle frames.
        return domChanged ? Loaded(await SettleAsync(open, domChanged, settleFrames: 0, ct).ConfigureAwait(false)) : null;
    }

    private static Element? HitElement(LaidOutPage page, ViewportPoint point)
    {
        var scroll = page.ScrollState.Root;
        var hit = BoxHitTester.HitTest(
            page.Root,
            point.X + scroll.OffsetX,
            point.Y + scroll.OffsetY,
            scroll.OffsetX,
            scroll.OffsetY,
            page.ScrollOffsetLookup,
            page.StickyShiftLookup,
            static box => box.Style,
            index: null);
        for (var box = hit.Box; box is not null; box = box.Parent)
        {
            if ((box.BackdropOf ?? box.Element) is { } element)
            {
                return element;
            }
        }

        return null;
    }

    private static PointerInput Pointer(ViewportPoint point) => new(point.X, point.Y, MouseButton.Primary, EventModifiers.None);

    private PageInput Input(OpenPage open)
    {
        if (_input is null || !ReferenceEquals(_inputDocument, open.Page.Document))
        {
            _inputDocument = open.Page.Document;
            _input = new PageInput(CurrentPage, (x, y) => HitElement(CurrentPage(), new ViewportPoint(x, y)),
                static box => box.Style, CurrentPage,
                () => _userClock.ElapsedMilliseconds, static _ => { }, _editing.ControlScrollX, _clipboard);
        }

        return _input;
    }

    private LaidOutPage CurrentPage() => _open?.Page ?? throw new InvalidOperationException("No page is open.");

    private async Task<DriveResult> FollowAsync(OpenPage open, Navigation.Link link, bool domChanged, CancellationToken ct)
    {
        var href = link.Href;
        if (string.IsNullOrEmpty(href))
        {
            return Loaded(await SettleAsync(open, domChanged, SettleFrames, ct).ConfigureAwait(false));
        }

        if (open.Page.Document.ResolveUrl(href)?.ToString() is not { } resolved)
        {
            return new DriveResult.Failed($"Cannot resolve link \"{href}\".");
        }

        // The click handler has already run; a javascript: URL has nothing left to load.
        if (resolved.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return Loaded(await SettleAsync(open, domChanged, SettleFrames, ct).ConfigureAwait(false));
        }

        return await FollowLinkAsync(resolved, open.Page.InitiatorFor(link.Anchor), ct).ConfigureAwait(false);
    }

    private Task<DriveResult> NavigateAsync(string url, CancellationToken ct)
        => LoadNewEntryAsync(onFirstPaint => _session.NavigateInteractiveAsync(url, _options, ct, onFirstPaint), ct);

    private Task<DriveResult> FollowLinkAsync(string url, Js.Hosting.NavigationInitiator initiator, CancellationToken ct)
        => LoadNewEntryAsync(onFirstPaint => _session.FollowInteractiveAsync(url, initiator, _options, onFirstPaint, ct), ct);

    private Task<DriveResult> PostAsync(string url, FormPost post, Js.Hosting.NavigationInitiator initiator, CancellationToken ct)
        => LoadNewEntryAsync(onFirstPaint => _session.PostInteractiveAsync(url, post, initiator, _options, onFirstPaint, ct), ct);

    private Task<DriveResult> LoadNewEntryAsync(
        Func<Action<LaidOutPage>, Task<Result<LaidOutPage, RenderError>>> load,
        CancellationToken ct)
    {
        // The session records the URL at first paint, before the load finishes;
        // a load that then fails must not leave history pointing past the page shown.
        var history = _session.History;
        var index = history.Index;
        return LoadAsync(
            load,
            undoHistory: () =>
            {
                if (history.Index > index && history.CanGoBack)
                {
                    history.Back();
                }
            },
            ct);
    }

    private async Task<DriveResult> SubmitAsync(LaidOutPage page, Element form, Element submitter, CancellationToken ct) =>
        FormSubmission.Build(form, submitter) switch
        {
            FormSubmission.Navigate navigate => await FollowLinkAsync(navigate.Url, page.InitiatorFor(form), ct).ConfigureAwait(false),
            FormSubmission.Post post => await PostAsync(post.Url, post.Body, page.InitiatorFor(form), ct).ConfigureAwait(false),
            FormSubmission.Refused refused => new DriveResult.Failed($"Form not sent: {refused.Reason}"),
            var other => throw new InvalidOperationException($"Unknown submission {other}."),
        };

    // Click activation already fired invalid at the failing controls. This names the first one for the user,
    // or says that a dialog-method form had no dialog to close.

    private static string? UnsentFormProblem(Element activated)
    {
        Element? submitter = null;
        for (var element = activated; element is not null; element = element.ParentElement)
        {
            if (element.LocalName is "button" or "input")
            {
                submitter = element;
                break;
            }
        }

        if (submitter is null || submitter.HasAttribute("disabled")
            || HtmlFormControls.InputType(submitter) is not ("submit" or "image")
            || HtmlFormControls.FormOwner(submitter) is not { } form
            || submitter.HasAttribute("formnovalidate") || form.HasAttribute("novalidate"))
        {
            return null;
        }

        foreach (var control in HtmlFormControls.FormControls(form))
        {
            if (!HtmlFormControls.Validity(control).Valid)
            {
                var message = HtmlFormControls.ValidationMessage(control);
                return message.Length > 0 ? message : "a field is invalid.";
            }
        }

        // A dialog-method form closes its dialog ancestor and sends nothing.
        // Without one, the submission does nothing at all.
        return HtmlDialog.IsDialogSubmission(form, submitter) && HtmlDialog.FormDialog(form) is null
            ? "the form has no dialog to close."
            : null;
    }

    private async Task<DriveResult> SetTextCoreAsync(int row, string text, CancellationToken ct)
    {
        if (Row(row) is not { } found)
        {
            return NoSuchRow(row);
        }

        var (open, field) = found;
        if (field.Row.Kind is not RowKind.Field)
        {
            return new DriveResult.Failed($"Row {row} is not a text field.");
        }

        if (field.Element.HasAttribute("disabled") || field.Element.HasAttribute("readonly"))
        {
            return new DriveResult.Failed($"Row {row} is read-only.");
        }

        var input = Input(open);
        input.Focus(field.Element, FocusTrigger.Keyboard);
        HtmlTextEditing.ReplaceValueFromUser(field.Element, text, input.Dispatch);
        HtmlTextEditing.CommitChange(field.Element, input.Dispatch);
        return Loaded(await SettleAsync(open, true, SettleFrames, ct).ConfigureAwait(false));
    }

    private Task<OpenPage> SettleAsync(OpenPage open, bool domChanged, int settleFrames, CancellationToken ct)
        => SettleAsync(open.Page, open.LaidOutVersion, domChanged, settleFrames, ct);

    /// <summary>
    /// Pumps the page's event loop, loads the documents the page navigated to, lays
    /// the page shown out again if its DOM changed, and makes it the open page with a
    /// fresh outline.
    /// </summary>
    private async Task<OpenPage> SettleAsync(
        LaidOutPage page,
        long laidOutVersion,
        bool domChanged,
        int settleFrames,
        CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            domChanged |= await PumpAsync(page, settleFrames, ct).ConfigureAwait(false);
            if (hop == PageSession.MaxPageNavigationsPerCall
                || await _session.FollowPageNavigationsAsync(page, _options, ct).ConfigureAwait(false) is not { IsOk: true } followed)
            {
                break;
            }

            // A failed navigation keeps the page; a loaded one replaces it.
            if (ReferenceEquals(_open?.Page, page))
            {
                _open = null;
            }

            page.Dispose();
            page = followed.Value;
            laidOutVersion = page.Document.LayoutInvalidationVersion;
            domChanged = false;
        }

        if (domChanged || page.Document.LayoutInvalidationVersion != laidOutVersion || page.ResourcesChangedSinceLayout)
        {
            var successor = _session.RelayoutCurrent(page, _options);
            page.Dispose();
            page = successor;
            laidOutVersion = page.Document.LayoutInvalidationVersion;
        }

        var open = new OpenPage(page, laidOutVersion, OutlineBuilder.Build(page));
        _open = open;

        // Content may have moved under a still pointer. The boundary events it fires can change the page again; a
        // second pass finds the same element under the pointer and fires none.
        if (_input is { } input && ReferenceEquals(_inputDocument, page.Document))
        {
            var before = page.Document.MutationVersion;
            if (input.RehoverAtPointer() && page.Document.MutationVersion != before)
            {
                return await SettleAsync(page, laidOutVersion, domChanged: true, settleFrames: 0, ct).ConfigureAwait(false);
            }
        }

        return open;
    }

    // Runs the page's script tasks for settleFrames frames. True when the DOM changed.
    private async Task<bool> PumpAsync(LaidOutPage page, int settleFrames, CancellationToken ct)
    {
        var domChanged = false;
        if (page.Scripting is { } scripting)
        {
            if (!ReferenceEquals(scripting, _clockOwner))
            {
                _clockOwner = scripting;
                _scriptClock.Reset();
            }

            _scriptClock.Start();
            try
            {
                domChanged |= scripting.PumpFrame(_scriptClock.ElapsedMilliseconds, page.Viewport.Height);
                for (var i = 0; i < settleFrames; i++)
                {
                    await Task.Delay(FrameMs, ct).ConfigureAwait(false);
                    domChanged |= scripting.PumpFrame(_scriptClock.ElapsedMilliseconds, page.Viewport.Height);
                }
            }
            catch (OperationCanceledException)
            {
                // The page or DOM has already changed, so cancelling only cuts the
                // settle short; the rows must still be rebuilt to match the page.
            }
            finally
            {
                _scriptClock.Stop();
            }
        }

        return domChanged;
    }

    private (OpenPage Open, BuiltRow Row)? Row(int row)
    {
        if (_open is not { } open || (uint)row >= (uint)open.Outline.Rows.Count)
        {
            return null;
        }

        return (open, open.Outline.Rows[row]);
    }

    private DriveResult.Failed NoSuchRow(int row)
        => new(_open is null ? "No page is open." : $"Row {row} does not exist.");

    private static DriveResult.Loaded Loaded(OpenPage open) => new(open.Outline.Outline, TakesText(open.Page.Document));

    private static bool TakesText(Document document) =>
        document.FocusedElement is { } focused && HtmlFormControls.IsTextControl(focused)
        || EditingHost.ForInput(document) is not null;

    // Click activation reports the navigation it starts to the driver, which loads it after the click.
    private Document WatchClick(Document document)
    {
        WatchActivation(document);
        _pendingNavigation = null;
        return document;
    }

    private void WatchActivation(Document document)
    {
        if (ReferenceEquals(_activationDocument, document))
        {
            return;
        }

        _activationDocument = document;
        var scripted = HtmlActivation.GetHyperlinkHandler(document);
        HtmlActivation.SetHyperlinkHandler(document, (anchor, href, userInvolved) =>
        {
            if (scripted?.Invoke(anchor, href, userInvolved) == true)
            {
                return true;
            }

            _pendingNavigation = new Navigation.Link(href, anchor);
            return true;
        });
        var scriptedSubmission = HtmlActivation.GetFormSubmissionHandler(document);
        HtmlActivation.SetFormSubmissionHandler(document, (form, submitter, userInvolved) =>
        {
            if (scriptedSubmission?.Invoke(form, submitter, userInvolved) == true)
            {
                return true;
            }

            _pendingNavigation = new Navigation.Submit(form, submitter);
            return true;
        });
    }

    private abstract record Navigation
    {
        private Navigation()
        {
        }

        public sealed record Link(string Href, Element Anchor) : Navigation;

        public sealed record Submit(Element Form, Element Submitter) : Navigation;
    }

    /// <summary>The page on screen, the version of its document it was laid out at, and its outline.</summary>
    private sealed record OpenPage(LaidOutPage Page, long LaidOutVersion, BuiltOutline Outline);
}
