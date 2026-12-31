// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>The Window member of the navigation API.</summary>
internal sealed record NavigationWindow(WindowNavigation Navigation);

internal sealed record NavigationUpdateCurrentEntryOptions(JsValue State);

/// <summary>HTML "user navigation involvement".</summary>
internal enum UserInvolvement
{
    None = 0,
    Activation,
    BrowserUI,
}

/// <summary>What a navigation request left for the host to do.</summary>
internal enum NavigationOutcome
{
    /// <summary>The document handled the navigation, or the page canceled it.</summary>
    Handled = 0,

    /// <summary>The navigation needs another document.</summary>
    CrossDocument,
}

/// <summary>Installs the navigation API (HTML "The navigation API") on a window realm.</summary>
public static class NavigationBinding
{
    /// <summary>Installs the interfaces and <c>window.navigation</c> for <paramref name="document"/>, whose
    /// session history entry is the current entry of <paramref name="state"/>'s history.</summary>
    public static WindowNavigation Install(JsRuntime runtime, Document document, WindowState state)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(state);
        var realm = runtime.Realm;
        AbortBinding.Install(realm);
        NavigationBindings.Install(realm);
        RegisterEventTarget<WindowNavigation>(realm);
        RegisterEventTarget<NavigationHistoryEntry>(realm);
        var navigation = new WindowNavigation(state.History, document, () => WindowBinding.IsActiveDocument(realm, document));
        NavigationBindings.Attach(new NavigationContext(realm, document, navigation, state));
        NavigationBindings.InstallWindow(realm, realm.GlobalObject, new NavigationWindow(navigation));
        return navigation;
    }

    private static void RegisterEventTarget<T>(JsRealm realm)
        where T : EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });
}

internal static partial class NavigationBindings
{
    private static readonly ConditionalWeakTable<WindowNavigation, NavigationContext> Contexts = [];
    private static readonly ConditionalWeakTable<Document, NavigationContext> DocumentContexts = [];

    internal static void Attach(NavigationContext context)
    {
        Contexts.AddOrUpdate(context.Navigation, context);
        DocumentContexts.AddOrUpdate(context.Document, context);
    }

    internal static NavigationContext? For(Document document) =>
        DocumentContexts.TryGetValue(document, out var context) ? context : null;

    private static NavigationContext Context(WindowNavigation navigation) =>
        Contexts.TryGetValue(navigation, out var context)
            ? context
            : throw new InvalidOperationException("The navigation API was not installed for this Navigation.");

    private static NavigationContext? ForRealm(JsRealm realm) => For(WindowBinding.AssociatedDocument(realm));

    private static partial JsValue NavigationEntries(JsRealm realm, WindowNavigation self, JsObject wrapper)
    {
        var context = Context(self);
        var items = new List<JsValue>();
        foreach (var entry in self.Entries())
        {
            items.Add(IdlInterfaces.Wrap(context.Realm, entry));
        }

        return NodeBindings.MakeArray(realm, items);
    }

    private static partial JsValue NavigationUpdateCurrentEntry(JsRealm realm, WindowNavigation self, JsObject wrapper,
        NavigationUpdateCurrentEntryOptions options)
    {
        var context = Context(self);
        if (self.CurrentEntry is not { } current)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The document has no current navigation history entry.");
        }

        var serialized = StructuredClone.Serialize(realm, options.State);
        self.History.SetNavigationState(current.SessionEntry.Id, serialized);
        context.Fire(self, new NavigationCurrentEntryChangeEvent("currententrychange", default, null, current));
        return JsValue.Undefined;
    }

    private static partial JsValue NavigationNavigate(JsRealm realm, WindowNavigation self, JsValue[] args)
    {
        var context = Context(self);
        var url = IdlMarshal.ToUsvString(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "NavigationNavigateOptions");
        var info = IdlMarshal.DictionaryMember(realm, options, "info");
        var history = HistoryBehavior(realm, IdlMarshal.DictionaryMember(realm, options, "history"));
        var state = IdlMarshal.DictionaryMember(realm, options, "state");
        return context.Run(() => context.NavigateFromApi(url, history, info, state));
    }

    private static partial JsValue NavigationReload(JsRealm realm, WindowNavigation self, JsValue[] args)
    {
        var context = Context(self);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "NavigationReloadOptions");
        var info = IdlMarshal.DictionaryMember(realm, options, "info");
        var state = IdlMarshal.DictionaryMember(realm, options, "state");
        return context.Run(() => context.ReloadFromApi(info, state));
    }

    private static partial JsValue NavigationTraverseTo(JsRealm realm, WindowNavigation self, JsValue[] args)
    {
        var context = Context(self);
        var key = IdlMarshal.ToDomString(realm, args[0]);
        var info = Info(realm, IdlMarshal.Argument(args, 1));
        if (self.CurrentEntry is null || self.FindByKey(key) is null)
        {
            return context.EarlyError("InvalidStateError", "No navigation history entry has this key.");
        }

        return context.Run(() => context.Traverse(key, info));
    }

    private static partial JsValue NavigationBack(JsRealm realm, WindowNavigation self, JsValue[] args) =>
        Step(realm, self, args, -1);

    private static partial JsValue NavigationForward(JsRealm realm, WindowNavigation self, JsValue[] args) =>
        Step(realm, self, args, 1);

    private static JsValue Step(JsRealm realm, WindowNavigation self, JsValue[] args, int delta)
    {
        var context = Context(self);
        var info = Info(realm, IdlMarshal.Argument(args, 0));
        var entries = self.Entries();
        var index = self.CurrentEntry is { } current ? self.IndexOf(current) : -1;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= entries.Count)
        {
            return context.EarlyError("InvalidStateError", delta < 0 ? "There is no previous entry." : "There is no next entry.");
        }

        return context.Run(() => context.Traverse(entries[target].Key, info));
    }

    private static partial JsValue NavigationHistoryEntryGetState(JsRealm realm, NavigationHistoryEntry self, JsObject wrapper) =>
        self.State is { } state ? StructuredClone.Deserialize(((IdlInterfaces.PlatformObject)wrapper).Realm, state) : JsValue.Undefined;

    private static readonly ConditionalWeakTable<NavigationTransition, TransitionPromises> Transitions = [];

    internal sealed record TransitionPromises(JsPromise Committed, JsPromise Finished);

    internal static void Track(NavigationTransition transition, TransitionPromises promises) => Transitions.AddOrUpdate(transition, promises);

    internal static TransitionPromises Promises(NavigationTransition transition) =>
        Transitions.TryGetValue(transition, out var promises) ? promises : throw new InvalidOperationException("The transition has no promises.");

    private static partial JsValue NavigationTransitionCommitted(JsRealm realm, NavigationTransition self, JsObject wrapper) =>
        JsValue.Object(Promises(self).Committed);

    private static partial JsValue NavigationTransitionFinished(JsRealm realm, NavigationTransition self, JsObject wrapper) =>
        JsValue.Object(Promises(self).Finished);

    private static readonly ConditionalWeakTable<NavigateEvent, NavigateEventScript> Scripts = [];

    internal static void Track(NavigateEvent navigateEvent, NavigateEventScript script) => Scripts.AddOrUpdate(navigateEvent, script);

    internal static NavigateEventScript Script(NavigateEvent navigateEvent) =>
        Scripts.TryGetValue(navigateEvent, out var script) ? script : throw new InvalidOperationException("The event has no script state.");

    private static partial JsValue NavigateEventSignal(JsRealm realm, NavigateEvent self, JsObject wrapper) =>
        JsValue.Object(Script(self).Signal);

    private static partial JsValue NavigateEventInfo(JsRealm realm, NavigateEvent self, JsObject wrapper) => Script(self).Info;

    private static partial JsValue NavigateEventIntercept(JsRealm realm, NavigateEvent self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "NavigationInterceptOptions");
        var focusReset = Enum(realm, IdlMarshal.DictionaryMember(realm, options, "focusReset"), "NavigationFocusReset",
            static value => value switch
            {
                "after-transition" => NavigationFocusReset.AfterTransition,
                "manual" => NavigationFocusReset.Manual,
                _ => (NavigationFocusReset?)null,
            });
        var handler = Callback(realm, IdlMarshal.DictionaryMember(realm, options, "handler"), "handler");
        var precommitHandler = Callback(realm, IdlMarshal.DictionaryMember(realm, options, "precommitHandler"), "precommitHandler");
        var scroll = Enum(realm, IdlMarshal.DictionaryMember(realm, options, "scroll"), "NavigationScrollBehavior",
            static value => value switch
            {
                "after-transition" => NavigationScrollBehavior.AfterTransition,
                "manual" => NavigationScrollBehavior.Manual,
                _ => (NavigationScrollBehavior?)null,
            });

        var script = Script(self);
        SharedChecks(realm, self, script);
        if (!self.CanIntercept)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "This navigation cannot be intercepted.");
        }

        if (!self.IsBeingDispatched)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "intercept() must be called while the navigate event is dispatched.");
        }

        if (precommitHandler is { } precommit)
        {
            if (!self.Cancelable)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "A navigation that cannot be canceled has no precommit handlers.");
            }

            script.PrecommitHandlers.Add(precommit);
        }

        self.InterceptionState = NavigationInterceptionState.Intercepted;
        if (handler is { } value)
        {
            script.Handlers.Add(value);
        }

        if (focusReset is { } reset)
        {
            self.FocusReset = reset;
        }

        if (scroll is { } behavior)
        {
            self.ScrollBehavior = behavior;
        }

        return JsValue.Undefined;
    }

    private static partial JsValue NavigateEventScroll(JsRealm realm, NavigateEvent self, JsObject wrapper)
    {
        var script = Script(self);
        SharedChecks(realm, self, script);
        if (self.InterceptionState != NavigationInterceptionState.Committed)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The navigation has not committed, or it already scrolled.");
        }

        script.Context!.ProcessScrollBehavior(self);
        return JsValue.Undefined;
    }

    private static partial Func<NavigateEvent> ConstructNavigateEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "NavigateEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "NavigateEventInit");
        var eventInit = ReadEventInit(realm, init);
        var canIntercept = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "canIntercept"));
        var destination = IdlMarshal.ToInterface<NavigationDestination>(realm,
            IdlMarshal.RequiredMember(realm, init, "NavigateEventInit", "destination"), "NavigationDestination");
        var downloadRequest = IdlMarshal.DictionaryMember(realm, init, "downloadRequest") is { IsNullish: false } download
            ? IdlMarshal.ToDomString(realm, download)
            : null;
        var formData = IdlMarshal.DictionaryMember(realm, init, "formData") is { IsNullish: false } form
            ? IdlMarshal.ToInterface<WebFormData>(realm, form, "FormData")
            : null;
        var hasUAVisualTransition = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "hasUAVisualTransition"));
        var hashChange = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "hashChange"));
        var info = IdlMarshal.DictionaryMember(realm, init, "info");
        var navigationType = Enum(realm, IdlMarshal.DictionaryMember(realm, init, "navigationType"), "NavigationType", NavigationTypeFromString)
            ?? NavigationType.Push;
        var signal = IdlMarshal.RequiredMember(realm, init, "NavigateEventInit", "signal") is { IsObject: true } signalValue
            && signalValue.AsObject is AbortSignalObject abortSignal
                ? abortSignal
                : throw new JsThrow(realm.NewTypeError("The 'signal' member of NavigateEventInit is not an AbortSignal."));
        var sourceElement = IdlMarshal.DictionaryMember(realm, init, "sourceElement") is { IsNullish: false } source
            ? IdlMarshal.ToInterface<Element>(realm, source, "Element")
            : null;
        var userInitiated = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "userInitiated"));
        var context = ForRealm(realm);
        return () =>
        {
            var navigateEvent = new NavigateEvent(type, eventInit, destination)
            {
                NavigationType = navigationType,
                CanIntercept = canIntercept,
                UserInitiated = userInitiated,
                HashChange = hashChange,
                FormData = formData,
                DownloadRequest = downloadRequest,
                HasUAVisualTransition = hasUAVisualTransition,
                SourceElement = sourceElement,
            };
            Track(navigateEvent, new NavigateEventScript(context, info, signal));
            return navigateEvent;
        };
    }

    private static partial JsValue NavigationPrecommitControllerRedirect(JsRealm realm, NavigationPrecommitController self, JsValue[] args)
    {
        var url = IdlMarshal.ToUsvString(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "NavigationNavigateOptions");
        var info = IdlMarshal.DictionaryMember(realm, options, "info");
        var history = HistoryBehavior(realm, IdlMarshal.DictionaryMember(realm, options, "history"));
        var state = IdlMarshal.DictionaryMember(realm, options, "state");

        var navigateEvent = self.Event;
        var script = Script(navigateEvent);
        SharedChecks(realm, navigateEvent, script);
        if (navigateEvent.InterceptionState != NavigationInterceptionState.Intercepted)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The navigation has already committed.");
        }

        if (navigateEvent.NavigationType is not (NavigationType.Push or NavigationType.Replace))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Only a push or replace navigation can be redirected.");
        }

        var context = script.Context!;
        if (context.Resolve(url) is not { } destination)
        {
            throw DomExceptionBinding.Throw(realm, "SyntaxError", $"'{url}' is not a valid URL.");
        }

        if (!context.History.CanRewriteUrl(destination))
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The document's URL cannot be rewritten to this URL.");
        }

        if (history != NavigationHistoryBehavior.Auto)
        {
            navigateEvent.NavigationType = history == NavigationHistoryBehavior.Push ? NavigationType.Push : NavigationType.Replace;
        }

        SerializedValue? serialized = null;
        if (!state.IsUndefined)
        {
            serialized = StructuredClone.Serialize(realm, state);
            context.SetOngoingTrackerState(serialized);
        }

        navigateEvent.Destination.Redirect(destination, serialized);
        if (!info.IsUndefined)
        {
            script.Info = info;
        }

        return JsValue.Undefined;
    }

    private static partial JsValue NavigationPrecommitControllerAddHandler(JsRealm realm, NavigationPrecommitController self, JsValue[] args)
    {
        var handler = Callback(realm, args[0], "handler")
            ?? throw new JsThrow(realm.NewTypeError("NavigationPrecommitController.addHandler requires a callable."));
        var navigateEvent = self.Event;
        var script = Script(navigateEvent);
        SharedChecks(realm, navigateEvent, script);
        if (navigateEvent.InterceptionState != NavigationInterceptionState.Intercepted)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The navigation has already committed.");
        }

        script.Handlers.Add(handler);
        return JsValue.Undefined;
    }

    private static partial JsValue NavigationDestinationGetState(JsRealm realm, NavigationDestination self, JsObject wrapper) =>
        StructuredClone.Deserialize(((IdlInterfaces.PlatformObject)wrapper).Realm, self.State);

    private static partial JsValue NavigationCurrentEntryChangeEventNavigationType(JsRealm realm,
        NavigationCurrentEntryChangeEvent self, JsObject wrapper) =>
        self.NavigationType is { } type ? JsValue.String(NavigationTypeName(type)) : JsValue.Null;

    private static partial Func<NavigationCurrentEntryChangeEvent> ConstructNavigationCurrentEntryChangeEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "NavigationCurrentEntryChangeEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "NavigationCurrentEntryChangeEventInit");
        var eventInit = ReadEventInit(realm, init);
        var from = IdlMarshal.ToInterface<NavigationHistoryEntry>(realm,
            IdlMarshal.RequiredMember(realm, init, "NavigationCurrentEntryChangeEventInit", "from"), "NavigationHistoryEntry");
        var navigationType = IdlMarshal.DictionaryMember(realm, init, "navigationType") is { IsNullish: false } value
            ? Enum(realm, value, "NavigationType", NavigationTypeFromString)
            : null;
        return () => new NavigationCurrentEntryChangeEvent(type, eventInit, navigationType, from);
    }

    internal static string NavigationTypeName(NavigationType type) => type switch
    {
        NavigationType.Push => "push",
        NavigationType.Replace => "replace",
        NavigationType.Reload => "reload",
        NavigationType.Traverse => "traverse",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static NavigationType? NavigationTypeFromString(string value) => value switch
    {
        "push" => NavigationType.Push,
        "replace" => NavigationType.Replace,
        "reload" => NavigationType.Reload,
        "traverse" => NavigationType.Traverse,
        _ => null,
    };

    // HTML "perform shared checks" for a NavigateEvent.
    private static void SharedChecks(JsRealm realm, NavigateEvent navigateEvent, NavigateEventScript script)
    {
        if (script.Context is not { Navigation.IsFullyActive: true })
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The document is not fully active.");
        }

        if (!navigateEvent.IsTrusted)
        {
            throw DomExceptionBinding.Throw(realm, "SecurityError", "The navigate event is not trusted.");
        }

        if (navigateEvent.DefaultPrevented)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The navigation was canceled.");
        }
    }

    private static EventInit ReadEventInit(JsRealm realm, JsObject? init)
    {
        var bubbles = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "bubbles"));
        var cancelable = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "cancelable"));
        var composed = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "composed"));
        return new EventInit(bubbles, cancelable, composed);
    }

    private static JsValue Info(JsRealm realm, JsValue options) =>
        IdlMarshal.DictionaryMember(realm, IdlMarshal.ToDictionary(realm, options, "NavigationOptions"), "info");

    private static NavigationHistoryBehavior HistoryBehavior(JsRealm realm, JsValue value) =>
        Enum(realm, value, "NavigationHistoryBehavior", static text => text switch
        {
            "auto" => NavigationHistoryBehavior.Auto,
            "push" => NavigationHistoryBehavior.Push,
            "replace" => NavigationHistoryBehavior.Replace,
            _ => (NavigationHistoryBehavior?)null,
        }) ?? NavigationHistoryBehavior.Auto;

    // Web IDL enumeration conversion: undefined means the member is absent.
    private static T? Enum<T>(JsRealm realm, JsValue value, string typeName, Func<string, T?> parse)
        where T : struct
    {
        if (value.IsUndefined)
        {
            return null;
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return parse(text) ?? throw new JsThrow(realm.NewTypeError($"'{text}' is not a valid value for enumeration {typeName}."));
    }

    // Web IDL callback function conversion: undefined means the member is absent.
    private static JsValue? Callback(JsRealm realm, JsValue value, string member)
    {
        if (value.IsUndefined)
        {
            return null;
        }

        return AbstractOperations.IsCallable(value)
            ? value
            : throw new JsThrow(realm.NewTypeError($"The '{member}' member is not callable."));
    }
}

/// <summary>The script values of one NavigateEvent. <see cref="Context"/> is null for an event that
/// page script constructed in a realm without a navigation API.</summary>
internal sealed class NavigateEventScript(NavigationContext? context, JsValue info, AbortSignalObject signal)
{
    public NavigationContext? Context { get; } = context;

    public JsValue Info { get; set; } = info;

    public AbortSignalObject Signal { get; } = signal;

    public List<JsValue> Handlers { get; } = [];

    public List<JsValue> PrecommitHandlers { get; } = [];
}

/// <summary>HTML "navigation API method tracker".</summary>
internal sealed class NavigationApiMethodTracker(string? key, JsValue info, SerializedValue? state, JsPromise committed, JsPromise finished)
{
    /// <summary>The destination key of a traversal; null for <c>navigate()</c> and <c>reload()</c>.</summary>
    public string? Key { get; } = key;

    public JsValue Info { get; } = info;

    /// <summary>The state to give the committed entry; null for a traversal, which keeps the entry's state.</summary>
    public SerializedValue? State { get; set; } = state;

    public NavigationHistoryEntry? CommittedTo { get; set; }

    public JsPromise Committed { get; } = committed;

    public JsPromise Finished { get; } = finished;

    public bool Pending { get; set; }
}

/// <summary>The navigation API algorithms of one Window, with the promises, events and script values
/// that belong to its realm.</summary>
internal sealed partial class NavigationContext(JsRealm realm, Document document, WindowNavigation navigation, WindowState state)
{
    private readonly Dictionary<string, NavigationApiMethodTracker> _upcomingTraversals = new(StringComparer.Ordinal);
    private readonly bool topLevel = !state.IsNested;
    private NavigationApiMethodTracker? _ongoingTracker;
    private DocumentNavigationRequest? _requestedDocument;
    private object? _pendingScriptUrl;
    private Element? _focusAtStart;
    private bool _loadEventRunning;

    public JsRealm Realm { get; } = realm;

    public Document Document { get; } = document;

    public WindowNavigation Navigation { get; } = navigation;

    public SessionHistory History => Navigation.History;

    /// <summary>HTML "completely loaded": the load event has fired and finished. A document that never
    /// loads through the host, such as one a script builds, counts as loaded.</summary>
    public bool CompletelyLoaded => Document.ReadyState == DocumentReadyState.Complete && !_loadEventRunning;

    /// <summary>Run the window's load event. The document is not completely loaded until it returns.</summary>
    public void RunLoadEvent(Action fire)
    {
        _loadEventRunning = true;
        try
        {
            fire();
        }
        finally
        {
            _loadEventRunning = false;
        }
    }

    public JsValue Run(Func<JsValue> body)
    {
        var result = JsValue.Undefined;
        ErrorReporting.RunWithVm(Realm, () => result = body());
        return result;
    }

    public void Run(Action body) => ErrorReporting.RunWithVm(Realm, body);

    // A navigation this document starts from its own links, forms, refresh or navigation API has its origin as initiator.
    private Url.Origin OwnOrigin => WindowProxies.OriginOf(Realm);

    // Links, refresh and the navigation API all parse against the document base URL.
    public string? Resolve(string url) => Document.ResolveUrl(url)?.ToString();

    // ---- Entry points ------------------------------------------------------------

    /// <summary>The navigate() method steps.</summary>
    public JsValue NavigateFromApi(string url, NavigationHistoryBehavior history, JsValue info, JsValue state)
    {
        if (Resolve(url) is not { } target)
        {
            return EarlyError("SyntaxError", $"'{url}' is not a valid URL.");
        }

        if (target.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return EarlyError("NotSupportedError", "navigate() does not run javascript: URLs.");
        }

        if (history == NavigationHistoryBehavior.Push
            && HtmlNavigation.Plan(History.Reload(), target, history, Document.IsInitialAboutBlank).MustReplace)
        {
            return EarlyError("NotSupportedError", "This navigation must replace the current entry.");
        }

        SerializedValue serialized;
        try
        {
            serialized = StructuredClone.Serialize(Realm, state);
        }
        catch (JsThrow ex)
        {
            return EarlyError(ex.Value);
        }

        if (!Navigation.IsFullyActive || Document.UnloadCounter != 0)
        {
            return EarlyError("InvalidStateError", "The document is inactive or unloading.");
        }

        var tracker = NavigateReloadTracker(info, serialized);
        Navigate(target, Initiator(null, UserInvolvement.None), history, UserInvolvement.None, null, null, serialized, tracker);
        return Result(tracker);
    }

    /// <summary>The reload() method steps.</summary>
    public JsValue ReloadFromApi(JsValue info, JsValue state)
    {
        SerializedValue serialized = new SerializedValue.Undefined();
        if (!state.IsUndefined)
        {
            try
            {
                serialized = StructuredClone.Serialize(Realm, state);
            }
            catch (JsThrow ex)
            {
                return EarlyError(ex.Value);
            }
        }
        else if (Navigation.CurrentEntry is { } current)
        {
            serialized = current.SessionEntry.NavigationState;
        }

        if (!Navigation.IsFullyActive || Document.UnloadCounter != 0)
        {
            return EarlyError("InvalidStateError", "The document is inactive or unloading.");
        }

        var tracker = NavigateReloadTracker(info, serialized);
        Reload(UserInvolvement.None, serialized, tracker);
        return Result(tracker);
    }

    /// <summary>HTML "perform a navigation API traversal". The traversal runs in a later task.</summary>
    public JsValue Traverse(string key, JsValue info)
    {
        if (!Navigation.IsFullyActive || Document.UnloadCounter != 0)
        {
            return EarlyError("InvalidStateError", "The document is inactive or unloading.");
        }

        var current = Navigation.CurrentEntry!;
        if (key == current.Key)
        {
            var value = IdlInterfaces.Wrap(Realm, current);
            return Result(StreamPromises.ResolvedWith(Realm, value), StreamPromises.ResolvedWith(Realm, value));
        }

        if (_upcomingTraversals.TryGetValue(key, out var upcoming))
        {
            return Result(upcoming);
        }

        var tracker = NewTracker(key, info, null);
        _upcomingTraversals[key] = tracker;
        QueueTask(() =>
        {
            var target = ClosestEntryWithKey(key);
            if (target is null || target.Id == History.CurrentEntry.Id)
            {
                RejectFinished(tracker, DomExceptionBinding.Make(Realm, target is null ? "AbortError" : "InvalidStateError",
                    "The entry is no longer a traversal destination."));
                return;
            }

            var handled = TraverseBy(History.IndexOf(target) - History.Index, UserInvolvement.None);

            // No navigate event took the tracker, so nothing else will settle it. A traversal the host
            // loads leaves this document, whose results then never settle, as in the standard.
            if (!handled && _upcomingTraversals.TryGetValue(key, out var unclaimed) && ReferenceEquals(unclaimed, tracker))
            {
                RejectFinished(tracker, DomExceptionBinding.Make(Realm, "AbortError", "The traversal could not load the other document."));
            }
        });
        return Result(tracker);
    }

    /// <summary>The navigate algorithm for a navigation that this document starts. A cross-document
    /// navigation fires <c>navigate</c> first and then asks the host to load the document. It returns
    /// <see cref="NavigationOutcome.CrossDocument"/> only when the window has no host that loads documents.</summary>
    public NavigationOutcome Navigate(string url, NavigationInitiator initiator, NavigationHistoryBehavior history, UserInvolvement involvement,
        Element? sourceElement, FormPostBody? post, SerializedValue? navigationState,
        NavigationApiMethodTracker? tracker)
    {
        _plannedForm?.Cancel();
        var postEntries = post?.Entries;
        var current = History.Reload();
        var plan = HtmlNavigation.Plan(current, url, history, Document.IsInitialAboutBlank,
            replaceSameUrl: involvement == UserInvolvement.BrowserUI || initiator.Origin == OwnOrigin, post: postEntries is not null);
        var handling = plan.Replace ? NavigationType.Replace : NavigationType.Push;

        if (plan.IsFragment)
        {
            NavigateToFragment(url, handling, involvement, sourceElement, navigationState, tracker);
            initiator.NavigationCompleted?.Invoke(Document);
            return NavigationOutcome.Handled;
        }

        if (plan.IsJavaScript)
        {
            NavigateToJavaScriptUrl(url, initiator.Origin);
            return NavigationOutcome.Handled;
        }

        if (!NavigationTargets.IsFetchScheme(url))
        {
            return state.RequestNavigation is null ? NavigationOutcome.CrossDocument : NavigationOutcome.Handled;
        }

        // HTML "navigate": only a page navigation whose source is of this document's origin fires navigate here.
        if (involvement != UserInvolvement.BrowserUI && initiator.Origin == OwnOrigin
            && !FirePushReplaceReload(handling, url, false, involvement, sourceElement, postEntries,
                navigationState ?? new SerializedValue.Undefined(), null, tracker))
        {
            initiator.NavigationCompleted?.Invoke(Document);
            return NavigationOutcome.Handled;
        }

        // [URL] Parsing a blob: URL resolves its entry now, so revoking the URL afterwards does not stop the load.
        var blob = UrlParser.Parse(url) is { IsOk: true, Value.IsBlob: true } blobUrl ? FileApiBinding.Resolve(Realm, blobUrl.Value) : null;
        return RequestDocument(new DocumentNavigationRequest.Load(url, plan.Replace)
        {
            Post = post,
            Initiator = initiator,
            Blob = blob,
            NavigationState = navigationState,
        });
    }

    /// <summary>HTML "reload" for a reload the page starts. It fires <c>navigate</c>, then asks the host to load
    /// the document again.</summary>
    public NavigationOutcome Reload(UserInvolvement involvement, SerializedValue? navigationState, NavigationApiMethodTracker? tracker)
    {
        var proceed = FirePushReplaceReload(NavigationType.Reload, History.Reload(), false, involvement, null, null,
            navigationState ?? History.CurrentEntry.NavigationState, null, tracker);
        return proceed
            ? RequestDocument(new DocumentNavigationRequest.Reload(involvement is UserInvolvement.Activation) { NavigationState = navigationState })
            : NavigationOutcome.Handled;
    }

    /// <summary>Following a hyperlink. Returns false when the host should load another document.</summary>
    public bool FollowHyperlink(Element anchor, string href, bool userInvolved)
    {
        if (Resolve(href) is not { } url)
        {
            return false;
        }

        var involvement = userInvolved ? UserInvolvement.Activation : UserInvolvement.None;
        switch (ChooseNavigable(NavigationTargets.Of(anchor, "target")))
        {
            case NavigableChoice.Tab tab:
                RequestTab(tab, anchor, url, involvement, null);
                return true;
            case NavigableChoice.None:
                return true;
            case NavigableChoice.Other other:
                other.Target.Run(() => other.Target.Navigate(
                    url, Initiator(anchor, involvement), NavigationHistoryBehavior.Auto, involvement, null, null, null, null));
                return true;
        }

        var outcome = NavigationOutcome.Handled;
        Run(() => outcome = Navigate(url, Initiator(anchor, involvement), NavigationHistoryBehavior.Auto, involvement, anchor, null, null, null));
        return outcome == NavigationOutcome.Handled;
    }

    /// <summary>Plans the navigation of a submitted form after submit and formdata.</summary>
    public bool SubmitForm(Element form, Element submitter, bool userInvolved)
    {
        if (!Navigation.IsFullyActive)
        {
            return true;
        }

        var involvement = userInvolved ? UserInvolvement.Activation : UserInvolvement.None;
        var chosen = ChooseNavigable(NavigationTargets.OfSubmission(form, submitter));
        if (chosen is NavigableChoice.None)
        {
            return true;
        }

        if (FormNavigation.Build(form, submitter) is not { } target)
        {
            return false;
        }

        if (Url.UrlParser.Parse(target.Url) is { IsOk: true } action && !DocumentDirectives.AllowsFormAction(Document, action.Value))
        {
            return true;
        }

        if (chosen is NavigableChoice.Tab tab)
        {
            PlanFormNavigation(form, null, () => RequestTab(tab, form, target.Url, involvement, target.Post));
            return true;
        }

        var destination = chosen is NavigableChoice.Other other ? other.Target : this;
        var current = ReferenceEquals(destination, this);
        var history = current && !CompletelyLoaded ? NavigationHistoryBehavior.Replace : NavigationHistoryBehavior.Auto;
        var initiator = Initiator(form, involvement);
        PlanFormNavigation(form, destination, () => destination.Run(() => destination.Navigate(
            target.Url, initiator, history, involvement, current ? submitter : null, target.Post, null, null)));
        return true;
    }

    /// <summary>HTML "shared declarative refresh steps" for the first <c>&lt;meta http-equiv=refresh&gt;</c> of a
    /// document that has completely loaded. The navigation replaces the current entry once the delay passes on
    /// the page's timer clock. <paramref name="delayMs"/> overrides the delay for a document whose refresh started
    /// waiting before this realm existed; null takes the meta element's.</summary>
    public void StartDeclarativeRefresh(long? delayMs)
    {
        // A refresh that began before this realm existed has set the document's flag already.
        if (DeclarativeRefresh.Of(Document) is not { } refresh || (delayMs is null && !HtmlMetaElements.TryBeginRefresh(Document)))
        {
            return;
        }

        ScheduleRefresh(refresh, delayMs);
    }

    /// <summary>HTML refresh pragma for a <c>&lt;meta http-equiv=refresh&gt;</c> connected after the document
    /// completely loaded: its delay counts from now. One connected while the document loads waits for the load.</summary>
    internal void StartInsertedRefresh(Element meta)
    {
        if (CompletelyLoaded && DeclarativeRefresh.Parse(meta.GetAttribute("content") ?? "") is { } refresh
            && HtmlMetaElements.TryBeginRefresh(Document))
        {
            ScheduleRefresh(refresh, delayMs: null);
        }
    }

    private void ScheduleRefresh(DeclarativeRefresh refresh, long? delayMs)
    {
        var url = refresh.Url is null ? History.Reload() : Resolve(refresh.Url);
        if (url is null || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var wait = delayMs ?? (refresh.Seconds >= int.MaxValue / 1000 ? int.MaxValue : refresh.Seconds * 1000);
        var timeout = (int)Math.Min(wait, int.MaxValue);
        TimersBinding.TrySetTimeout(Realm, () =>
        {
            if (Navigation.IsFullyActive)
            {
                Run(() => Navigate(url, Initiator(null, UserInvolvement.None), NavigationHistoryBehavior.Replace, UserInvolvement.None, null, null, null, null));
            }
        }, timeout);
    }

    /// <summary>A browser-UI navigation that only changes the fragment. Returns false for any other URL.</summary>
    public bool NavigateToFragmentFromBrowser(string url)
    {
        if (UrlParser.Parse(url) is not { IsOk: true } parsed || !NavigationTargets.IsFragmentNavigation(url, History.Reload()))
        {
            return false;
        }

        Run(() => Navigate(parsed.Value.ToString(), Initiator(null, UserInvolvement.BrowserUI), NavigationHistoryBehavior.Auto, UserInvolvement.BrowserUI,
            null, null, null, null));
        return true;
    }

    /// <summary>HTML "navigate to a javascript: URL" from browser UI, where the document's own origin is the
    /// initiator. The script runs in a later task.</summary>
    public void NavigateToJavaScriptUrlFromBrowser(string url) => NavigateToJavaScriptUrl(url, OwnOrigin);

    /// <summary>HTML "Location-object navigate": a navigation before the document completely loads
    /// replaces its entry. <paramref name="initiator"/> is the document of the script that navigates.</summary>
    public NavigationOutcome NavigateLocation(string url, bool replace, NavigationInitiator initiator)
    {
        var history = replace || !CompletelyLoaded ? NavigationHistoryBehavior.Replace : NavigationHistoryBehavior.Auto;
        var outcome = NavigationOutcome.Handled;
        Run(() => outcome = Navigate(url, initiator, history, UserInvolvement.None, null, null, null, null));
        return outcome;
    }

    /// <summary>HTML "navigate" with this document as the source document. The referrer
    /// policy is that of <paramref name="element"/>, the link or form that navigates, else the document's.</summary>
    private NavigationInitiator Initiator(Element? element, UserInvolvement involvement) =>
        InitiatorOf(OwnOrigin, Document, History.Reload(), element, involvement);

    /// <summary>The initiator of a navigation that <paramref name="source"/>, at
    /// <paramref name="sourceUrl"/>, starts. Only an HTTP(S) document sends a referrer.</summary>
    internal static NavigationInitiator InitiatorOf(Url.Origin origin, Document source, string sourceUrl, Element? element, UserInvolvement involvement)
    {
        var referrer = UrlParser.Parse(sourceUrl) is { IsOk: true, Value: { IsHttp: true } or { IsHttps: true } } parsed ? parsed.Value : null;
        var policy = element is null ? DocumentReferrers.PolicyOf(source) : DocumentReferrers.ForHyperlink(element);
        return new NavigationInitiator(origin, referrer, policy, involvement is UserInvolvement.Activation or UserInvolvement.BrowserUI)
        {
            SourceDocument = new WeakReference<Document>(source),
            Creator = CreatorOf(origin, source, sourceUrl),
        };
    }

    /// <summary>The origin, URL and base URL of <paramref name="source"/>, at <paramref name="sourceUrl"/>.</summary>
    internal static CreatorEnvironment CreatorOf(Url.Origin origin, Document source, string sourceUrl)
    {
        var url = UrlParser.Parse(sourceUrl) is { IsOk: true } parsed ? parsed.Value : UrlParser.Parse("about:blank").Value;
        return new CreatorEnvironment(origin, url, source.BaseUrl);
    }

    /// <summary>HTML "shared history push/replace state steps" after the URL checks.</summary>
    public void PushOrReplaceState(string url, SerializedValue classicState, bool replace)
    {
        var type = replace ? NavigationType.Replace : NavigationType.Push;
        if (!FirePushReplaceReload(type, url, true, UserInvolvement.None, null, null, new SerializedValue.Null(), classicState, null))
        {
            return;
        }

        UrlAndHistoryUpdate(url, classicState, type);
    }

    public void ValidateOpenOrigin()
    {
        if (JsVm.EntryRealm is { } entry && !ReferenceEquals(Realm, entry)
            && (!WindowBinding.IsWindowRealm(entry) || WindowProxies.OriginOf(entry) != OwnOrigin))
        {
            throw DomException.Create("SecurityError", "The entry document has a different origin.");
        }
    }

    // HTML document open steps, step 13. A synchronous call into a frame
    // retains the outer script's entry settings. Each task starts afresh.
    public void UpdateUrlAndHistoryForOpen()
    {
        if (!Navigation.IsFullyActive)
        {
            return;
        }

        var entry = JsVm.EntryRealm is { } realm && WindowBinding.IsWindowRealm(realm)
            ? WindowBinding.AssociatedDocument(realm) : Document;
        var url = ReferenceEquals(entry, Document) ? History.Reload() : (entry.Url with { Fragment = null }).ToString();
        UrlAndHistoryUpdate(url, null, NavigationType.Replace);
    }

    /// <summary>Traverse the history by <paramref name="delta"/>. Returns false when the target entry
    /// belongs to another document, which only the host can load.</summary>
    public bool TraverseBy(int delta, UserInvolvement involvement)
    {
        if (History.EntryAt(delta) is not { } target)
        {
            return false;
        }

        var sameDocument = target.IsSameDocument(History.CurrentEntry);
        if (Navigation.IsSameOrigin(target) && !FireTraverse(target, involvement))
        {
            return true;
        }

        if (!sameDocument)
        {
            // The host's own back and forward controls load the document themselves.
            return involvement != UserInvolvement.BrowserUI
                && RequestDocument(new DocumentNavigationRequest.Traverse(delta, involvement is UserInvolvement.Activation)) == NavigationOutcome.Handled;
        }

        ApplySameDocumentTraversal(target);
        return true;
    }

    // ---- Firing the navigate event ------------------------------------------------

    private bool FirePushReplaceReload(NavigationType type, string url, bool sameDocument, UserInvolvement involvement,
        Element? sourceElement, IReadOnlyList<FormEntry>? postEntries, SerializedValue navigationState,
        SerializedValue? classicState, NavigationApiMethodTracker? tracker)
    {
        AbortOngoingNavigations();
        if (Navigation.EntriesAndEventsDisabled && tracker is not null)
        {
            tracker.Pending = false;
            tracker = null;
        }

        if (!Navigation.IsFullyActive)
        {
            return false;
        }

        var destination = new NavigationDestination(url, null, navigationState, sameDocument);
        return FireNavigate(type, destination, involvement, sourceElement, postEntries, classicState, tracker);
    }

    private bool FireTraverse(SessionHistoryEntry target, UserInvolvement involvement)
    {
        AbortOngoingNavigations();
        var entry = Navigation.Find(target);
        var destination = new NavigationDestination(target.Url, entry,
            entry is null ? new SerializedValue.Null() : target.NavigationState, Navigation.IsSameDocument(target));
        return FireNavigate(NavigationType.Traverse, destination, involvement, null, null, null, null);
    }

    // HTML "inner navigate event firing algorithm".
    private bool FireNavigate(NavigationType type, NavigationDestination destination, UserInvolvement involvement,
        Element? sourceElement, IReadOnlyList<FormEntry>? postEntries, SerializedValue? classicState,
        NavigationApiMethodTracker? tracker)
    {
        if (Navigation.EntriesAndEventsDisabled)
        {
            return true;
        }

        if (destination.Entry is { } destinationEntry && _upcomingTraversals.Remove(destinationEntry.Key, out var upcoming))
        {
            tracker = upcoming;
        }

        if (tracker is not null)
        {
            _ongoingTracker = tracker;
            tracker.Pending = false;
        }

        var canIntercept = History.CanRewriteUrl(destination.Url) && (destination.SameDocument || type != NavigationType.Traverse);
        var traverseCanBeCanceled = topLevel && destination.SameDocument && involvement != UserInvolvement.BrowserUI;
        var currentUrl = History.Reload();
        var hashChange = classicState is null && destination.SameDocument
            && HtmlNavigation.Plan(currentUrl, destination.Url).HashChanged;
        WebFormData? formData = null;
        if (postEntries is not null)
        {
            formData = new WebFormData(Realm.TimeProvider);
            foreach (var entry in postEntries)
            {
                formData.Append(entry.Name, entry.Value);
            }
        }

        var navigateEvent = new NavigateEvent("navigate",
            new EventInit(Cancelable: type != NavigationType.Traverse || traverseCanBeCanceled), destination)
        {
            NavigationType = type,
            CanIntercept = canIntercept,
            UserInitiated = involvement != UserInvolvement.None,
            HashChange = hashChange,
            FormData = formData,
            SourceElement = sourceElement is not null && ReferenceEquals(sourceElement.OwnerDocument, Document) ? sourceElement : null,
            ClassicHistoryState = classicState,
        };
        var script = new NavigateEventScript(this, tracker?.Info ?? JsValue.Undefined, NewSignal());
        NavigationBindings.Track(navigateEvent, script);
        Navigation.OngoingNavigateEvent = navigateEvent;
        _focusAtStart = Document.FocusedElement;
        Fire(Navigation, navigateEvent);
        if (navigateEvent.DefaultPrevented)
        {
            if (!script.Signal.Aborted)
            {
                AbortOngoingNavigation();
            }

            return false;
        }

        if (navigateEvent.InterceptionState == NavigationInterceptionState.None)
        {
            return true;
        }

        var transition = new NavigationTransition(type, Navigation.CurrentEntry!, destination);
        var promises = new NavigationBindings.TransitionPromises(StreamPromises.New(Realm), StreamPromises.New(Realm));
        StreamPromises.MarkAsHandled(promises.Committed);
        StreamPromises.MarkAsHandled(promises.Finished);
        NavigationBindings.Track(transition, promises);
        Navigation.Transition = transition;
        if (script.PrecommitHandlers.Count == 0)
        {
            Commit(navigateEvent, tracker);
        }
        else
        {
            var controller = IdlInterfaces.Wrap(Realm, new NavigationPrecommitController(navigateEvent));
            var results = new List<JsPromise>();
            foreach (var handler in script.PrecommitHandlers)
            {
                results.Add(Invoke(handler, [controller]));
            }

            WaitForAll(results, () => Commit(navigateEvent, tracker), reason => ProcessHandlerFailure(navigateEvent, reason));
        }

        return false;
    }

    // HTML "commit a navigate event".
    private void Commit(NavigateEvent navigateEvent, NavigationApiMethodTracker? tracker)
    {
        if (!Navigation.IsFullyActive || NavigationBindings.Script(navigateEvent).Signal.Aborted)
        {
            return;
        }

        navigateEvent.InterceptionState = NavigationInterceptionState.Committed;
        switch (navigateEvent.NavigationType)
        {
            case NavigationType.Push or NavigationType.Replace:
                UrlAndHistoryUpdate(navigateEvent.Destination.Url, navigateEvent.ClassicHistoryState ?? new SerializedValue.Null(), navigateEvent.NavigationType);
                break;
            case NavigationType.Reload:
                UpdateEntriesForSameDocument(Navigation.CurrentEntry, NavigationType.Reload);
                break;
            case NavigationType.Traverse:
                ApplySameDocumentTraversal(navigateEvent.Destination.Entry!.SessionEntry);
                break;
        }

        if (Navigation.Transition is { } transition)
        {
            Resolve(NavigationBindings.Promises(transition).Committed, JsValue.Undefined);
        }
    }

    // ---- Committing same-document navigations --------------------------------------

    private void NavigateToFragment(string url, NavigationType handling, UserInvolvement involvement, Element? sourceElement,
        SerializedValue? navigationState, NavigationApiMethodTracker? tracker)
    {
        var state = navigationState ?? History.CurrentEntry.NavigationState;
        if (!FirePushReplaceReload(handling, url, true, involvement, sourceElement, null, state, null, tracker))
        {
            return;
        }

        var from = Navigation.CurrentEntry;
        var oldUrl = History.Reload();
        History.Commit(url, new SerializedValue.Null(), state, handling == NavigationType.Replace);
        UpdateEntriesForSameDocument(from, handling);
        NavigationTargets.ScrollToFragment(Document, url, WindowBinding.LayoutHostForRealm(Realm));

        HistoryBindings.FirePopState(Realm, History);
        FireHashChangeIfNeeded(oldUrl, url);
    }

    // HTML "URL and history update steps".
    private void UrlAndHistoryUpdate(string url, SerializedValue? classicState, NavigationType handling)
    {
        var from = Navigation.CurrentEntry;
        History.Commit(url, classicState ?? History.CurrentEntry.State, new SerializedValue.Undefined(), handling == NavigationType.Replace);
        UpdateEntriesForSameDocument(from, handling);
    }

    private void ApplySameDocumentTraversal(SessionHistoryEntry target)
    {
        var from = Navigation.CurrentEntry;
        var oldUrl = History.Reload();
        var index = History.IndexOf(target);
        if (index < 0 || !History.TryTraverseSameDocument(index - History.Index))
        {
            return;
        }

        Document.TargetElement = NavigationTargets.SelectIndicatedPart(Document, History.Reload()) is IndicatedPart.Target { Element: var indicated }
            ? indicated
            : null;

        UpdateEntriesForSameDocument(from, NavigationType.Traverse);
        HistoryBindings.FirePopState(Realm, History);
        FireHashChangeIfNeeded(oldUrl, History.Reload());
    }

    // HTML "update the navigation API entries for a same-document navigation". The caller reads
    // the old current entry before it changes the history.
    private void UpdateEntriesForSameDocument(NavigationHistoryEntry? from, NavigationType type)
    {
        if (Navigation.EntriesAndEventsDisabled || from is null)
        {
            return;
        }

        var disposed = Navigation.TakeDisposed();
        if (_ongoingTracker is { } ongoing && Navigation.CurrentEntry is { } current)
        {
            NotifyCommitted(ongoing, current);
        }

        var navigateEvent = Navigation.OngoingNavigateEvent;
        var tracker = _ongoingTracker;
        Fire(Navigation, new NavigationCurrentEntryChangeEvent("currententrychange", default, type, from));
        foreach (var entry in disposed)
        {
            Fire(entry, new Event("dispose"));
        }

        RunInterceptHandlers(navigateEvent, tracker);
    }

    // HTML "navigate event intercept commit handler steps".
    private void RunInterceptHandlers(NavigateEvent? navigateEvent, NavigationApiMethodTracker? tracker)
    {
        if (navigateEvent is null)
        {
            return;
        }

        var script = NavigationBindings.Script(navigateEvent);
        var results = new List<JsPromise>();
        foreach (var handler in script.Handlers)
        {
            results.Add(Invoke(handler, []));
        }

        if (results.Count == 0)
        {
            results.Add(StreamPromises.ResolvedWithUndefined(Realm));
        }

        WaitForAll(results, () =>
        {
            if (!Navigation.IsFullyActive || script.Signal.Aborted)
            {
                return;
            }

            var transition = Navigation.Transition;
            Navigation.OngoingNavigateEvent = null;
            Finish(navigateEvent, true);
            if (tracker is not null)
            {
                ResolveFinished(tracker);
            }

            Fire(Navigation, new Event("navigatesuccess"));
            if (transition is not null)
            {
                Resolve(NavigationBindings.Promises(transition).Finished, JsValue.Undefined);
                ClearTransition(transition);
            }
        }, reason => ProcessHandlerFailure(navigateEvent, reason));
    }

    // HTML "process navigate event handler failure".
    private void ProcessHandlerFailure(NavigateEvent navigateEvent, JsValue reason)
    {
        if (!Navigation.IsFullyActive || NavigationBindings.Script(navigateEvent).Signal.Aborted)
        {
            return;
        }

        if (navigateEvent.InterceptionState != NavigationInterceptionState.Intercepted)
        {
            Finish(navigateEvent, false);
        }

        AbortNavigateEvent(navigateEvent, reason);
    }

    // ---- Aborting ---------------------------------------------------------------------

    // HTML "inform the navigation API about aborting navigation". A navigateerror or abort
    // listener can start another navigation, which this loop aborts in turn. Past the limit the
    // aborts run no script, so a listener that always navigates again cannot keep the loop going.
    private void AbortOngoingNavigations()
    {
        CancelDocumentRequest();
        for (var round = 0; Navigation.OngoingNavigateEvent is not null; round++)
        {
            AbortOngoingNavigation(runScript: round < MaxScriptedAbortRounds);
        }
    }

    private const int MaxScriptedAbortRounds = 32;

    internal void StopForOpen()
    {
        if (_requestedDocument is not null || _pendingScriptUrl is not null || IFrameBinding.HasPendingNavigation(Document))
        {
            StopLoading();
        }
    }

    // HTML "stop loading a navigable". An abort listener can remove the frame.
    internal void StopLoading()
    {
        if (!Navigation.IsFullyActive || Document.UnloadCounter != 0)
        {
            return;
        }

        Run(AbortOngoingNavigations);
        if (!Navigation.IsFullyActive)
        {
            return;
        }

        IFrameBinding.StopLoading(Document);
        Html.DynamicMarkupInsertion.For(Document).AbortActiveParser();
        if (state.StopLoading is { } stop)
        {
            stop();
        }
        else
        {
            Backend.StarlingScriptSession.ForRealm(Realm)?.AbortDocumentFetches();
        }
    }

    private void CancelDocumentRequest()
    {
        _pendingScriptUrl = null;
        if (_requestedDocument is not { } request)
        {
            return;
        }

        _requestedDocument = null;
        request.Cancel();
        if (IFrameBinding.HasPendingNavigation(Document))
        {
            IFrameBinding.StopLoading(Document);
        }
    }

    /// <summary>Abort the ongoing navigation after the host could not load its document.</summary>
    public void AbortNavigationThatLoadedNothing() => Run(AbortOngoingNavigations);

    // HTML "inform the navigation API about child navigable destruction".
    internal void ChildNavigableDestroyed() => Run(() =>
    {
        AbortOngoingNavigations();
        if (_upcomingTraversals.Count != 0)
        {
            foreach (var tracker in _upcomingTraversals.Values.ToArray())
            {
                RejectFinished(tracker, DomExceptionBinding.Make(Realm, "AbortError", "The frame was removed."));
            }
        }
    });

    private void AbortOngoingNavigation() => AbortOngoingNavigation(runScript: true);

    // HTML "abort the ongoing navigation".
    private void AbortOngoingNavigation(bool runScript)
    {
        CancelDocumentRequest();
        var navigateEvent = Navigation.OngoingNavigateEvent!;
        _focusAtStart = null;
        if (navigateEvent.IsBeingDispatched)
        {
            navigateEvent.DefaultPrevented = true;
        }

        AbortNavigateEvent(navigateEvent, DomExceptionBinding.Make(Realm, "AbortError", "The navigation was aborted."), runScript);
    }

    private void AbortNavigateEvent(NavigateEvent navigateEvent, JsValue reason) => AbortNavigateEvent(navigateEvent, reason, runScript: true);

    // HTML "abort a NavigateEvent". Without runScript, the signal's abort event and navigateerror
    // do not fire. Promise reactions still run later as microtasks.
    private void AbortNavigateEvent(NavigateEvent navigateEvent, JsValue reason, bool runScript)
    {
        // The abort signal and navigateerror can install a new tracker and transition.
        var tracker = _ongoingTracker;
        var transition = Navigation.Transition;
        _ongoingTracker = null;
        Navigation.OngoingNavigateEvent = null;
        if (runScript)
        {
            NavigationBindings.Script(navigateEvent).Signal.SignalAbort(Realm, reason);
        }

        if (tracker is not null)
        {
            RejectFinished(tracker, reason);
        }

        if (runScript)
        {
            var (source, line, column) = JsVm.CurrentLocation ?? ("", 0, 0);
            var error = new ErrorEventHost("navigateerror", default)
            {
                Message = ErrorMessage(reason),
                Error = reason,
                Filename = source.StartsWith('<') ? DocumentAddress.For(Document)?.InitialUrl ?? "" : source,
                Lineno = (uint)Math.Max(0, line),
                Colno = (uint)Math.Max(0, column),
            };
            ErrorReporting.TrackErrorEvent(Realm, error);
            Fire(Navigation, error);
        }

        if (transition is not null)
        {
            var promises = NavigationBindings.Promises(transition);
            Reject(promises.Committed, reason);
            Reject(promises.Finished, reason);
            ClearTransition(transition);
        }
    }

    private void ClearTransition(NavigationTransition transition)
    {
        if (ReferenceEquals(Navigation.Transition, transition))
        {
            Navigation.Transition = null;
        }
    }

    // The message of an ErrorEvent is implementation-defined. A getter or conversion that throws gives "".
    private string ErrorMessage(JsValue reason)
    {
        try
        {
            return reason.IsObject ? IdlMarshal.ToDomString(Realm, reason.AsObject.Get("message")) : IdlMarshal.ToDomString(Realm, reason);
        }
        catch (JsThrow)
        {
            return "";
        }
    }

    // ---- Focus and scroll ---------------------------------------------------------------

    // HTML "finish a NavigateEvent".
    private void Finish(NavigateEvent navigateEvent, bool didFulfill)
    {
        switch (navigateEvent.InterceptionState)
        {
            case NavigationInterceptionState.Finished or NavigationInterceptionState.None:
                return;
            case NavigationInterceptionState.Intercepted:
                navigateEvent.InterceptionState = NavigationInterceptionState.Finished;
                return;
        }

        ResetFocus(navigateEvent);
        if (didFulfill && navigateEvent.InterceptionState != NavigationInterceptionState.Scrolled
            && navigateEvent.ScrollBehavior != NavigationScrollBehavior.Manual)
        {
            ProcessScrollBehavior(navigateEvent);
        }

        navigateEvent.InterceptionState = NavigationInterceptionState.Finished;
    }

    // HTML "potentially reset the focus". A focus change since the navigate event fired counts as
    // "focus changed during ongoing navigation".
    private void ResetFocus(NavigateEvent navigateEvent)
    {
        var focusChanged = !ReferenceEquals(Document.FocusedElement, _focusAtStart);
        _focusAtStart = null;
        if (focusChanged || navigateEvent.FocusReset == NavigationFocusReset.Manual)
        {
            return;
        }

        // The focusing steps run for the autofocus delegate, else the body, else the document element. An
        // element with no focusable area leaves focus on the viewport.
        // The focusing steps do not scroll, unlike focus().
        var target = HtmlFocus.AutofocusDelegate(Document) ?? Document.HtmlBody ?? Document.DocumentElement;
        if (target is not null && HtmlFocus.FocusableArea(target) is not null)
        {
            HtmlFocus.FocusFromScript(target, new FocusOptions(PreventScroll: true, FocusVisible: null));
        }
        else
        {
            HtmlFocus.FocusViewport(Document, EventDispatch.Direct);
        }
    }

    // HTML "process scroll behavior". Starling keeps no scroll position in session history
    // entries, so a traversal has no position to restore.
    public void ProcessScrollBehavior(NavigateEvent navigateEvent)
    {
        navigateEvent.InterceptionState = NavigationInterceptionState.Scrolled;
        if (navigateEvent.NavigationType == NavigationType.Traverse)
        {
            return;
        }

        // The target element follows the indicated part; without an element the document scrolls to its top.
        if (NavigationTargets.SelectIndicatedPart(Document, History.Reload()) is IndicatedPart.Target { Element: var target })
        {
            Document.TargetElement = target;
            NodeBindings.ScrollIntoView(Realm, target, []);
        }
        else
        {
            Document.TargetElement = null;
            WindowBinding.LayoutHostForRealm(Realm)?.SetRootScrollOffset(0, 0);
        }
    }

    // ---- Trackers -------------------------------------------------------------------------

    private NavigationApiMethodTracker NavigateReloadTracker(JsValue info, SerializedValue state)
    {
        var tracker = NewTracker(null, info, state);
        tracker.Pending = !Navigation.EntriesAndEventsDisabled;
        return tracker;
    }

    private NavigationApiMethodTracker NewTracker(string? key, JsValue info, SerializedValue? state)
    {
        var finished = StreamPromises.New(Realm);
        StreamPromises.MarkAsHandled(finished);
        return new NavigationApiMethodTracker(key, info, state, StreamPromises.New(Realm), finished);
    }

    public void SetOngoingTrackerState(SerializedValue state)
    {
        if (_ongoingTracker is { } tracker)
        {
            tracker.State = state;
        }
    }

    private void CleanUp(NavigationApiMethodTracker tracker)
    {
        if (ReferenceEquals(_ongoingTracker, tracker))
        {
            _ongoingTracker = null;
        }
        else if (tracker.Key is { } key && _upcomingTraversals.TryGetValue(key, out var pending) && ReferenceEquals(tracker, pending))
        {
            _upcomingTraversals.Remove(key);
        }
    }

    private void NotifyCommitted(NavigationApiMethodTracker tracker, NavigationHistoryEntry entry)
    {
        tracker.CommittedTo = entry;
        if (tracker.State is { } state)
        {
            History.SetNavigationState(entry.SessionEntry.Id, state);
        }

        Resolve(tracker.Committed, IdlInterfaces.Wrap(Realm, entry));
    }

    private void ResolveFinished(NavigationApiMethodTracker tracker)
    {
        Resolve(tracker.Finished, IdlInterfaces.Wrap(Realm, tracker.CommittedTo));
        CleanUp(tracker);
    }

    private void RejectFinished(NavigationApiMethodTracker tracker, JsValue reason)
    {
        Reject(tracker.Committed, reason);
        Reject(tracker.Finished, reason);
        CleanUp(tracker);
    }

    // HTML "navigation API method tracker-derived result".
    private JsValue Result(NavigationApiMethodTracker tracker) =>
        tracker.Pending ? EarlyError("AbortError", "The navigation was aborted.") : Result(tracker.Committed, tracker.Finished);

    public JsValue EarlyError(string name, string message) => EarlyError(DomExceptionBinding.Make(Realm, name, message));

    private JsValue EarlyError(JsValue error) =>
        Result(StreamPromises.RejectedWith(Realm, error), StreamPromises.RejectedWith(Realm, error));

    private JsValue Result(JsPromise committed, JsPromise finished)
    {
        var result = new JsObject(Realm.ObjectPrototype);
        result.DefineOwnProperty("committed", PropertyDescriptor.Data(JsValue.Object(committed), writable: true, enumerable: true, configurable: true));
        result.DefineOwnProperty("finished", PropertyDescriptor.Data(JsValue.Object(finished), writable: true, enumerable: true, configurable: true));
        return JsValue.Object(result);
    }

    // ---- Helpers ----------------------------------------------------------------------

    public void Fire(EventTarget target, Event @event)
    {
        IdlInterfaces.Wrap(Realm, target);
        @event.IsTrusted = true;
        Run(() => target.DispatchEvent(@event));
    }

    // HTML "update document for history step application": hashchange fires from a queued task.
    private void FireHashChangeIfNeeded(string oldUrl, string newUrl)
    {
        if (HtmlNavigation.Plan(oldUrl, newUrl).HashChanged)
        {
            QueueTask(() =>
            {
                if (Navigation.IsFullyActive)
                {
                    WindowBinding.FireWindowEvent(Realm, new HashChangeEvent("hashchange") { OldURL = oldUrl, NewURL = newUrl });
                }
            });
        }
    }

    // Hand a navigation to another document to the host.
    private NavigationOutcome RequestDocument(DocumentNavigationRequest request)
    {
        if (state.RequestNavigation is not { } host)
        {
            return NavigationOutcome.CrossDocument;
        }

        CancelDocumentRequest();
        if (IFrameBinding.HasPendingNavigation(Document))
        {
            IFrameBinding.StopLoading(Document);
        }

        _requestedDocument = request;
        host(request);
        return NavigationOutcome.Handled;
    }

    // HTML "navigate to a javascript: URL". The script runs in a later task, and only when the script that
    // started the navigation belongs to this document's origin.
    private void NavigateToJavaScriptUrl(string url, Url.Origin initiator)
    {
        if (initiator != OwnOrigin || DocumentSandboxing.ScriptingDisabled(Document))
        {
            return;
        }

        // CSP §4.2.4 "Should navigation request of type be blocked": the Trusted
        // Types check may rewrite the URL, and a javascript: URL is inline script.
        string? checkedUrl = null;
        Run(() => checkedUrl = TrustedTypeSinks.JavaScriptUrl(Realm, url));
        if (checkedUrl is null || !InlineCsp.AllowsJavaScriptUrl(Realm, Document, checkedUrl))
        {
            return;
        }

        url = checkedUrl;

        var source = Uri.UnescapeDataString(url["javascript:".Length..]);
        var pending = _pendingScriptUrl = new object();
        QueueTask(() =>
        {
            if (!ReferenceEquals(_pendingScriptUrl, pending))
            {
                return;
            }

            _pendingScriptUrl = null;
            if (!Navigation.IsFullyActive || Realm.OwnerRuntime is not { } runtime)
            {
                return;
            }

            try
            {
                // The script's completion value is its result.
                var chunk = Starling.Js.Bytecode.JsCompiler.CompileForScriptEval(new Starling.Js.Parse.JsParser(source).ParseProgram(), "javascript:");
                var result = new JsVm(runtime).Run(chunk);

                // HTML "evaluate a javascript: URL": only a string result replaces the document, at its own URL.
                if (result.IsString && Navigation.IsFullyActive && _plannedForm is null)
                {
                    var current = History.Reload();
                    RequestDocument(new DocumentNavigationRequest.JavaScriptResult(result.AsString, CreatorOf(OwnOrigin, Document, current)));
                }
            }
            catch (JsThrow ex)
            {
                ErrorReporting.FireError(Realm, ex.Value, ex);
            }
            catch (Starling.Js.Parse.JsParseException ex)
            {
                ErrorReporting.FireError(Realm, Realm.NewSyntaxError(ex.Message), null);
            }
        });
    }

    public void OpenBackgroundLink(Element anchor, string href)
    {
        if (Resolve(href) is { } url)
        {
            OpenTab(null, url, Initiator(anchor, UserInvolvement.Activation), null, background: true);
        }
    }

    private void RequestTab(NavigableChoice.Tab tab, Element source, string url, UserInvolvement involvement, FormPostBody? post)
    {
        var name = tab.Name;
        var rel = source.GetAttribute("rel").AsSpan();
        foreach (var range in rel.SplitAny(" \t\n\f\r"))
        {
            if (rel[range].Equals("noopener", StringComparison.OrdinalIgnoreCase)
                || rel[range].Equals("noreferrer", StringComparison.OrdinalIgnoreCase))
            {
                name = null;
                break;
            }
        }

        OpenTab(name, url, Initiator(source, involvement), post, background: false);
    }

    private void OpenTab(string? name, string url, NavigationInitiator initiator, FormPostBody? post, bool background)
    {
        if (!initiator.UserActivation || state.TopLevel.RequestTab is not { } open
            || Document.ActiveSandboxingFlags.Has(SandboxingFlag.AuxiliaryNavigation)
            || Document.ActiveSandboxingFlags.Has(SandboxingFlag.PropagatesToAuxiliaryBrowsingContexts))
        {
            return;
        }

        var blob = UrlParser.Parse(url) is { IsOk: true, Value.IsBlob: true } parsed ? FileApiBinding.Resolve(Realm, parsed.Value) : null;
        open(name, new DocumentNavigationRequest.Load(url, Replace: false) { Initiator = initiator, Post = post, Blob = blob }, background);
    }

    // HTML "window open steps". Host tabs are isolated sessions, so they always have no opener.
    public JsValue OpenWindow(string url, string target, string features)
    {
        var destination = url.Length == 0 ? null : Resolve(url)
            ?? throw DomExceptionBinding.Throw(Realm, "SyntaxError", $"'{url}' is not a valid URL.");
        var (noOpener, noReferrer) = ParseWindowFeatures(features);
        var active = WindowBinding.HasTransientActivation(Realm);
        var initiator = Initiator(null, active ? UserInvolvement.Activation : UserInvolvement.None);
        if (noReferrer)
        {
            initiator = initiator with { ReferrerPolicy = Net.Fetch.ReferrerPolicy.NoReferrer };
        }

        var choice = ChooseNavigable(target.Length == 0 || (noOpener && !NavigationTargets.ChoosesTopLevelSelf(target)) ? "_blank" : target);
        if (choice is NavigableChoice.Tab tab)
        {
            if (active && state.TopLevel.RequestTab is not null)
            {
                WindowBinding.ConsumeActivation(Realm);
                OpenTab(noOpener ? null : tab.Name, destination ?? "about:blank", initiator, null, background: false);
            }

            return JsValue.Null;
        }

        if (choice is NavigableChoice.None)
        {
            return JsValue.Null;
        }

        var context = choice is NavigableChoice.Other other ? other.Target : this;
        if (destination is not null)
        {
            context.NavigateLocation(destination, replace: false, initiator);
        }

        return JsValue.Object(WindowProxies.For(Realm, context.Realm));
    }

    private static (bool NoOpener, bool NoReferrer) ParseWindowFeatures(ReadOnlySpan<char> features)
    {
        const string whitespace = " \t\n\f\r";
        const string separators = whitespace + ",=";
        var noOpener = false;
        var noReferrer = false;
        while (!(features = features.TrimStart(separators)).IsEmpty)
        {
            var name = Token(ref features);
            features = features.TrimStart(whitespace);
            var value = ReadOnlySpan<char>.Empty;
            if (!features.IsEmpty && features[0] == '=')
            {
                features = features.TrimStart(whitespace + "=");
                value = Token(ref features);
            }

            if (name.Equals("noopener", StringComparison.OrdinalIgnoreCase))
            {
                noOpener = Enabled(value);
            }
            else if (name.Equals("noreferrer", StringComparison.OrdinalIgnoreCase))
            {
                noReferrer = Enabled(value);
            }
        }

        return (noOpener || noReferrer, noReferrer);

        static ReadOnlySpan<char> Token(scoped ref ReadOnlySpan<char> text)
        {
            var end = text.IndexOfAny(separators);
            var token = end < 0 ? text : text[..end];
            text = text[token.Length..];
            return token;
        }

        static bool Enabled(ReadOnlySpan<char> value) => value.IsEmpty || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase) || ReflectedAttributes.ParseInteger(value.ToString()) is < 0 or > 0;
    }

    // HTML "the rules for choosing a navigable": existing frames take precedence over host tabs.
    private NavigableChoice ChooseNavigable(string target)
    {
        JsRealm? chosen;
        if (target.Length == 0 || target.Equals("_self", StringComparison.OrdinalIgnoreCase))
        {
            return new NavigableChoice.Current();
        }
        else if (target.Equals("_parent", StringComparison.OrdinalIgnoreCase))
        {
            chosen = IFrameBinding.ParentWindow(Realm) ?? Realm;
        }
        else if (target.Equals("_top", StringComparison.OrdinalIgnoreCase))
        {
            chosen = WindowProxies.TopOf(Realm);
        }
        else if (target.Equals("_blank", StringComparison.OrdinalIgnoreCase))
        {
            return new NavigableChoice.Tab(null);
        }
        else
        {
            chosen = IFrameBinding.FindNavigable(Realm, target) ?? IFrameBinding.FindNavigable(WindowProxies.TopOf(Realm), target);
        }

        if (chosen is null)
        {
            return new NavigableChoice.Tab(target);
        }

        if (ReferenceEquals(chosen, Realm))
        {
            return new NavigableChoice.Current();
        }

        return DocumentSandboxing.AllowedToNavigate(Realm, chosen) && NavigationBindings.For(WindowBinding.AssociatedDocument(chosen)) is { } context
            ? new NavigableChoice.Other(context)
            : new NavigableChoice.None();
    }

    private abstract record NavigableChoice
    {
        public sealed record Tab(string? Name) : NavigableChoice;

        public sealed record Current : NavigableChoice;

        public sealed record Other(NavigationContext Target) : NavigableChoice;

        public sealed record None : NavigableChoice;
    }

    private AbortSignalObject NewSignal()
    {
        return AbortSignalObject.Create(Realm);
    }

    // Web IDL "invoke a callback function" whose return type is a promise type.
    private JsPromise Invoke(JsValue callback, JsValue[] arguments)
    {
        try
        {
            var returned = AbstractOperations.Call(Realm.ActiveVm, callback, JsValue.Undefined, arguments);
            return returned.IsObject && returned.AsObject is JsPromise promise && ReferenceEquals(promise.GetPrototypeOf(), Realm.PromisePrototype)
                ? promise
                : StreamPromises.ResolvedWith(Realm, returned);
        }
        catch (JsThrow ex)
        {
            return StreamPromises.RejectedWith(Realm, ex.Value);
        }
    }

    // Web IDL "wait for all".
    private void WaitForAll(List<JsPromise> promises, Action success, Action<JsValue> failure)
    {
        var fulfilled = 0;
        var rejected = false;
        foreach (var promise in promises)
        {
            StreamPromises.Upon(Realm, promise, _ =>
            {
                if (++fulfilled == promises.Count)
                {
                    Run(success);
                }
            }, reason =>
            {
                if (!rejected)
                {
                    rejected = true;
                    Run(() => failure(reason));
                }
            });
        }
    }

    private void Resolve(JsPromise promise, JsValue value)
    {
        if (StreamPromises.IsPending(promise))
        {
            StreamPromises.Resolve(Realm, promise, value);
        }
    }

    private void Reject(JsPromise promise, JsValue reason)
    {
        if (StreamPromises.IsPending(promise))
        {
            StreamPromises.Reject(Realm, promise, reason);
        }
    }

    private void QueueTask(Action task)
    {
        if (MessagingBinding.TryQueueTask(Realm, () => Run(task)))
        {
            return;
        }

        // A frame window has no task queue of its own; its tasks run on its ancestor's loop.
        WindowEventLoop.Post(Realm, () => Run(task));
    }

    private SessionHistoryEntry? ClosestEntryWithKey(string key)
    {
        SessionHistoryEntry? closest = null;
        var distance = int.MaxValue;
        var entries = History.EntryList;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Key == key && Math.Abs(i - History.Index) < distance)
            {
                closest = entries[i];
                distance = Math.Abs(i - History.Index);
            }
        }

        return closest;
    }
}
