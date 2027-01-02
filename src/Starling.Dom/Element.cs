namespace Starling.Dom;

/// <summary>
/// Generic element. HTML-specific subclasses are deferred; this core element
/// provides attributes and tree behavior for parser/layout consumers.
/// </summary>
public class Element : Node
{
    public const string HtmlNamespace = "http://www.w3.org/1999/xhtml";
    private string? _inputValue;
    private string _customValidationMessage = string.Empty;
    private FormControlState? _formState;

    /// <summary>An element whose local name is <paramref name="tagName"/> in
    /// lowercase. The SVG namespace is rejected, because its elements need
    /// their interface type: create them with <see cref="CreateNamespaced"/>.</summary>
    public Element(string tagName, string? @namespace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        if (@namespace == Svg.SvgElement.SvgNamespace)
        {
            throw new ArgumentException("SVG elements need their interface type; use Element.CreateNamespaced.", nameof(@namespace));
        }

        LocalName = Starling.Common.Text.AsciiCase.Lowercase(tagName);
        Namespace = @namespace ?? HtmlNamespace;
        TagName = LocalName;
        CustomElementState = InitialCustomElementState(Namespace, LocalName);
    }

    // Namespace-aware construction (createElementNS / createDocument): unlike the
    // HTML ctor above it preserves the qualified name's case and splits the
    // prefix, so prefix/localName/tagName and namespace lookups are correct.
    private protected Element(string qualifiedName, string localName, string? prefix, string @namespace)
    {
        ArgumentException.ThrowIfNullOrEmpty(qualifiedName);
        TagName = qualifiedName;
        LocalName = localName;
        Prefix = prefix;
        Namespace = @namespace;
        CustomElementState = InitialCustomElementState(Namespace, LocalName);
    }

    /// <summary>DOM §4.5 createElementNS construction: parse <paramref name="qualifiedName"/>
    /// into prefix + local name (case preserved). A null/empty namespace maps to
    /// the HTML namespace (this engine models Namespace as non-null).</summary>
    public static Element CreateNamespaced(string? @namespace, string qualifiedName)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        var i = qualifiedName.IndexOf(':', StringComparison.Ordinal);
        var prefix = i >= 0 ? qualifiedName[..i] : null;
        var local = i >= 0 ? qualifiedName[(i + 1)..] : qualifiedName;
        // A null/empty namespace stays the empty string (a null namespace per
        // DOM), not the HTML namespace — createElementNS(null, …) must report
        // namespaceURI === null.
        return @namespace == Svg.SvgElement.SvgNamespace
            ? Svg.SvgElement.Create(qualifiedName, local, prefix)
            : new Element(qualifiedName, local, prefix, @namespace ?? "");
    }

    /// <summary>DOM §4.5 createElement in a non-HTML document: the whole name is
    /// the local name, with no prefix and its case preserved.</summary>
    internal static Element CreateUnprefixed(string? @namespace, string localName) =>
        new(localName, localName, null, @namespace ?? "");

    public override NodeKind Kind => NodeKind.Element;

    // DOM "create an element" without a definition: an HTML element with a
    // valid custom element name waits as "undefined" for its upgrade.
    private static CustomElementState InitialCustomElementState(string @namespace, string localName) =>
        @namespace == HtmlNamespace && CustomElementNames.IsValid(localName)
            ? CustomElementState.Undefined
            : CustomElementState.Uncustomized;

    /// <summary>DOM "is value": the customized built-in element name given when
    /// the element was created. Null when none was given. A later <c>is</c>
    /// attribute change does not alter it.</summary>
    public string? IsValue { get; private set; }

    internal CustomElementRegistryMode RegistryMode { get; set; }

    // CSS Position 4 §3.3: true while the element's current computed overlay is
    // auto, so the top layer renders it. Starts true so an element added to the
    // top layer renders until its style is composed.
    internal bool RenderedInTopLayer { get; private set; } = true;

    internal void SetRenderedInTopLayer(bool rendered)
    {
        if (RenderedInTopLayer == rendered)
        {
            return;
        }

        RenderedInTopLayer = rendered;
        OwnerDocument?.NoteTopLayerRenderingChanged(this);
    }

    /// <summary>Sets the is value during element creation. An HTML element with
    /// an is value waits as "undefined" for its upgrade.</summary>
    internal void SetIsValue(string isValue)
    {
        IsValue = isValue;
        if (Namespace == HtmlNamespace)
        {
            CustomElementState = CustomElementState.Undefined;
        }
    }

    /// <summary>DOM custom element state. The <c>:defined</c> pseudo-class
    /// matches an uncustomized or custom element.</summary>
    public CustomElementState CustomElementState
    {
        get;
        internal set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            if (OwnerDocument is { } d)
            {
                d.NoteCustomElementStateChange(this);
                d.BumpMutationVersion();
                d.BumpLayoutInvalidationVersion();
                d.RecordLayoutMutation(this, LayoutChangeKind.LayoutRelevantAttr);
            }
        }
    }

    /// <summary>The form-associated custom element state, non-null once the
    /// element was created or upgraded with a form-associated definition.</summary>
    internal FormAssociatedState? FormAssociated { get; private set; }

    /// <summary>HTML §4.13.7 form-associated custom element.</summary>
    public bool IsFormAssociatedCustomElement => FormAssociated is not null;

    /// <summary>The element's attached internals, or null before
    /// <c>attachInternals()</c>.</summary>
    public ElementInternals? AttachedInternals { get; private set; }

    /// <summary>The custom states that <c>:state()</c> matches, or null for an
    /// element without internals.</summary>
    public CustomStateSet? CustomStates => AttachedInternals?.States;

    internal void MakeFormAssociated()
    {
        FormAssociated ??= new FormAssociatedState();
        if (OwnerDocument is { } document)
        {
            document.MayHaveCustomFormControls = true;
        }
    }

    /// <summary>A failed upgrade drops the definition, so the element is no
    /// longer form-associated.</summary>
    internal void ClearFormAssociated() => FormAssociated = null;

    /// <summary>Sets the attached internals. The host checks the definition
    /// first.</summary>
    /// <exception cref="DomException">NotSupportedError when internals are already attached.</exception>
    internal ElementInternals AttachInternals()
    {
        if (AttachedInternals is not null)
        {
            throw DomException.Create("NotSupportedError", "ElementInternals was already attached to this element.");
        }

        AttachedInternals = new ElementInternals(this);
        return AttachedInternals;
    }

    /// <summary>Restyles after a change to state that <paramref name="pseudoClass"/> reads.</summary>
    internal void NoteStatePseudoClassChange(ElementStatePseudoClass pseudoClass)
    {
        var valueWrite = pseudoClass == ElementStatePseudoClass.FormValue ? OwnerDocument : null;
        valueWrite?.BeginControlValueWrite(this);
        try
        {
            OnTreeMutated();
            if (OwnerDocument is { } document)
            {
                document.NoteStatePseudoClassChange(this, pseudoClass);
                document.BumpLayoutInvalidationVersion();
                document.BumpRenderInvalidationVersion();

                // These states reach the boxes only through style. An input's
                // checkedness also paints its box, which its writer records.
                if (pseudoClass is not (ElementStatePseudoClass.Checked or ElementStatePseudoClass.Indeterminate
                    or ElementStatePseudoClass.Validity))
                {
                    document.RecordLayoutMutation(this, LayoutChangeKind.LayoutRelevantAttr);
                }
            }
        }
        finally
        {
            valueWrite?.EndControlValueWrite();
        }
    }

    /// <summary>The shadow root this element hosts, whatever its mode, or
    /// null. Not a child: child and descendant walks do not enter it.</summary>
    public ShadowRoot? ShadowRoot { get; private set; }

    /// <summary>DOM §4.9 <c>shadowRoot</c>: the shadow root when its mode is
    /// open, else null.</summary>
    public ShadowRoot? OpenShadowRoot => ShadowRoot is { Mode: ShadowRootMode.Open } shadow ? shadow : null;

    /// <summary>DOM §4.9 "attach a shadow root". Throws "NotSupportedError"
    /// for an element that cannot be a host or already is one, and for a
    /// custom element whose definition disables shadow roots. A host with a
    /// declarative shadow root of the same mode gives that root, emptied.</summary>
    public ShadowRoot AttachShadow(ShadowRootInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        if (Namespace != HtmlNamespace || !IsValidShadowHostName(LocalName))
        {
            throw DomException.Create("NotSupportedError", $"A '{LocalName}' element cannot host a shadow root.");
        }

        if (OwnerDocument?.CustomElementReactionHost?.DisablesShadow(this) == true)
        {
            throw DomException.Create("NotSupportedError", "The custom element definition disables shadow roots.");
        }

        if (ShadowRoot is { } current)
        {
            if (!current.IsDeclarative || current.Mode != init.Mode)
            {
                throw DomException.Create("NotSupportedError", "The element already hosts a shadow root.");
            }

            while (current.FirstChild is { } child)
            {
                current.RemoveChild(child);
            }

            current.IsDeclarative = false;
            return current;
        }

        var shadow = new ShadowRoot(this, init)
        {
            AvailableToElementInternals = CustomElementState is CustomElementState.Precustomized or CustomElementState.Custom,
        };
        ShadowRoot = shadow;

        // The host now renders its shadow tree instead of its children.
        if (OwnerDocument is { } document)
        {
            document.BumpMutationVersion();
            document.RecordSlotAssignmentChange(this);
        }

        return shadow;
    }

    /// <summary>HTML §13.2.6.4.4, a template start tag with
    /// <c>shadowrootmode</c>: attaches a shadow root and sets its
    /// "declarative" flag. The caller checks that this element is not a host.</summary>
    public ShadowRoot AttachDeclarativeShadow(ShadowRootInit init)
    {
        var shadow = AttachShadow(init);
        shadow.IsDeclarative = true;
        shadow.AvailableToElementInternals = true;
        return shadow;
    }

    // DOM §4.9 valid shadow host name.
    private static bool IsValidShadowHostName(string localName) =>
        localName is "article" or "aside" or "blockquote" or "body" or "div" or "footer"
            or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
            or "header" or "main" or "nav" or "p" or "section" or "span"
        || CustomElementNames.IsValid(localName);

    public override string NodeName => TagName;

    // DOM §4.9 tagName: HTML-uppercased only for an HTML element in an HTML document.
    public string QualifiedTagName =>
        Namespace == HtmlNamespace && OwnerDocument?.IsHtml != false ? TagName.ToUpperInvariant() : TagName;

    public string? NamespaceURI => Namespace.Length == 0 ? null : Namespace;

    public string LocalName { get; }

    /// <summary>HTML §4.12.1 "already started" flag of a <c>script</c> element.
    /// Once set, the element never runs again. The fragment parser sets it on
    /// every script it creates, so <c>innerHTML</c> scripts never run.</summary>
    internal bool ScriptAlreadyStarted { get; set; }

    private string? _prefix;
    public string? Prefix { get => _prefix; init => _prefix = value; }

    public string Namespace { get; }

    /// <summary>Lower-cased tag name used by HTML parser and layout tests.</summary>
    public string TagName { get; private set; }

    // DOM §4.9 assigns the qualified name only after an autonomous
    // constructor returns. A nested call has its own requested prefix.
    internal void CompleteCustomElementCreation(Element requested)
    {
        _prefix = requested.Prefix;
        TagName = requested.TagName;
        IsValue = null;
        RegistryMode = requested.RegistryMode;
    }

    private NamedNodeMap? _attributes;
    private DomTokenList? _classList;

    // A parallel style pass can be the first reader. Publish one live map and
    // token list for the element, even when two readers arrive together.
    public NamedNodeMap Attributes => _attributes ?? GetOrCreateAttributes();

    private NamedNodeMap GetOrCreateAttributes()
    {
        var map = new NamedNodeMap(this);
        return Interlocked.CompareExchange(ref _attributes, map, null) ?? map;
    }

    public string Id
    {
        get => GetAttributeNS(null, "id") ?? string.Empty;
        set => SetAttributeNS(null, "id", value);
    }

    /// <summary>Reflects the <c>class</c> attribute. DOM §4.9 <c>className</c>.</summary>
    public string ClassName
    {
        get => GetAttribute("class") ?? string.Empty;
        set => SetAttribute("class", value);
    }

    public DomTokenList ClassList => _classList ?? GetOrCreateClassList();

    private DomTokenList GetOrCreateClassList()
    {
        var tokens = new DomTokenList(this, "class");
        return Interlocked.CompareExchange(ref _classList, tokens, null) ?? tokens;
    }

    internal DomTokenList? ClassesForMatching => _classList ?? (ClassName.Length > 0 ? ClassList : null);

    /// <summary>DOM §4.9 <c>slot</c>: reflects the <c>slot</c> attribute.</summary>
    public string Slot
    {
        get => GetAttribute("slot") ?? string.Empty;
        set => SetAttribute("slot", value);
    }

    /// <summary>CSS Shadow Parts §4.3 <c>part</c>: the tokens of the
    /// <c>part</c> attribute. Every read returns the same list.</summary>
    public DomTokenList Part => _part ??= TokenListFor("part");

    private DomTokenList? _part;

    /// <summary>DOM §4.2.2.3 <c>assignedSlot</c>: the slot this element is
    /// assigned to, or null when there is none or its shadow root is closed.</summary>
    public Element? AssignedSlot => FindOpenSlot(this);

    // DOM §4.2.2.3 "find a slot" with the open flag set.
    internal static Element? FindOpenSlot(Node slottable) =>
        slottable.ParentNode is Element { ShadowRoot: { Mode: ShadowRootMode.Open } shadow }
            ? shadow.AssignedSlot(slottable)
            : null;

    /// <summary>A live <see cref="DomTokenList"/> over an arbitrary reflected
    /// attribute (e.g. <c>rel</c> for <c>relList</c>, <c>sandbox</c>, <c>sizes</c>,
    /// <c>for</c> for an output's <c>htmlFor</c>). Reads/writes the attribute, so
    /// it stays in sync with direct attribute mutations.</summary>
    public DomTokenList TokenListFor(string attributeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(attributeName);
        return new DomTokenList(this, attributeName)
        {
            SupportedTokens = HtmlSupportedTokens.For(this, attributeName),
        };
    }

    /// <summary>
    /// The live IDL value of a form control (<c>&lt;input&gt;</c> /
    /// <c>&lt;textarea&gt;</c>) — the text the user has typed or that a script
    /// assigned via <c>element.value = …</c>. Null until the field is first
    /// edited; while null the <c>value</c> content attribute supplies the
    /// initial value. Layout (the synthesized label text) and the JS
    /// <c>.value</c> accessor read this in preference to the attribute so typed
    /// text and scripted assignments are reflected. Non-form elements ignore it.
    /// </summary>
    public string? InputValue
    {
        get => _inputValue;
        set
        {
            var hadUserText = _userText is not null;
            _userText = null;
            if (hadUserText && _formState is not null)
            {
                _formState.BadEmailInput = false;
            }
            if (string.Equals(_inputValue, value, StringComparison.Ordinal) && !hadUserText)
            {
                return;
            }

            _inputValue = value;
            // Not a DOM mutation, but the value restyles value pseudo-classes and
            // the synthesized label box reads it.
            NoteStatePseudoClassChange(ElementStatePseudoClass.FormValue);
        }
    }

    private string? _userText;

    /// <summary>The text the user typed into an input when it differs from <see cref="InputValue"/>, its
    /// sanitized value, such as "1." in a number input; otherwise null. Any other write of the value discards
    /// it.</summary>
    public string? UserText => _userText;

    /// <summary>Stores a user edit: <paramref name="value"/> is the sanitized value of <paramref name="text"/>.</summary>
    internal void SetUserInput(string value, string text, bool badEmail)
    {
        InputValue = value;
        if (badEmail || !string.Equals(text, value, StringComparison.Ordinal))
        {
            _userText = text;
            FormState.BadEmailInput = badEmail;
            NoteStatePseudoClassChange(ElementStatePseudoClass.FormValue);
        }
    }

    public int SelectionStart { get; set; }

    public int SelectionEnd { get; set; }

    public string SelectionDirection { get; set; } = "none";

    public string CustomValidationMessage
    {
        get => _customValidationMessage;
        set => _customValidationMessage = value ?? string.Empty;
    }

    /// <summary>Form control state that no content attribute holds. Allocated on first write.</summary>
    internal FormControlState FormState => _formState ??= new FormControlState();

    internal FormControlState? FormStateIfAny => _formState;

    /// <summary>Invalidates style and layout after a form control state change that is not an
    /// attribute write, such as checkedness or option selectedness.</summary>
    internal void NoteFormStateChanged()
    {
        OnTreeMutated();
        OwnerDocument?.NoteFormStateChange(this);
        OwnerDocument?.RecordLayoutMutation(this, LayoutChangeKind.LayoutRelevantAttr);
    }

    public string? GetAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _attributes?.GetNamedItem(name)?.Value;
    }

    // The style attribute can be parsed after the document base changes.
    // A new write replaces the previous declaration block even for equal text.
    internal Url.Url? InlineStyleBaseUrl { get; private set; }

    internal int InlineStyleVersion { get; private set; }

    public void SetAttribute(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        var lname = AttributeName(name);
        var existing = Attributes.GetNamedItemNS(null, lname);
        if (existing is not null)
        {
            existing.Value = value; // mutate in-place so AttrNode identity is preserved
        }
        else
        {
            Attributes.SetNamedItem(new AttrNode(lname, value));
        }
    }

    internal string AttributeName(string name) => Namespace == HtmlNamespace && OwnerDocument?.IsHtml != false
        ? Starling.Common.Text.AsciiCase.Lowercase(name) : name;

    public bool HasAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _attributes?.GetNamedItem(name) is not null;
    }

    public void RemoveAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _attributes?.RemoveNamedItem(name);
    }

    // ---- Namespace-aware attributes (DOM §4.9). setAttributeNS preserves the
    // qualified name's case (unlike HTML setAttribute, which lower-cases).

    public string? GetAttributeNS(string? @namespace, string localName)
    {
        ArgumentNullException.ThrowIfNull(localName);
        return _attributes?.GetNamedItemNS(@namespace, localName)?.Value;
    }

    public void SetAttributeNS(string? @namespace, string qualifiedName, string value)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(value);
        var ns = string.IsNullOrEmpty(@namespace) ? null : @namespace;
        var existing = Attributes.GetNamedItemNS(ns, NamedNodeMap.LocalNameOf(qualifiedName));
        if (existing is not null)
        {
            existing.Value = value; // mutate in-place
        }
        else
        {
            Attributes.SetNamedItemNS(AttrNode.CreateNamespaced(qualifiedName, ns, value));
        }
    }

    public bool HasAttributeNS(string? @namespace, string localName)
    {
        ArgumentNullException.ThrowIfNull(localName);
        return _attributes?.GetNamedItemNS(@namespace, localName) is not null;
    }

    public void RemoveAttributeNS(string? @namespace, string localName)
    {
        ArgumentNullException.ThrowIfNull(localName);
        _attributes?.RemoveNamedItemNS(@namespace, localName);
    }

    public IReadOnlyList<Element> GetElementsByTagName(string name) =>
        GetElementsByTagName(name, OwnerDocument?.IsHtml != false);

    internal IReadOnlyList<Element> GetElementsByTagName(string name, bool htmlDocument)
    {
        ArgumentNullException.ThrowIfNull(name);
        var htmlName = Starling.Common.Text.AsciiCase.Lowercase(name);
        var list = new List<Element>();
        for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
        {
            if (node is Element child && child.HasQualifiedName(name, htmlName, htmlDocument))
            {
                list.Add(child);
            }
        }

        return list;
    }

    /// <summary>DOM §4.2.6 "list of elements with qualified name": "*" matches every
    /// element. In an HTML document an HTML element matches the ASCII-lowercased
    /// name; any other element matches the name exactly.</summary>
    internal bool HasQualifiedName(string name, string htmlName, bool htmlDocument) =>
        name == "*" || TagName == (htmlDocument && Namespace == HtmlNamespace ? htmlName : name);

    /// <summary>DOM §4.9 getElementsByClassName over this element's descendants.
    /// The caller re-evaluates for liveness.</summary>
    public IReadOnlyList<Element> GetElementsByClassName(string names)
    {
        ArgumentNullException.ThrowIfNull(names);
        // DOM §4.2.6: the class names are an ordered set split on ASCII whitespace.
        var classes = names.Split(HtmlInputTypes.AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries);
        if (classes.Length == 0)
        {
            return [];
        }

        var list = new List<Element>();
        for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
        {
            if (node is Element child && child.HasAllClasses(classes))
            {
                list.Add(child);
            }
        }

        return list;
    }

    internal bool HasAllClasses(ReadOnlySpan<string> classes)
    {
        if (classes.IsEmpty || ClassesForMatching is not { } tokens)
        {
            return false;
        }

        foreach (var name in classes)
        {
            if (!tokens.HasToken(name))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>DOM §4.9 "hasAttributes".</summary>
    public bool HasAttributes() => _attributes is { Count: > 0 };

    /// <summary>DOM §4.9 "getAttributeNames": the qualified attribute names.</summary>
    public IReadOnlyList<string> GetAttributeNames()
    {
        var attributes = _attributes;
        if (attributes is null)
        {
            return [];
        }

        var names = new string[attributes.Count];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = attributes[i].Name;
        }

        return names;
    }

    /// <summary>DOM §4.9 "toggleAttribute(name, force?)": adds or removes a
    /// boolean attribute, returning whether it is now present.</summary>
    public bool ToggleAttribute(string name, bool? force)
    {
        DocumentFactories.ValidateAttributeName(name);
        var present = HasAttribute(name);
        if (present == force)
        {
            return present;
        }

        if (present)
        {
            RemoveAttribute(name);
            return false;
        }

        SetAttribute(name, "");
        return true;
    }

    /// <summary>DOM §4.9 getElementsByTagNameNS over this element's descendants.
    /// "*" matches any namespace / any local name.</summary>
    public IEnumerable<Element> GetElementsByTagNameNS(string? @namespace, string localName)
    {
        ArgumentNullException.ThrowIfNull(localName);
        var anyNs = @namespace == "*";
        var anyLocal = localName == "*";
        var ns = string.IsNullOrEmpty(@namespace) ? null : @namespace;
        foreach (var d in DescendantElements())
        {
            if (!anyNs && d.NamespaceURI != ns)
            {
                continue;
            }

            if (!anyLocal && !d.LocalName.Equals(localName, StringComparison.Ordinal))
            {
                continue;
            }

            yield return d;
        }
    }

    /// <summary>Whether this object represents a child document instead of its fallback content.</summary>
    public bool ShowsObjectDocument => LocalName == "object" && ShowsEmbeddedDocument;

    internal bool ShowsEmbeddedDocument { get; private set; }

    internal void SetEmbeddedDocument(Document? document)
    {
        var visible = document is not null;
        if (!HtmlEmbeddedImages.SetSvgSize(this, document) && ShowsEmbeddedDocument == visible)
        {
            return;
        }

        ShowsEmbeddedDocument = visible;
        EmbeddedContentChanged();
    }

    internal (double Width, double Height)? EmbeddedSize
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                // Script layout reuses boxes across reads with no style changes.
                // A new intrinsic size changes the box without changing CSS.
                OwnerDocument?.NoteStyleInputChange();
                EmbeddedContentChanged();
            }
        }
    }

    internal void EmbeddedContentChanged()
    {
        if (OwnerDocument is { } document)
        {
            // Script layout reuses boxes across reads with no style changes.
            // A new embedded document or size changes the box without changing CSS.
            document.NoteStyleInputChange();
            document.BumpMutationVersion();
            document.BumpLayoutInvalidationVersion();
            document.BumpRenderInvalidationVersion();
            document.RecordLayoutMutation(this, LayoutChangeKind.LayoutRelevantAttr);
        }
    }

    public override string ToString() => $"<{TagName}>";

    internal void OnAttributeMutated(AttrNode attribute, string? oldValue = null)
    {
        var attrName = attribute.Name;
        if (attribute.Namespace is null)
        {
            ReflectedAttributes.ClearExplicitReference(this, attribute.LocalName);
        }

        if (attribute.Namespace is null && attribute.LocalName == "nonce")
        {
            ReflectedAttributes.NonceAttributeChanged(this);
        }

        if (attribute.Namespace is null && attribute.LocalName is "width" or "height" && CanvasElements.IsCanvas(this))
        {
            CanvasElements.SizeAttributeChanged(this);
        }

        if (this is Svg.SvgImageElement && (attribute is { Namespace: null, LocalName: "href" or "crossorigin" }
            || (attribute is { Namespace: Svg.SvgAnimatedString.XLinkNamespace, LocalName: "href" } && !HasAttributeNS(null, "href"))))
        {
            HtmlImageElements.RequestUpdate(this);
        }

        if (attribute.Namespace is null && Namespace == HtmlNamespace)
        {
            HtmlFormControls.AttributeChanged(this, attribute.LocalName, oldValue);
            HtmlImageElements.AttributeChanged(this, attribute.LocalName, oldValue);
            HtmlMediaElements.AttributeChanged(this, attribute.LocalName);
            HtmlIFrameElements.AttributeChanged(this, attribute.LocalName);
            HtmlScriptElements.AttributeChanged(this, attribute);
            // HTML §4.12.1: adding async clears the "force async" flag.
            if (attribute.LocalName == "async" && LocalName == "script" && ReferenceEquals(attribute.OwnerElement, this))
            {
                HtmlElementMembers.ClearForceAsync(this);
            }
            if (attribute.LocalName == "popover")
            {
                HtmlPopover.AttributeChanged(this, oldValue, ReferenceEquals(attribute.OwnerElement, this) ? attribute.Value : null);
            }
            else if (LocalName == "dialog")
            {
                HtmlDialog.AttributeChanged(this, attribute.LocalName, ReferenceEquals(attribute.OwnerElement, this) ? attribute.Value : null);
            }
            else if (LocalName == "details" && attribute.LocalName == "open")
            {
                HtmlDetails.OpenChanged(this, wasOpen: oldValue is not null, isOpen: ReferenceEquals(attribute.OwnerElement, this));
            }
            else if (LocalName == "details" && attribute.LocalName == "name")
            {
                HtmlDetails.JoinGroup(this);
            }
        }

        if (attribute.Namespace is null && attribute.LocalName == "href" && LocalName == "base" && Namespace == HtmlNamespace
            && OwnerDocument is { } baseDocument)
        {
            baseDocument.NoteBaseHrefChanged(this);
        }

        AttributeChangedSteps(attribute);
        SlotChangeSignals.AttributeChanged(this, attribute.Namespace, attribute.LocalName);
        if (attribute.Namespace is null && DocumentNamedElements.Counts(this, attribute.LocalName) && OwnerDocument is { } namedDocument)
        {
            namedDocument.NoteNamedAttributeChange(this, attribute.LocalName, oldValue,
                ReferenceEquals(attribute.OwnerElement, this) ? attribute.Value : null);
        }

        // A style write can change URL resolution even for equal text.
        var styleWrite = attribute is { Namespace: null, LocalName: "style" };
        if (styleWrite)
        {
            InlineStyleVersion++;
            InlineStyleBaseUrl = ReferenceEquals(attribute.OwnerElement, this) ? OwnerDocument?.BaseUrl : null;
        }

        var changed = styleWrite || oldValue is null || !ReferenceEquals(attribute.OwnerElement, this)
            || !string.Equals(attribute.Value, oldValue, StringComparison.Ordinal);
        if (OwnerDocument is { } d)
        {
            if (LocalName == "meta" && attrName == "name" && IsConnected)
            {
                HtmlMetaElements.ConsiderEmbeddedSizing(d, this);
            }
            // Notify mutation observers (DOM §4.3) with the pre-change value.
            d.AttributeMutated?.Invoke(this, attribute.LocalName, attribute.Namespace, oldValue);
            // HTML §4.6.7.2: the link is explicitly enabled before a cached
            // sheet can join the document's style sheet sets.
            if (attrName == "disabled" && LocalName == "link" && !ReferenceEquals(attribute.OwnerElement, this))
            {
                HtmlLinkElements.MarkExplicitlyEnabled(this);
            }

            // An unchanged href or rel does not create another external link.
            if (changed || LocalName != "link" || attrName is not ("href" or "rel"))
            {
                d.ResourceAttributeChanged?.Invoke(this, attrName);
            }
            if (attrName == "type" && attribute.Namespace is null && LocalName == "style" && IsConnected)
            {
                HtmlStyleElements.Update(this);
                d.NotifyStyleSheetsChanged();
            }
            // HTML §4.2.4, §4.2.6: a style or link sheet's media list follows
            // its media attribute.
            if (attrName == "media" && LocalName is "style" or "link"
                || changed && attribute.Namespace is null && HtmlMetaElements.ChangesColorScheme(this, attrName, oldValue))
            {
                d.NotifyStyleSheetsChanged();
            }

            if (IsEventHandlerAttributeName(attribute))
            {
                d.NoteEventHandlerAttribute(this, attribute.LocalName);
            }

            if (changed)
            {
                if (attrName == "style")
                {
                    d.NoteInlineStyleWrite(this);
                }
                else
                {
                    d.NoteAttributeWrite(this, attribute, oldValue);
                }
            }

            d.NoteAttributeMutation(attrName);
            // Observers and live collections see every attribute write. Layout and frames
            // only see the ones that can change what is rendered.
            d.BumpMutationVersion();
            if (changed && d.AttributeAffectsRendering(this, attrName))
            {
                d.BumpLayoutInvalidationVersion();
                d.BumpRenderInvalidationVersion();
                d.RecordLayoutMutation(this, LayoutChangeKind.LayoutRelevantAttr);
            }

            // DOM §4.2.2.1 and §4.2.2.2: a slottable's `slot` and a slot's
            // `name` decide which slot renders which child of the host.
            if (changed && attrName == "slot")
            {
                if (ParentNode is Element { ShadowRoot: not null } shadowHost)
                {
                    d.RecordSlotAssignmentChange(shadowHost);
                }
            }
            else if (changed && attrName == "name" && FlatTree.IsSlotElement(this) && GetRootNode(default) is ShadowRoot shadow)
            {
                d.RecordSlotAssignmentChange(shadow.Host);
            }

            if (CustomElementState == CustomElementState.Custom && d.CustomElementReactionHost is { } host)
            {
                host.EnterReactionScope();
                try
                {
                    host.AttributeChanged(this, attribute, oldValue,
                        ReferenceEquals(attribute.OwnerElement, this) ? attribute.Value : null);
                    if (attribute.Namespace is null)
                    {
                        HtmlFormControls.FormAssociatedAttributeChanged(this, attribute.LocalName);
                    }
                }
                finally
                {
                    host.LeaveReactionScope();
                }
            }
            else if (attribute.Namespace is null && attribute.LocalName == "disabled" && LocalName == "fieldset"
                && d.CustomElementReactionHost is { HasDefinitions: true } fieldsetHost)
            {
                fieldsetHost.EnterReactionScope();
                try
                {
                    HtmlFormControls.FormAssociatedAttributeChanged(this, attribute.LocalName);
                }
                finally
                {
                    fieldsetHost.LeaveReactionScope();
                }
            }
            if (changed && attribute.Namespace is null && attribute.LocalName == "id" && d.MayHaveCustomFormReferences && IsConnected)
            {
                using var scope = new CustomElementReactionScope(this);
                HtmlFormControls.CustomFormIdChanged(this, oldValue, Id);
            }
            return;
        }
        // Detached element — fall back to the parent walk in OnTreeMutated.
        OnTreeMutated();
    }

    /// <summary>DOM "attribute change steps" of the element's interface, run
    /// after the attribute was set, changed or removed.</summary>
    internal virtual void AttributeChangedSteps(AttrNode attribute)
    {
    }

    // HTML §8.1.8.1: event handler content attributes are on* names with no namespace.
    internal static bool IsEventHandlerAttributeName(AttrNode attribute)
        => attribute.Namespace is null && attribute.LocalName.StartsWith("on", StringComparison.Ordinal);

    /// <summary>Called by <see cref="AttrNode.Value"/> setter to propagate a
    /// value change on an attached attribute node back into any dependent state
    /// (mutation observers, style engine invalidation, etc.). Currently just
    /// bumps the mutation version via OnAttributeMutated.</summary>
    internal void SyncAttrNodeValue(AttrNode attr, string newValue, string? oldValue = null)
    {
        // The AttrNode._value field is already updated by the caller.
        // Fire the same mutation hook that setAttribute fires so all observers
        // (cascade invalidation, mutation records) are notified.
        OnAttributeMutated(attr, oldValue);
    }
}
