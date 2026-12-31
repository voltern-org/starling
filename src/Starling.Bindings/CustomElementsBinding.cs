// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// HTML §4.13 custom elements: <c>window.customElements</c>, the HTML element
/// constructor steps, upgrades, form-associated custom elements, customized
/// built-in elements, scoped registries and custom element reactions.
/// </summary>

internal static class CustomElementsBinding
{
    private static readonly ConditionalWeakTable<JsRealm, CustomElementRegistry> Registries = new();

    public static void Install(JsRuntime runtime, Document document)
    {
        var realm = runtime.Realm;
        FormDataEventBindings.InstallHandler(document, realm);
        if (Registries.TryGetValue(realm, out var existing))
        {
            existing.Attach(document);
            return;
        }

        var proto = new JsObject(realm.ObjectPrototype);
        var instance = new RegistryObject(proto, runtime, document, scoped: false);
        var registry = instance.Registry;
        Registries.Add(realm, registry);
        ElementInternalsBindings.Install(realm);
        PopoverBindings.Install(realm);
        DialogBindings.Install(realm);
        MediaBindings.InstallWithEventTargets(realm);
        EncryptedMediaBindings.InstallWithClearKey(realm);
        CommandBindings.Install(realm);
        FormDataEventBindings.Install(realm);

        var ctor = new JsNativeFunction(realm, "CustomElementRegistry", 0, (receiver, _) =>
        {
            if (!AbstractOperations.IsNativeConstruct(receiver))
            {
                throw new JsThrow(realm.NewTypeError("CustomElementRegistry requires new."));
            }

            var prototype = AbstractOperations.Get(realm.ActiveVm ?? new JsVm(runtime), receiver.AsObject, "prototype");
            return JsValue.Object(new RegistryObject(prototype.IsObject ? prototype.AsObject : proto,
                runtime, registry.Document, scoped: true));
        }, isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(proto, "CustomElementRegistry");
        realm.GlobalObject.DefineOwnProperty("CustomElementRegistry",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        CustomElementRegistry Receiver(JsValue thisV) =>
            thisV.IsObject && thisV.AsObject is RegistryObject owner
                ? owner.Registry
                : throw new JsThrow(realm.NewTypeError("Illegal invocation"));

        EventTargetBinding.DefineMethod(realm, proto, "define", (thisV, args) =>
        {
            var self = Receiver(thisV);
            self.Define(
                IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 0)),
                IdlMarshal.Argument(args, 1),
                IdlMarshal.Argument(args, 2));
            return JsValue.Undefined;
        }, length: 2);
        EventTargetBinding.DefineMethod(realm, proto, "get", (thisV, args) =>
            Receiver(thisV).Get(IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 0))), length: 1);
        EventTargetBinding.DefineMethod(realm, proto, "getName", (thisV, args) =>
            Receiver(thisV).GetName(IdlMarshal.Argument(args, 0)), length: 1);
        EventTargetBinding.DefineMethod(realm, proto, "whenDefined", (thisV, args) =>
            Receiver(thisV).WhenDefined(IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 0))), length: 1);
        EventTargetBinding.DefineMethod(realm, proto, "upgrade", (thisV, args) =>
        {
            var self = Receiver(thisV);
            self.Upgrade(DomWrappers.UnwrapNode(IdlMarshal.Argument(args, 0))
                ?? throw new JsThrow(realm.NewTypeError("Failed to execute 'upgrade': parameter 1 is not of type 'Node'.")));
            return JsValue.Undefined;
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, proto, "initialize", (thisV, args) =>
        {
            var self = Receiver(thisV);
            self.Initialize(IdlMarshal.RequireInterface<Node>(realm, args, 0, "initialize", "Node", 1));
            return JsValue.Undefined;
        }, length: 1);

        // HTML §3.2.3. Reflecting this attribute does not change the registry
        // chosen when the element was created.
        const string property = "htmlCustomElementRegistry";
        IdlInterfaces.Accessor(realm, realm.HtmlElementPrototype!, property,
            receiver => JsValue.String(IdlMarshal.Receiver<Element>(realm, receiver, "HTMLElement", property)
                .GetAttribute("customelementregistry") ?? ""),
            (receiver, value) => IdlMarshal.Receiver<Element>(realm, receiver, "HTMLElement", property)
                .SetAttribute("customelementregistry", IdlMarshal.ToDomString(realm, value)));

        realm.GlobalObject.DefineOwnProperty("customElements",
            PropertyDescriptor.Data(JsValue.Object(instance), writable: true, enumerable: true, configurable: true));
    }

    /// <summary>The HTML element constructor steps (HTML §3.2.3) of the
    /// interface object <paramref name="activeFunction"/>. A native constructor
    /// receives NewTarget as its receiver.</summary>
    internal static JsValue ConstructHtmlElement(JsRealm realm, JsObject activeFunction, JsValue thisV)
    {
        if (!AbstractOperations.IsNativeConstruct(thisV)
            || ReferenceEquals(thisV.AsObject, activeFunction)
            || !Registries.TryGetValue(realm, out var registry)
            || registry.ByConstructor(thisV.AsObject) is not { } definition)
        {
            throw new JsThrow(realm.NewTypeError("Illegal constructor"));
        }

        // An autonomous custom element must extend HTMLElement itself, and a
        // customized built-in the interface of the element it extends. Several
        // tags share an interface, so compare the fixed prototype property.
        if (definition.IsAutonomous
            ? !ReferenceEquals(activeFunction, realm.HtmlElementConstructor)
            : realm.HtmlInterfacePrototypesByTag?.GetValueOrDefault(definition.LocalName) is not { } expected
                || activeFunction.GetOwnPropertyDescriptor("prototype") is not { } own
                || !own.Value.IsObject
                || !ReferenceEquals(own.Value.AsObject, expected))
        {
            throw new JsThrow(realm.NewTypeError("Illegal constructor"));
        }

        return definition.Registry.ConstructElement(definition, thisV.AsObject);
    }

    /// <summary>document.createElement and createElementNS: "create an element"
    /// with the synchronous custom elements flag set. Returns null when no
    /// definition applies, so the caller keeps <paramref name="created"/>.</summary>
    internal static JsValue? CreateDefinedElement(Document document, Element created)
    {
        if (created.CustomElementState != CustomElementState.Undefined
            || CustomElementRegistry.Lookup(created) is not { } definition)
        {
            return null;
        }

        return definition.Registry.CreateSynchronously(definition, document, created);
    }

    private sealed class RegistryObject : JsObject
    {
        public RegistryObject(JsObject prototype, JsRuntime runtime, Document document, bool scoped) : base(prototype)
        {
            Registry = new CustomElementRegistry(runtime, document, this, scoped);
        }

        public CustomElementRegistry Registry { get; }
    }

    internal static JsValue RegistryOf(Node node) =>
        CustomElementRegistries.Of(node) is CustomElementRegistry registry
            ? JsValue.Object(registry.Instance) : JsValue.Null;

    internal static CustomElementRegistryMode RegistryOption(JsRealm realm, Document? document, JsValue value)
    {
        if (value.IsUndefined)
        {
            return CustomElementRegistryMode.For(document?.CustomElementHost);
        }

        if (value.IsNull)
        {
            return CustomElementRegistryMode.Null;
        }

        if (!value.IsObject || value.AsObject is not RegistryObject owner)
        {
            throw new JsThrow(realm.NewTypeError("Expected a CustomElementRegistry."));
        }

        var registry = owner.Registry;
        if (!registry.IsScoped && document?.CustomElementHost != registry)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "The global registry belongs to another document.");
        }

        if (document is { CustomElementHost: null })
        {
            document.ScopedReactionHost ??= registry;
        }
        return CustomElementRegistryMode.For(registry);
    }

    // DOM §4.5 flatten element creation options. A legacy string supplies no is value.
    internal static (string? Is, CustomElementRegistryMode Registry) CreationOptions(
        JsRealm realm, Document document, JsValue[] args, int index)
    {
        var options = IdlMarshal.Argument(args, index);
        if (!options.IsObject)
        {
            return (null, CustomElementRegistryMode.For(document.CustomElementHost));
        }

        var registry = options.AsObject.Get("customElementRegistry");
        var mode = RegistryOption(realm, document, registry);
        var isValue = options.AsObject.Get("is");
        var name = isValue.IsUndefined ? null : IdlMarshal.ToDomString(realm, isValue);
        if (name is not null && !registry.IsUndefined)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "A customized built-in cannot specify a registry.");
        }

        return (name, mode);
    }

    /// <summary>HTML §4.13.7.1 <c>attachInternals()</c>, checked against the
    /// element's registry.</summary>
    internal static ElementInternals AttachInternals(JsRealm realm, Element element)
    {
        if (CustomElementRegistries.Of(element) is not CustomElementRegistry registry)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "attachInternals() is only for autonomous custom elements.");
        }

        return registry.AttachInternals(element);
    }

    /// <summary>Runs <paramref name="action"/> with an empty custom element
    /// reactions stack, as a script that runs inside a DOM operation would:
    /// its own DOM calls run their reactions when they return.</summary>
    internal static void RunIsolated(JsRealm realm, Action action)
    {
        if (!Registries.TryGetValue(realm, out var registry))
        {
            action();
            return;
        }

        registry.RunIsolated(action);
    }
}

internal sealed class CustomElementDefinition(CustomElementRegistry registry, string name, string localName, JsObject constructor)
{
    public CustomElementRegistry Registry { get; } = registry;

    public string Name { get; } = name;

    /// <summary>The element's local name: the name itself, or the extended
    /// element of a customized built-in.</summary>
    public string LocalName { get; } = localName;

    public bool IsAutonomous => Name == LocalName;

    public JsObject Constructor { get; } = constructor;

    public HashSet<string> ObservedAttributes { get; } = new(StringComparer.Ordinal);

    public JsValue ConnectedCallback { get; set; } = JsValue.Undefined;

    public JsValue DisconnectedCallback { get; set; } = JsValue.Undefined;

    public JsValue AdoptedCallback { get; set; } = JsValue.Undefined;

    public JsValue ConnectedMoveCallback { get; set; } = JsValue.Undefined;

    public JsValue AttributeChangedCallback { get; set; } = JsValue.Undefined;

    public bool FormAssociated { get; set; }

    public bool DisableInternals { get; set; }

    public bool DisableShadow { get; set; }

    public JsValue FormAssociatedCallback { get; set; } = JsValue.Undefined;

    public JsValue FormResetCallback { get; set; } = JsValue.Undefined;

    public JsValue FormDisabledCallback { get; set; } = JsValue.Undefined;

    public JsValue FormStateRestoreCallback { get; set; } = JsValue.Undefined;

    /// <summary>Elements being upgraded, innermost last. A null entry is the
    /// "already constructed" marker.</summary>
    public List<Element?> ConstructionStack { get; } = new();
}

internal sealed class CustomElementRegistry : ICustomElementHost
{
    private static readonly ConditionalWeakTable<JsAgent, AgentState> Agents = new();
    private readonly AgentState _agent;
    private readonly List<WeakReference<Document>>? _documents;
    private readonly JsRuntime _runtime;
    private readonly JsRealm _realm;
    private Document _document;
    private readonly Dictionary<string, CustomElementDefinition> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<JsObject, CustomElementDefinition> _byConstructor = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, JsPromise> _whenDefined = new(StringComparer.Ordinal);
    private bool _definitionRunning;

    // HTML §4.13.6 shares reactions and the active constructor map across
    // every registry and window of one agent.
    private sealed class AgentState
    {
        public readonly ConditionalWeakTable<Element, ElementReactions> Reactions = new();
        public readonly Dictionary<JsObject, (CustomElementRegistry Registry, Document Document)> Active =
            new(ReferenceEqualityComparer.Instance);
        public bool HasDefinitions;
        public bool HasScopes;
        public int ScopeDepth;
        public List<Element>? Queue;
        public List<Element>? BackupQueue;
    }

    public CustomElementRegistry(JsRuntime runtime, Document document, JsObject instance, bool scoped)
    {
        _runtime = runtime;
        _realm = runtime.Realm;
        _document = document;
        Instance = instance;
        _agent = Agents.GetOrCreateValue(_realm.Agent);
        if (scoped)
        {
            _agent.HasScopes = true;
            _documents = [];
        }
        else
        {
            document.CustomElementHost = this;
        }
    }

    public JsObject Instance { get; }

    public Document Document => _document;
    public bool HasDefinitions => _agent.HasDefinitions;
    public bool IsScoped => _documents is not null;
    public bool NeedsConnectionSteps => _agent.HasDefinitions || _agent.HasScopes;

    public void Associate(Document document)
    {
        if (_documents is null)
        {
            return;
        }

        for (var i = _documents.Count - 1; i >= 0; i--)
        {
            if (!_documents[i].TryGetTarget(out var existing))
            {
                _documents.RemoveAt(i);
            }
            else if (existing == document)
            {
                return;
            }
        }
        _documents.Add(new(document));
    }

    public void Attach(Document document)
    {
        if (ReferenceEquals(_document.CustomElementHost, this))
        {
            _document.CustomElementHost = null;
        }

        _document = document;
        document.CustomElementHost = this;
    }

    private JsVm Vm => _realm.ActiveVm ?? new JsVm(_runtime);

    public CustomElementDefinition? ByConstructor(JsObject constructor) =>
        _agent.Active.TryGetValue(constructor, out var active)
            ? active.Registry._byConstructor.GetValueOrDefault(constructor) : _byConstructor.GetValueOrDefault(constructor);

    /// <summary>HTML "look up a custom element definition".</summary>
    public CustomElementDefinition? Lookup(string @namespace, string localName, string? isValue)
    {
        if (@namespace != Element.HtmlNamespace)
        {
            return null;
        }

        if (_byName.TryGetValue(localName, out var autonomous) && autonomous.LocalName == localName)
        {
            return autonomous;
        }

        return isValue is not null && _byName.TryGetValue(isValue, out var customized) && customized.LocalName == localName
            ? customized
            : null;
    }

    public static CustomElementDefinition? Lookup(Element element) =>
        (CustomElementRegistries.Of(element) as CustomElementRegistry)?.Lookup(element.Namespace, element.LocalName, element.IsValue);

    // ---- CustomElementRegistry members -----------------------------------

    public void Define(string name, JsValue constructor, JsValue options)
    {
        // Web IDL converts the options dictionary before the method steps run.
        var vm = Vm;
        string? extends = null;
        if (options.IsObject && AbstractOperations.Get(vm, options.AsObject, "extends") is { IsUndefined: false } extendsValue)
        {
            extends = IdlMarshal.ToDomString(_realm, extendsValue);
        }
        else if (!options.IsNullish && !options.IsObject)
        {
            throw new JsThrow(_realm.NewTypeError("Failed to execute 'define': parameter 3 is not an object."));
        }

        if (!AbstractOperations.IsConstructor(constructor))
        {
            throw new JsThrow(_realm.NewTypeError("Failed to execute 'define': parameter 2 is not a constructor."));
        }

        if (!CustomElementNames.IsValid(name))
        {
            throw DomExceptionBinding.Throw(_realm, "SyntaxError", $"'{name}' is not a valid custom element name.");
        }

        if (_byName.ContainsKey(name))
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError", $"'{name}' has already been defined as a custom element.");
        }

        var ctor = constructor.AsObject;
        if (_byConstructor.ContainsKey(ctor))
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError", "This constructor has already been used with this registry.");
        }

        var localName = name;
        if (extends is not null)
        {
            if (IsScoped || CustomElementNames.IsValid(extends) || !IsKnownHtmlElement(extends))
            {
                throw DomExceptionBinding.Throw(_realm, "NotSupportedError", $"'{extends}' is not a built-in element that can be extended.");
            }

            localName = extends;
        }

        if (_definitionRunning)
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError", "A custom element definition is already running.");
        }

        var definition = new CustomElementDefinition(this, name, localName, ctor);
        _definitionRunning = true;
        try
        {
            var prototype = AbstractOperations.Get(vm, ctor, "prototype");
            if (!prototype.IsObject)
            {
                throw new JsThrow(_realm.NewTypeError("The custom element constructor's prototype is not an object."));
            }

            definition.ConnectedCallback = LifecycleCallback(vm, prototype.AsObject, "connectedCallback");
            definition.DisconnectedCallback = LifecycleCallback(vm, prototype.AsObject, "disconnectedCallback");
            definition.AdoptedCallback = LifecycleCallback(vm, prototype.AsObject, "adoptedCallback");
            definition.ConnectedMoveCallback = LifecycleCallback(vm, prototype.AsObject, "connectedMoveCallback");
            definition.AttributeChangedCallback = LifecycleCallback(vm, prototype.AsObject, "attributeChangedCallback");
            if (!definition.AttributeChangedCallback.IsUndefined)
            {
                var observed = AbstractOperations.Get(vm, ctor, "observedAttributes");
                if (!observed.IsUndefined)
                {
                    foreach (var attribute in StringSequence(vm, observed, "observedAttributes"))
                    {
                        definition.ObservedAttributes.Add(attribute);
                    }
                }
            }

            var disabledFeatures = AbstractOperations.Get(vm, ctor, "disabledFeatures");
            if (!disabledFeatures.IsUndefined)
            {
                foreach (var feature in StringSequence(vm, disabledFeatures, "disabledFeatures"))
                {
                    definition.DisableInternals |= feature == "internals";
                    definition.DisableShadow |= feature == "shadow";
                }
            }

            definition.FormAssociated = JsValue.ToBoolean(AbstractOperations.Get(vm, ctor, "formAssociated"));
            if (definition.FormAssociated)
            {
                definition.FormAssociatedCallback = LifecycleCallback(vm, prototype.AsObject, "formAssociatedCallback");
                definition.FormResetCallback = LifecycleCallback(vm, prototype.AsObject, "formResetCallback");
                definition.FormDisabledCallback = LifecycleCallback(vm, prototype.AsObject, "formDisabledCallback");
                definition.FormStateRestoreCallback = LifecycleCallback(vm, prototype.AsObject, "formStateRestoreCallback");
            }
        }
        finally
        {
            _definitionRunning = false;
        }

        _byName.Add(name, definition);
        _byConstructor.Add(ctor, definition);

        _agent.HasDefinitions = true;
        using (new CustomElementReactionScope(this))
        {
            if (_documents is null)
            {
                UpgradeCandidates(_document);
            }
            else
            {
                foreach (var weak in _documents)
                {
                    if (weak.TryGetTarget(out var document))
                    {
                        UpgradeCandidates(document);
                    }
                }
            }
        }

        void UpgradeCandidates(Document document)
        {
            foreach (var node in document.ShadowIncludingDescendants())
            {
                if (node is Element { CustomElementState: CustomElementState.Undefined } element
                    && CustomElementRegistries.Of(element) == this
                    && element.Namespace == Element.HtmlNamespace
                    && element.LocalName == definition.LocalName
                    && (definition.IsAutonomous || element.IsValue == definition.Name))
                {
                    EnqueueReaction(element, new Reaction.Upgrade(definition));
                }
            }
        }

        if (_whenDefined.Remove(name, out var promise))
        {
            PromiseCtor.Resolve(_realm, promise, JsValue.Object(ctor));
        }
    }

    // An extended element must have an interface other than HTMLUnknownElement.
    // Element interfaces are found by exact, lowercase local name.
    private bool IsKnownHtmlElement(string localName) =>
        localName == localName.ToLowerInvariant()
        && _realm.HtmlInterfacePrototypesByTag?.GetValueOrDefault(localName) is { } prototype
        && !ReferenceEquals(prototype, _realm.HtmlUnknownElementPrototype);

    public JsValue Get(string name) =>
        _byName.TryGetValue(name, out var definition) ? JsValue.Object(definition.Constructor) : JsValue.Undefined;

    public JsValue GetName(JsValue constructor)
    {
        if (!AbstractOperations.IsCallable(constructor))
        {
            throw new JsThrow(_realm.NewTypeError("Failed to execute 'getName': parameter 1 is not a function."));
        }

        return _byConstructor.TryGetValue(constructor.AsObject, out var definition)
            ? JsValue.String(definition.Name)
            : JsValue.Null;
    }

    public JsValue WhenDefined(string name)
    {
        if (!CustomElementNames.IsValid(name))
        {
            var rejected = new JsPromise(_realm.PromisePrototype);
            PromiseCtor.Reject(_realm, rejected,
                DomExceptionBinding.Make(_realm, "SyntaxError", $"'{name}' is not a valid custom element name."));
            return JsValue.Object(rejected);
        }

        if (_byName.TryGetValue(name, out var definition))
        {
            var resolved = new JsPromise(_realm.PromisePrototype);
            PromiseCtor.Resolve(_realm, resolved, JsValue.Object(definition.Constructor));
            return JsValue.Object(resolved);
        }

        if (!_whenDefined.TryGetValue(name, out var pending))
        {
            pending = new JsPromise(_realm.PromisePrototype);
            _whenDefined.Add(name, pending);
        }

        return JsValue.Object(pending);
    }

    // HTML §4.13.4. Initialization skips nested shadow trees. An upgrade
    // explicitly requested via upgrade(root) visits those trees too.
    public void Initialize(Node root)
    {
        if (!IsScoped && (root is Document || root.OwnerDocument?.CustomElementHost != this))
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError", "The root must belong to this registry's document.");
        }

        using var scope = new CustomElementReactionScope(this);
        var mode = CustomElementRegistryMode.For(this);
        if (root is Document { CustomElementHost: null } document)
        {
            document.CustomElementHost = this;
        }
        else if (root is ShadowRoot shadow && CustomElementRegistries.Of(shadow) is null)
        {
            shadow.RegistryMode = mode;
        }
        if (root.OwnerDocument is { CustomElementHost: null } owner)
        {
            owner.ScopedReactionHost ??= this;
        }

        for (Node? node = root; node is not null; node = node.NextInSubtree(root))
        {
            if (node is Element element)
            {
                if (CustomElementRegistries.Of(element) is null)
                {
                    element.RegistryMode = mode;
                    if (element.OwnerDocument is { } target)
                    {
                        Associate(target);
                    }
                }
                if (element.CustomElementState == CustomElementState.Undefined && CustomElementRegistries.Of(element) == this)
                {
                    TryToUpgrade(element);
                }
            }
        }
    }

    public void Upgrade(Node root)
    {
        using var scope = new CustomElementReactionScope(this);
        if (root is Element { CustomElementState: CustomElementState.Undefined } rootElement
            && CustomElementRegistries.Of(rootElement) == this)
        {
            TryToUpgrade(rootElement);
        }

        foreach (var node in root.ShadowIncludingDescendants())
        {
            if (node is Element { CustomElementState: CustomElementState.Undefined } element
                && CustomElementRegistries.Of(element) == this)
            {
                TryToUpgrade(element);
            }
        }
    }

    private JsValue LifecycleCallback(JsVm vm, JsObject prototype, string name)
    {
        var callback = AbstractOperations.Get(vm, prototype, name);
        if (!callback.IsUndefined && !AbstractOperations.IsCallable(callback))
        {
            throw new JsThrow(_realm.NewTypeError($"The '{name}' property of the custom element prototype is not a function."));
        }

        return callback;
    }

    // Web IDL conversion to sequence<DOMString>.
    private List<string> StringSequence(JsVm vm, JsValue iterable, string name)
    {
        if (!iterable.IsObject)
        {
            throw new JsThrow(_realm.NewTypeError($"{name} is not iterable."));
        }

        var result = new List<string>();
        var record = AbstractOperations.GetIterator(_realm, vm, iterable);
        while (AbstractOperations.IteratorStep(_realm, vm, ref record) is { } step)
        {
            result.Add(IdlMarshal.ToDomString(_realm, AbstractOperations.IteratorValue(vm, step)));
        }

        return result;
    }

    // ---- Element creation and upgrades ----------------------------------

    /// <summary>HTML element constructor steps 6 to 10 for a definition found
    /// from NewTarget.</summary>
    public JsValue ConstructElement(CustomElementDefinition definition, JsObject newTarget)
    {
        var prototypeValue = AbstractOperations.Get(Vm, newTarget, "prototype");
        var prototype = prototypeValue.IsObject
            ? prototypeValue.AsObject
            : (AbstractOperations.GetFunctionRealm(_realm, newTarget).HtmlElementPrototype ?? _realm.HtmlElementPrototype!);

        if (definition.ConstructionStack.Count == 0)
        {
            var document = _agent.Active.TryGetValue(newTarget, out var active) ? active.Document : _document;
            var created = document.CreateElement(definition.LocalName);
            created.RegistryMode = CustomElementRegistryMode.For(this);
            if (!definition.IsAutonomous)
            {
                created.SetIsValue(definition.Name);
            }

            created.CustomElementState = CustomElementState.Custom;
            _agent.Reactions.GetOrCreateValue(created).Definition = definition;
            if (definition.FormAssociated)
            {
                created.MakeFormAssociated();
            }

            return JsValue.Object(DomWrappers.WrapWithProto(_realm, created, prototype));
        }

        if (definition.ConstructionStack[^1] is not { } element)
        {
            throw new JsThrow(_realm.NewTypeError("The custom element constructor called super() more than once."));
        }

        var wrapper = DomWrappers.Wrap(_realm, element);
        wrapper.SetPrototypeOf(prototype);
        definition.ConstructionStack[^1] = null;
        return JsValue.Object(wrapper);
    }

    /// <summary>"Create an element" with the synchronous custom elements flag
    /// set: run the constructor now, and fall back to a failed
    /// HTMLUnknownElement when it throws or breaks the conformance rules.</summary>
    public JsValue CreateSynchronously(CustomElementDefinition definition, Document document, Element created)
    {
        // A customized built-in is created as the built-in element, then
        // upgraded at once.
        if (!definition.IsAutonomous)
        {
            try
            {
                RunUpgrade(created, definition);
            }
            catch (JsThrow ex)
            {
                Report(ex.Value, definition.Constructor);
            }

            return JsValue.Object(DomWrappers.Wrap(_realm, created));
        }

        try
        {
            var result = Construct(definition, document, this);
            if (DomWrappers.UnwrapElement(result) is not { } element || element.Namespace != Element.HtmlNamespace)
            {
                throw new JsThrow(_realm.NewTypeError("The custom element constructor did not return an HTMLElement."));
            }

            if (element.Attributes.Count > 0 || element.FirstChild is not null || element.ParentNode is not null
                || !ReferenceEquals(element.OwnerDocument, document) || element.LocalName != created.LocalName)
            {
                throw DomExceptionBinding.Throw(_realm, "NotSupportedError",
                    "The result of a custom element constructor must have no attributes, children or parent.");
            }

            element.CompleteCustomElementCreation(created);
            return result;
        }
        catch (JsThrow ex)
        {
            Report(ex.Value, definition.Constructor);
            created.CustomElementState = CustomElementState.Failed;
            return JsValue.Object(DomWrappers.Wrap(_realm, created));
        }
    }

    private JsValue Construct(CustomElementDefinition definition, Document document, CustomElementRegistry? registry)
    {
        var ctor = definition.Constructor;
        var nested = _agent.Active.TryGetValue(ctor, out var previous);
        if (registry is null)
        {
            _agent.Active.Remove(ctor);
        }
        else
        {
            _agent.Active[ctor] = (registry, document);
        }
        try
        {
            return AbstractOperations.Construct(Vm, JsValue.Object(ctor), []);
        }
        finally
        {
            if (nested)
            {
                _agent.Active[ctor] = previous;
            }
            else
            {
                _agent.Active.Remove(ctor);
            }
        }
    }

    private void TryToUpgrade(Element element)
    {
        if (Lookup(element) is { } definition)
        {
            EnqueueReaction(element, new Reaction.Upgrade(definition));
        }
    }

    // HTML §4.13.5 upgrade an element.
    private void RunUpgrade(Element element, CustomElementDefinition definition)
    {
        if (element.CustomElementState is not (CustomElementState.Undefined or CustomElementState.Uncustomized))
        {
            return;
        }

        var data = _agent.Reactions.GetOrCreateValue(element);
        data.Definition = definition;
        element.CustomElementState = CustomElementState.Failed;
        foreach (var attribute in element.Attributes.ToArray())
        {
            EnqueueCallback(element, definition.AttributeChangedCallback, definition, attribute.LocalName,
                JsValue.Null, JsValue.String(attribute.Value), attribute.Namespace);
        }

        if (element.IsConnectedToDocument)
        {
            EnqueueCallback(element, definition.ConnectedCallback);
        }

        if (definition.FormAssociated)
        {
            element.MakeFormAssociated();
        }

        definition.ConstructionStack.Add(element);
        try
        {
            if (definition.DisableShadow && element.ShadowRoot is not null)
            {
                throw DomExceptionBinding.Throw(_realm, "NotSupportedError",
                    "The custom element definition disables shadow roots, but the element has one.");
            }

            element.CustomElementState = CustomElementState.Precustomized;
            // Earlier reactions can adopt this element after its upgrade was
            // enqueued. The constructor map uses its registry at upgrade time.
            var result = Construct(definition, element.OwnerDocument ?? _document,
                CustomElementRegistries.Of(element) as CustomElementRegistry);
            if (!result.IsObject || !ReferenceEquals(result.AsObject, DomWrappers.Wrap(_realm, element)))
            {
                throw new JsThrow(_realm.NewTypeError("The custom element constructor did not return the element being upgraded."));
            }
        }
        catch
        {
            element.CustomElementState = CustomElementState.Failed;
            element.ClearFormAssociated();
            data.Definition = null;
            data.Queue.Clear();
            throw;
        }
        finally
        {
            definition.ConstructionStack.RemoveAt(definition.ConstructionStack.Count - 1);
        }

        element.CustomElementState = CustomElementState.Custom;
        HtmlFormControls.UpdateFormAssociatedState(element);
    }

    // ---- Reactions ------------------------------------------------------

    public void EnterReactionScope() => _agent.ScopeDepth++;

    public void LeaveReactionScope()
    {
        if (--_agent.ScopeDepth > 0 || _agent.Queue is not { } queue)
        {
            return;
        }

        _agent.Queue = null;
        Invoke(queue);
    }

    public void RunIsolated(Action action)
    {
        var (depth, queue) = (_agent.ScopeDepth, _agent.Queue);
        (_agent.ScopeDepth, _agent.Queue) = (0, null);
        try
        {
            action();
        }
        finally
        {
            (_agent.ScopeDepth, _agent.Queue) = (depth, queue);
        }
    }

    public void Connected(Element element)
    {
        if (element.CustomElementState != CustomElementState.Custom)
        {
            TryToUpgrade(element);
        }
        else
        {
            EnqueueCallback(element, DefinitionOf(element)?.ConnectedCallback ?? JsValue.Undefined);
            HtmlFormControls.UpdateFormAssociatedState(element);
        }
    }

    public void Disconnected(Element element)
    {
        EnqueueCallback(element, DefinitionOf(element)?.DisconnectedCallback ?? JsValue.Undefined);
        HtmlFormControls.UpdateFormAssociatedState(element);
    }

    public void Adopted(Element element, Document oldDocument, Document newDocument) =>
        EnqueueCallback(element, DefinitionOf(element)?.AdoptedCallback ?? JsValue.Undefined,
            JsValue.Object(DomWrappers.Wrap(_realm, oldDocument)), JsValue.Object(DomWrappers.Wrap(_realm, newDocument)));

    public void AttributeChanged(Element element, AttrNode attribute, string? oldValue, string? newValue)
    {
        if (DefinitionOf(element) is { } definition)
        {
            EnqueueCallback(element, definition.AttributeChangedCallback, definition, attribute.LocalName,
                oldValue is null ? JsValue.Null : JsValue.String(oldValue),
                newValue is null ? JsValue.Null : JsValue.String(newValue),
                attribute.Namespace);
        }
    }

    public void Created(Element element) => TryToUpgrade(element);

    // HTML "enqueue a custom element callback reaction" for connectedMoveCallback:
    // without one, the element gets disconnectedCallback then connectedCallback.
    public void Moved(Element element)
    {
        if (DefinitionOf(element) is not { } definition)
        {
            return;
        }

        if (!definition.ConnectedMoveCallback.IsUndefined)
        {
            EnqueueCallback(element, definition.ConnectedMoveCallback);
            return;
        }

        EnqueueCallback(element, definition.DisconnectedCallback);
        EnqueueCallback(element, definition.ConnectedCallback);
    }

    public bool HasDefinitionFor(Element element) => Lookup(element.Namespace, element.LocalName, element.IsValue) is not null;

    public Element? TryConstructParserElement(Element element) =>
        element.OwnerDocument is { } document && CustomElementsBinding.CreateDefinedElement(document, element) is { } result
            ? DomWrappers.UnwrapElement(result) : null;

    public bool DisablesShadow(Element element) =>
        (DefinitionOf(element) ?? Lookup(element)) is { DisableShadow: true };

    public void FormAssociated(Element element, Element? form) =>
        EnqueueCallback(element, DefinitionOf(element)?.FormAssociatedCallback ?? JsValue.Undefined,
            form is null ? JsValue.Null : JsValue.Object(DomWrappers.Wrap(_realm, form)));

    public void FormDisabled(Element element, bool disabled) =>
        EnqueueCallback(element, DefinitionOf(element)?.FormDisabledCallback ?? JsValue.Undefined, JsValue.Boolean(disabled));

    public void FormReset(Element element) =>
        EnqueueCallback(element, DefinitionOf(element)?.FormResetCallback ?? JsValue.Undefined);

    /// <summary>HTML §4.13.7.1 <c>attachInternals()</c>.</summary>
    public ElementInternals AttachInternals(Element element)
    {
        if (element.IsValue is not null || Lookup(element.Namespace, element.LocalName, null) is not { } definition)

        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError",
                "attachInternals() is only for autonomous custom elements.");
        }

        if (definition.DisableInternals)
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError",
                "The custom element definition disables ElementInternals.");
        }

        if (element.AttachedInternals is not null)
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError", "ElementInternals was already attached to this element.");
        }

        if (element.CustomElementState is not (CustomElementState.Precustomized or CustomElementState.Custom))
        {
            throw DomExceptionBinding.Throw(_realm, "NotSupportedError",
                "attachInternals() needs a custom element that is being constructed or is defined.");
        }

        return element.AttachInternals();
    }

    private CustomElementDefinition? DefinitionOf(Element element) =>
        _agent.Reactions.TryGetValue(element, out var data) ? data.Definition : null;

    private void EnqueueCallback(Element element, JsValue callback, params JsValue[] args)
    {
        if (!callback.IsUndefined)
        {
            EnqueueReaction(element, new Reaction.Callback(callback, args));
        }
    }

    private void EnqueueCallback(Element element, JsValue callback, CustomElementDefinition definition,
        string localName, JsValue oldValue, JsValue newValue, string? @namespace)
    {
        if (!callback.IsUndefined && definition.ObservedAttributes.Contains(localName))
        {
            EnqueueReaction(element, new Reaction.Callback(callback,
            [
                JsValue.String(localName), oldValue, newValue,
                string.IsNullOrEmpty(@namespace) ? JsValue.Null : JsValue.String(@namespace),
            ]));
        }
    }

    private void EnqueueReaction(Element element, Reaction reaction)
    {
        _agent.Reactions.GetOrCreateValue(element).Queue.Enqueue(reaction);
        if (_agent.ScopeDepth > 0)
        {
            (_agent.Queue ??= []).Add(element);
            return;
        }

        // No DOM operation is running: use the backup element queue, which a
        // microtask processes.
        if (_agent.BackupQueue is null)
        {
            _agent.BackupQueue = [];
            _realm.Microtasks.Enqueue(() =>
            {
                var backup = _agent.BackupQueue;
                _agent.BackupQueue = null;
                Invoke(backup);
            });
        }

        _agent.BackupQueue.Add(element);
    }

    // HTML §4.13.6 invoke custom element reactions.
    private void Invoke(List<Element> queue)
    {
        foreach (var element in queue)
        {
            if (!_agent.Reactions.TryGetValue(element, out var data))
            {
                continue;
            }

            while (data.Queue.TryDequeue(out var reaction))
            {
                try
                {
                    switch (reaction)
                    {
                        case Reaction.Upgrade upgrade:
                            upgrade.Definition.Registry.RunUpgrade(element, upgrade.Definition);
                            break;
                        case Reaction.Callback callback:
                            var registry = data.Definition?.Registry ?? this;
                            AbstractOperations.Call(registry.Vm, callback.Function,
                                JsValue.Object(DomWrappers.Wrap(registry._realm, element)), callback.Args);
                            break;
                    }
                }
                catch (JsThrow ex)
                {
                    Report(ex.Value, reaction is Reaction.Callback listener
                        ? listener.Function.AsObject : ((Reaction.Upgrade)reaction).Definition.Constructor);
                }
            }
        }
    }

    private void Report(JsValue error, JsObject callback) =>
        EventTargetBinding.ReportException(AbstractOperations.GetFunctionRealm(_realm, callback), error,
            "Uncaught (in custom element reaction)");

    private sealed class ElementReactions
    {
        public CustomElementDefinition? Definition { get; set; }

        public Queue<Reaction> Queue { get; } = new();
    }

    private abstract record Reaction
    {
        public sealed record Upgrade(CustomElementDefinition Definition) : Reaction;

        public sealed record Callback(JsValue Function, JsValue[] Args) : Reaction;
    }
}
