namespace Starling.Dom;

/// <summary>
/// Root of a DOM tree. Covers node creation, tree lookup helpers, document
/// convenience accessors, and live-collection invalidation.
/// </summary>
public sealed class Document : Node
{
    private DomImplementation? _implementation;
    public DomImplementation Implementation => _implementation ??= new(this);

    public override NodeKind Kind => NodeKind.Document;

    private Document? _templateDocument;
    private Document? _templateSource;

    // HTML §4.12.3. All templates of a document share an inert owner,
    // including templates nested inside another template's contents.
    internal Document TemplateDocument => _templateSource is not null ? this
        : _templateDocument ??= new Document { _templateSource = this, IsHtml = IsHtml };

    internal Document OutsideTemplates() => _templateSource ?? this;

    public override string NodeName => "#document";

    public override Document? OwnerDocument
    {
        get => this;
        internal set { /* documents own themselves; setter is a no-op for tree machinery. */ }
    }

    /// <summary>HTML "active sandboxing flag set". Empty for a document that no
    /// sandbox restricts.</summary>
    public SandboxingFlagSet ActiveSandboxingFlags { get; private set; }

    /// <summary>The opaque origin that the sandboxed origin flag gives this
    /// document, or null when that flag is not set.</summary>
    public global::Starling.Url.Origin? SandboxedOrigin { get; private set; }

    /// <summary>Adds <paramref name="flags"/> to the document's active sandboxing
    /// flag set while the document is being created. Flags are never removed. The
    /// first time the sandboxed origin flag is set, the document gets a new opaque
    /// origin.</summary>
    public void ApplySandboxingFlags(SandboxingFlagSet flags)
    {
        ActiveSandboxingFlags = ActiveSandboxingFlags.Union(flags);
        if (SandboxedOrigin is null && ActiveSandboxingFlags.Has(SandboxingFlag.Origin))
        {
            SandboxedOrigin = global::Starling.Url.Origin.NewOpaque();
        }
    }

    /// <summary>The host's Content Security Policy check for this document's
    /// inline styles, or null for a document without a policy, whose inline
    /// styles all apply. It returns whether a style applies and reports any
    /// violation itself. The host sets it once, when the document gains a policy.</summary>
    public Func<Element, InlineStyleKind, string, bool>? InlineStyleCheck { get; set; }

    /// <summary>Supplies the SVG user-space viewport and font size in pixels when layout is available.</summary>
    public Func<Element, (double Width, double Height, double FontSize)?>? SvgLengthContext { get; set; }

    // True when the computed writing mode reverses this pair of range keys.
    internal Func<Element, bool, bool>? ReverseSliderArrow { get; set; }
    internal Action<Element>? ResetInputScroll { get; set; }

    public int MutationVersion { get; private set; }

    // A parser's marker index checks removals lazily. Only a new
    // instruction, a subtree move or an edit can add a matching name.
    internal int ProcessingInstructionVersion { get; private set; }

    internal void BumpMutationVersion() => MutationVersion++;

    /// <summary>Advances when a mutation can change style or layout, so a cached layout is stale:
    /// a structural or text change outside a <c>title</c>, <c>script</c> or similar element that has
    /// no box, and a write to an attribute for which <see cref="AttributeAffectsRendering"/> is true.
    /// Script geometry reads lay out again when it has moved.</summary>
    public int LayoutInvalidationVersion { get; private set; }

    internal void BumpLayoutInvalidationVersion()
    {
        LayoutInvalidationVersion++;
        if (_controlValueWrite is null)
        {
            LayoutVersionOutsideControlValues++;
        }
        else
        {
            _controlValueWrites?.Add(_controlValueWrite);
        }
    }

    /// <summary>Advances with <see cref="LayoutInvalidationVersion"/>, except for a write to a form
    /// control's value. While it holds still, a layout is stale at most in the values of the controls
    /// in <see cref="ControlValueWrites"/>.</summary>
    public int LayoutVersionOutsideControlValues { get; private set; }

    private Element? _controlValueWrite;
    private HashSet<Element>? _controlValueWrites;

    /// <summary>The form controls whose value changed since <see cref="ClearControlValueWrites"/>.
    /// Empty until <see cref="TrackControlValueWrites"/> turns tracking on.</summary>
    public IReadOnlyCollection<Element> ControlValueWrites => (IReadOnlyCollection<Element>?)_controlValueWrites ?? [];

    /// <summary>Starts collecting <see cref="ControlValueWrites"/>, for a host that lays out a changed
    /// value alone.</summary>
    public void TrackControlValueWrites() => _controlValueWrites ??= new HashSet<Element>(ReferenceEqualityComparer.Instance);

    public void ClearControlValueWrites() => _controlValueWrites?.Clear();

    // Marks the layout invalidations of a write to control's value. Writes do not nest.
    internal void BeginControlValueWrite(Element control) => _controlValueWrite = control;

    internal void EndControlValueWrite() => _controlValueWrite = null;

    /// <summary>Advances on every mutation that can change a rendered frame. The same mutations
    /// advance <see cref="LayoutInvalidationVersion"/>.</summary>
    public int RenderInvalidationVersion { get; private set; }

    internal void BumpRenderInvalidationVersion() => RenderInvalidationVersion++;

    public void InvalidateScrollQueries()
    {
        NoteStyleInputChange();
        BumpLayoutInvalidationVersion();
        BumpRenderInvalidationVersion();
    }

    /// <summary>True once layout has built a box for a <c>title</c>, <c>script</c> or other element
    /// that has none by default. From then on a mutation inside one counts as a rendering change.</summary>
    public bool UnrenderedElementsHaveBoxes { get; private set; }

    /// <summary>Layout calls this for each element it builds a box for.</summary>
    public void NoteBoxBuilt(Element element)
    {
        if (!UnrenderedElementsHaveBoxes && IsLayoutInvariantElement(element))
        {
            UnrenderedElementsHaveBoxes = true;
        }
    }

    /// <summary>Advances when a CSSOM edit changes the rules of a style sheet
    /// that applies to this document. A style engine built at an older value
    /// holds stale author rules.</summary>
    public int StyleSheetVersion { get; private set; }

    /// <summary>CSSOM §6.3 preferred CSS style sheet set name: the title of
    /// the first titled style sheet added to the document that is not an
    /// alternate. Empty before such a sheet is added.</summary>
    public string PreferredStyleSheetSetName { get; private set; } = string.Empty;

    /// <summary>CSSOM §6.3 "add a CSS style sheet" step 3, for a sheet with
    /// <paramref name="title"/> whose alternate flag is unset: the first
    /// title names the preferred CSS style sheet set.</summary>
    internal void OfferPreferredStyleSheetSet(string title)
    {
        if (title.Length != 0 && PreferredStyleSheetSetName.Length == 0)
        {
            PreferredStyleSheetSetName = title;
            NotifyStyleSheetsChanged();
        }
    }

    /// <summary>Records a change to the rules this document's cascade reads.
    /// It also advances <see cref="MutationVersion"/> and
    /// <see cref="LayoutInvalidationVersion"/>, so cached layouts are
    /// rebuilt. The style change log omits it: a changed sheet is a new
    /// sheet object, which the consumers of the log compare.</summary>
    internal void NotifyStyleSheetsChanged()
    {
        StyleSheetVersion++;
        BumpMutationVersion();
        BumpLayoutInvalidationVersion();
        RecordLayoutMutation(this, LayoutChangeKind.StyleSheetsChanged);
    }

    private readonly List<Element> _topLayer = [];
    private readonly HashSet<Element> _pendingTopLayerRemovals = new(ReferenceEqualityComparer.Instance);
    private TopLayerView? _topLayerView;
    private bool _topLayerRenderingChanged;

    /// <summary>[CSS Position 4] The top layer: modal dialogs, open popovers and fullscreen elements render above the rest
    /// of the document, in the order they entered it. An element whose computed overlay is none is pending removal
    /// and is not rendered in the top layer.</summary>
    public IReadOnlyList<Element> TopLayer => _topLayerView ??= new TopLayerView(this);

    internal bool ContainsTopLayer(Element element) => _topLayer.Contains(element);

    internal bool IsPendingTopLayerRemoval(Element element) => _pendingTopLayerRemovals.Contains(element);

    /// <summary>Adds <paramref name="element"/> to the end of the top layer, moving it there if it is already in
    /// it.</summary>
    internal void AddToTopLayer(Element element)
    {
        _topLayer.Remove(element);
        _pendingTopLayerRemovals.Remove(element);
        // Before the next style pass, fullscreen must see the new entry even
        // if its previous style outside the top layer had overlay: none.
        element.SetRenderedInTopLayer(true);
        _topLayer.Add(element);
        TopLayerChanged();
    }

    /// <summary>CSS Position 4 §3.3: removes the element's UA overlay: auto rule and marks it pending
    /// removal. The top layer view stops rendering it once its computed overlay becomes none.</summary>
    internal void RemoveFromTopLayer(Element element)
    {
        if (!element.RenderedInTopLayer || !element.IsConnected)
        {
            RemoveFromTopLayerImmediately(element);
            return;
        }

        if (!_topLayer.Contains(element) || !_pendingTopLayerRemovals.Add(element))
        {
            return;
        }

        TopLayerChanged();
    }

    internal void RemoveFromTopLayerImmediately(Element element)
    {
        _pendingTopLayerRemovals.Remove(element);
        if (_topLayer.Remove(element))
        {
            TopLayerChanged();
        }
    }

    internal void NoteTopLayerRenderingChanged(Element element)
    {
        if (!_topLayer.Contains(element))
        {
            return;
        }

        if (!element.RenderedInTopLayer && _pendingTopLayerRemovals.Remove(element))
        {
            _topLayer.Remove(element);
        }

        _topLayerRenderingChanged = true;
        TopLayerChanged();
    }

    internal bool ConsumeTopLayerRenderingChanged()
    {
        var changed = _topLayerRenderingChanged;
        _topLayerRenderingChanged = false;
        return changed;
    }

    internal void InvalidateTopLayerRendering() => TopLayerChanged();

    private void TopLayerChanged()
    {
        BumpMutationVersion();
        BumpLayoutInvalidationVersion();
        RecordLayoutMutation(this, LayoutChangeKind.TopLayerChanged);
    }

    private sealed class TopLayerView(Document document) : IReadOnlyList<Element>
    {
        public int Count
        {
            get
            {
                var count = 0;
                foreach (var element in document._topLayer)
                {
                    if (element.RenderedInTopLayer)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        public Element this[int index]
        {
            get
            {
                if (index < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                foreach (var element in document._topLayer)
                {
                    if (element.RenderedInTopLayer && index-- == 0)
                    {
                        return element;
                    }
                }

                throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IEnumerator<Element> GetEnumerator()
        {
            // Composing a pending entry can remove it during box construction.
            var index = 0;
            while (index < document._topLayer.Count)
            {
                var element = document._topLayer[index];
                if (element.RenderedInTopLayer)
                {
                    yield return element;
                }

                if (index < document._topLayer.Count && document._topLayer[index] == element)
                {
                    index++;
                }
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // ---- Per-frame layout-mutation batch (incremental layout) ----------------
    //
    // When RecordLayoutMutations is on, every layout-relevant DOM change appends
    // a (target, kind) record here. The incremental layout engine drains the
    // batch each frame to reconcile only the changed subtrees. Off by default,
    // so non-incremental pages pay nothing.

    private List<LayoutMutation>? _layoutMutations;

    /// <summary>Enables per-frame recording of layout-relevant mutations into a
    /// batch the incremental layout engine drains. The engine turns this on for
    /// the live page; it stays off for one-shot renders.</summary>
    public bool RecordLayoutMutations { get; set; }

    internal void RecordLayoutMutation(Node target, LayoutChangeKind kind)
    {
        if (!RecordLayoutMutations)
        {
            return;
        }
        // Only batch mutations on the live tree. Edits to a detached subtree
        // (built before insertion) are subsumed when its connected ancestor is
        // reconciled, and recording them would name unmapped nodes.
        if (!target.IsConnectedToDocument)
        {
            return;
        }

        (_layoutMutations ??= new List<LayoutMutation>()).Add(new LayoutMutation(target, kind));
    }

    // ---- Style change log (retained cascade) ---------------------------------
    //
    // Lists the changes to the connected tree since the last drain that a
    // reader can restyle locally. Any other change a computed style can read
    // clears the log and marks it incomplete, so a reader restyles everything.

    private const int MaxStyleChanges = 4096;
    private readonly List<StyleChange> _styleChanges = [];
    // The roots of trees outside the document that hold nodes removed from it
    // since the last drain, with the parent each removal reported. A reader
    // inspects a removed subtree as it was at the removal, so a node leaving
    // one is reported as removed from that parent, and any other change
    // inside one makes the log incomplete.
    private readonly Dictionary<Node, Node> _removedSubtrees = [];
    private bool _styleLogRecording;
    private bool _styleLogComplete;

    /// <summary>How many times <see cref="TryDrainStyleChanges"/> ran. A
    /// reader that finds it advanced by more than its own drain missed the
    /// changes another reader drained.</summary>
    public int StyleChangeDrains { get; private set; }

    /// <summary>Removes the changes recorded since the last call and returns
    /// true when they are every change to an input of a computed style:
    /// attributes, child lists, text, custom element state, slot assignment
    /// and style sheet rules. Returns false, with no changes, on the first call
    /// and after any other change; the caller must then restyle every element.
    /// Recording starts at the first call. Changes outside the document are
    /// not recorded.</summary>
    public bool TryDrainStyleChanges(out IReadOnlyList<StyleChange> changes)
    {
        StyleChangeDrains++;
        var complete = _styleLogRecording && _styleLogComplete;
        changes = complete && _styleChanges.Count > 0 ? _styleChanges.ToArray() : [];
        _styleChanges.Clear();
        _removedSubtrees.Clear();
        _styleLogRecording = true;
        _styleLogComplete = true;
        return complete;
    }

    private bool RecordingStyleChanges => _styleLogRecording && _styleLogComplete;

    // A non-structural change to a removed subtree invalidates the log.
    // Otherwise detached trees need no records until insertion.
    private bool ShouldLog(Node target)
    {
        if (!RecordingStyleChanges)
        {
            return false;
        }

        if (target.IsConnectedToDocument)
        {
            return true;
        }

        if (_removedSubtrees.Count != 0 && _removedSubtrees.ContainsKey(TreeRoot(target)))
        {
            NoteStyleInputChange();
        }
        return false;
    }

    internal void NoteInlineStyleWrite(Element element)
    {
        if (ShouldLog(element))
        {
            Append(new InlineStyleChange(element));
        }
    }

    /// <summary>Records a write to an attribute other than <c>style</c>.</summary>
    internal void NoteAttributeWrite(Element element, AttrNode attribute, string? oldValue)
    {
        if (ShouldLog(element))
        {
            Append(attribute.Namespace is null ? new AttributeChange(element, attribute.Name, oldValue) : null);
        }
    }

    internal void NoteCustomElementStateChange(Element element)
    {
        if (ShouldLog(element))
        {
            Append(new CustomElementStateChange(element));
        }
    }

    internal void NoteStatePseudoClassChange(Element element, ElementStatePseudoClass pseudoClass)
    {
        if (ShouldLog(element))
        {
            Append(new StatePseudoClassChange(element, pseudoClass));
        }
    }

    // A form state change with no state pseudo-class change forces a full restyle.
    internal void NoteFormStateChange(Element element)
    {
        if (ShouldLog(element))
        {
            NoteStyleInputChange();
        }
    }

    internal void NoteChildInserted(Node parent, Node child)
    {
        if (child is ProcessingInstruction || child.FirstChild is not null)
        {
            ProcessingInstructionVersion++;
        }
        NoteChildChange(parent, child, inserted: true);
        NoteBaseElementsMoved(parent, child);
        // The tree-membership walk is as deep as the parent, so it runs only
        // for a subtree that carries a name.
        if (_namedElements is { } named && DocumentNamedElements.CarriesName(child) && IsInDocumentTree(parent))
        {
            named.AddSubtree(child);
        }
    }

    internal void NoteChildRemoved(Node parent, Node child)
    {
        NoteChildChange(parent, child, inserted: false);
        NoteBaseElementsMoved(parent, child);
        // The tree-membership walk is as deep as the parent, so it runs only
        // for a subtree that carries a name.
        if (_namedElements is { } named && DocumentNamedElements.CarriesName(child) && IsInDocumentTree(parent))
        {
            named.RemoveSubtree(child);
        }

        if (RecordingStyleChanges && parent.IsConnectedToDocument)
        {
            _removedSubtrees[child] = parent;
        }
    }

    internal void NoteCharacterDataChange(CharacterData node, int oldLength)
    {
        if (node is ProcessingInstruction)
        {
            ProcessingInstructionVersion++;
        }
        if (node is not Comment && ShouldLog(node))
        {
            Append(node is Text text ? new TextChange(text, oldLength == 0) : null);
        }
    }

    private void NoteChildChange(Node parent, Node child, bool inserted)
    {
        if (!RecordingStyleChanges)
        {
            return;
        }

        if (parent.IsConnectedToDocument)
        {
            Append(inserted ? new ChildInsertedChange(parent, child) : new ChildRemovedChange(parent, child));
        }
        else if (_removedSubtrees.Count != 0)
        {
            var root = TreeRoot(parent);
            if (_removedSubtrees.TryGetValue(root, out var removedFrom))
            {
                if (!inserted)
                {
                    _removedSubtrees[child] = removedFrom;
                    Append(new ChildRemovedChange(removedFrom, child));
                }
            }
            else if (inserted && _removedSubtrees.TryGetValue(child, out var originalParent))
            {
                // A removed subtree that joins a detached tree now has that tree's root.
                _removedSubtrees[root] = originalParent;
            }
        }

        NoteSlotMove(parent, child);
    }

    private void Append(StyleChange? change)
    {
        if (change is null || _styleChanges.Count == MaxStyleChanges)
        {
            NoteStyleInputChange();
            return;
        }

        _styleChanges.Add(change);
    }

    // A slot entering or leaving a shadow tree can reassign the host's
    // children to a slot outside the parent's subtree, all within the host's flat tree.
    private void NoteSlotMove(Node parent, Node child)
    {
        if (child is Element element && parent.IsInShadowTree && HoldsSlot(element)
            && parent.GetRootNode(default) is ShadowRoot shadow && ShouldLog(shadow.Host))
        {
            Append(new FlatTreeChange(shadow.Host));
        }
    }

    private static bool HoldsSlot(Element element)
    {
        if (FlatTree.IsSlotElement(element))
        {
            return true;
        }

        for (var node = element.FirstChild; node is not null; node = node.NextInSubtree(element))
        {
            if (node is Element descendant && FlatTree.IsSlotElement(descendant))
            {
                return true;
            }
        }

        return false;
    }

    private static Node TreeRoot(Node node)
    {
        while ((node.ParentNode ?? (node as ShadowRoot)?.Host) is { } up)
        {
            node = up;
        }

        return node;
    }

    /// <summary>Records a change that can alter selector matching or a computed
    /// style and that the style change log does not describe.</summary>
    internal void NoteStyleInputChange()
    {
        _styleLogComplete = false;
        _styleChanges.Clear();
        _removedSubtrees.Clear();
    }

    /// <summary>The flat tree under <paramref name="host"/> changed without a
    /// change to its own children: it gained a shadow root, or its slots take
    /// different nodes. The caller has advanced <see cref="MutationVersion"/>.</summary>
    internal void RecordSlotAssignmentChange(Element host)
    {
        if (ShouldLog(host))
        {
            Append(new FlatTreeChange(host));
        }
        BumpLayoutInvalidationVersion();
        BumpRenderInvalidationVersion();
        RecordLayoutMutation(host, LayoutChangeKind.LayoutRelevantAttr);
    }

    /// <summary>Reports a node that entered or left <paramref name="parent"/>
    /// when it can move a slot: a slot inserted into or removed from a shadow
    /// tree changes what other slots of that tree render.</summary>
    internal void RecordSlotTreeChange(Node parent, Node child)
    {
        if (!RecordLayoutMutations
            || child is not Element element
            || parent.GetRootNode(default) is not ShadowRoot shadow)
        {
            return;
        }

        if (!HoldsSlot(element))
        {
            return;
        }

        RecordLayoutMutation(shadow.Host, LayoutChangeKind.LayoutRelevantAttr);
    }

    /// <summary>Removes and returns the mutations recorded since the last drain.
    /// Empty when nothing layout-relevant changed (or recording is off).</summary>
    public IReadOnlyList<LayoutMutation> DrainLayoutMutations()
    {
        if (_layoutMutations is null || _layoutMutations.Count == 0)
        {
            return Array.Empty<LayoutMutation>();
        }

        var snapshot = _layoutMutations.ToArray();
        _layoutMutations.Clear();
        return snapshot;
    }

    /// <summary>Per-attribute-name bump counter (diagnostic). Engine reads
    /// this after script execution to surface "which attribute caused all the
    /// re-layouts" without needing a full mutation log.</summary>
    public readonly Dictionary<string, int> AttributeMutationCounts =
        new(StringComparer.OrdinalIgnoreCase);

    internal void NoteAttributeMutation(string attrName)
    {
        AttributeMutationCounts.TryGetValue(attrName, out var n);
        AttributeMutationCounts[attrName] = n + 1;
    }

    /// <summary>
    /// Attribute names the document's styles read: every name in an attribute selector or an
    /// <c>attr()</c> function. The style engine that last styled the document owns the set and adds
    /// to it as it meets inline styles. Empty until a style engine is built for the document.
    /// </summary>
    public IReadOnlySet<string> StyleReferencedAttributes { get; set; } = EmptyAttributeSet;

    private static readonly IReadOnlySet<string> EmptyAttributeSet =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when a write to <paramref name="attributeName"/> on <paramref name="element"/> can change
    /// computed style, generated content, intrinsic size or painted content. That holds for the
    /// attributes the engine reads itself, for every attribute inside an inline <c>svg</c>, and for
    /// the names in <see cref="StyleReferencedAttributes"/>. A write to any other attribute advances
    /// neither <see cref="LayoutInvalidationVersion"/> nor <see cref="RenderInvalidationVersion"/>.
    /// </summary>
    public bool AttributeAffectsRendering(Element element, string attributeName)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(attributeName);

        return RenderingAttributes.IsReadByEngine(element, attributeName)
            || StyleReferencedAttributes.Contains(attributeName);
    }

    /// <summary>
    /// The element with keyboard focus, or null when the viewport has focus. Only the
    /// <see cref="HtmlFocus"/> focusing and unfocusing steps change it.
    /// </summary>
    public Element? FocusedElement
    {
        get;
        internal set
        {
            if (!ReferenceEquals(field, value))
            {
                var old = field;
                field = value;
                if (old is not null && ReferenceEquals(old, SpacePressed))
                {
                    SpacePressed = null;
                }

                if (old is not null && ReferenceEquals(old, PointerPressed))
                {
                    PointerPressed = null;
                }

                _selection?.ControlLostFocus();
                if (value is { Namespace: Element.HtmlNamespace } && HtmlFormControls.IsTextControl(value))
                {
                    Selection.SelectControl(value);
                }
                NoteFocusChange(old);
                NoteFocusChange(value);
                HtmlSelectPicker.FocusLeft(this, old);
            }
        }
    }

    // Selector queries can run inside an input listener before a layout pass.
    internal Func<Element, bool>? IsLabelFocusRendered { get; set; }
    internal Element? SpacePressed { get; set; }
    internal Element? PointerPressed { get; set; }

    // The hosts of the shadow trees around a focused element match :focus too.
    private static void NoteFocusChange(Element? element)
    {
        for (var current = element; current is not null; current = (current.GetRootNode(default) as ShadowRoot)?.Host)
        {
            current.NoteStatePseudoClassChange(ElementStatePseudoClass.Focus);
        }
    }

    /// <summary>HTML "target element": the element that matches <c>:target</c>, or null. The "scroll to the
    /// fragment" steps set it from the document's URL.</summary>
    public Element? TargetElement
    {
        get;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                var old = field;
                field = value;
                old?.NoteStatePseudoClassChange(ElementStatePseudoClass.Target);
                value?.NoteStatePseudoClassChange(ElementStatePseudoClass.Target);
            }
        }
    }

    /// <summary>True when <see cref="FocusedElement"/> matches <c>:focus-visible</c>.</summary>
    public bool FocusVisible
    {
        get;
        internal set
        {
            if (field != value)
            {
                field = value;
                FocusedElement?.NoteStatePseudoClassChange(ElementStatePseudoClass.Focus);
            }
        }
    }

    /// <summary>The kind of input the user last gave, for the <c>:focus-visible</c> heuristic, or
    /// <see cref="FocusTrigger.Unknown"/> before any input.</summary>
    internal FocusTrigger InputModality { get; set; }

    /// <summary>HTML autofocus processed flag: autofocus runs at most once per document.</summary>
    internal bool AutofocusProcessed { get; set; }

    public Events.PointerCaptureState PointerCapture { get; } = new();

    /// <summary>The host event target of the document's Window, or null for a
    /// document without a browsing context. UI events use it as their <c>view</c>.</summary>
    public Events.EventTarget? WindowTarget { get; set; }

    /// <summary>HTML <c>document.currentScript</c>: the classic script element
    /// that is running, or null for module scripts and outside script
    /// execution. The script host sets and restores it around each run.</summary>
    public Element? CurrentScript { get; internal set; }

    private readonly Dictionary<string, List<string>> _autocompleteValues =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetAutocompleteValues(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return Array.Empty<string>();
        }

        return _autocompleteValues.TryGetValue(fieldName, out var values)
            ? values.ToArray()
            : Array.Empty<string>();
    }

    internal void RecordAutocompleteValue(string fieldName, string value)
    {
        if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrEmpty(value))
        {
            return;
        }

        if (!_autocompleteValues.TryGetValue(fieldName, out var values))
        {
            values = new List<string>();
            _autocompleteValues[fieldName] = values;
        }
        if (!values.Contains(value, StringComparer.Ordinal))
        {
            values.Add(value);
        }
    }

    /// <summary>
    /// Host hook fired when a node is connected into this document's tree (via
    /// <see cref="Node.InsertBefore"/>). The engine subscribes to this so that
    /// <c>&lt;script&gt;</c> elements created and appended at runtime by JS are
    /// fetched and executed through the same compile+run path as parser-found
    /// scripts. Null when no host is attached (pure-DOM usage). Kept off the
    /// public surface — only the engine wires it during script execution.
    /// </summary>
    internal Action<Node>? NodeConnected { get; set; }

    /// <summary>Host hook fired after an attribute of an element in this
    /// document changes: (element, qualifiedName). The engine subscribes while
    /// it runs scripts, to fetch a <c>&lt;link&gt;</c> again when its
    /// <c>href</c>, <c>rel</c> or <c>disabled</c> changes.</summary>
    internal Action<Element, string>? ResourceAttributeChanged { get; set; }
    internal Action<Element>? StyleBlockUpdated { get; set; }

    // A document created through DOMImplementation has no task queue. It
    // can still notify its creator while the creator's session is alive.
    internal WeakReference<Action<Element>>? InactiveStyleUpdate { get; set; }

    /// <summary>The host's iframe and frame steps, or null when no host loads this document's frames.</summary>
    internal HtmlIFrameElements.Steps? FrameSteps { get; set; }

    /// <summary>HTML "prepare the script element" for a connected script whose <c>src</c> is set, or null when no
    /// host runs this document's scripts.</summary>
    internal Action<Element>? ScriptSrcSet { get; set; }

    internal Action<Element>? ScriptChildrenInserted { get; set; }

    /// <summary>The host's refresh pragma for a refresh meta element that becomes connected, or null.</summary>
    internal Action<Element>? MetaRefreshInserted { get; set; }

    /// <summary>[HTML] The document's "will declaratively refresh" flag: a refresh has started, so no other does.</summary>
    internal bool WillDeclarativelyRefresh { get; set; }

    // CSS Sizing 4 §5.3.1. Null until the first matching meta or parser body.
    internal string? EmbeddedSizingPolicy { get; set; }

    // HTML §8.1.8.1 event handler content attributes (on*) set while no script
    // realm handles them. The realm takes them once it attaches, so the parser
    // records an attribute and does no other work for it.
    private List<(Element Element, string Name)>? _pendingEventHandlerAttributes;
    private Action<Element, string>? _eventHandlerAttributeChanged;

    /// <summary>True once an element of this document has had an <c>on*</c>
    /// content attribute. A host starts scripting for such a document even when
    /// it has no <c>&lt;script&gt;</c> element.</summary>
    public bool HasEventHandlerAttributes { get; private set; }

    /// <summary>Installs the hook that receives (element, attribute local name)
    /// for every later <c>on*</c> content attribute change, and returns the
    /// changes recorded before it, in order. Null detaches the hook.</summary>
    internal IReadOnlyList<(Element Element, string Name)> AttachEventHandlerAttributes(Action<Element, string>? changed)
    {
        _eventHandlerAttributeChanged = changed;
        var pending = _pendingEventHandlerAttributes;
        _pendingEventHandlerAttributes = null;
        return pending ?? [];
    }

    internal void NoteEventHandlerAttribute(Element element, string localName)
    {
        HasEventHandlerAttributes = true;
        if (_eventHandlerAttributeChanged is { } changed)
        {
            changed(element, localName);
        }
        else
        {
            (_pendingEventHandlerAttributes ??= []).Add((element, localName));
        }
    }

    /// <summary>Fired after an attribute mutation on an element in this document:
    /// (element, qualifiedName, oldValue). Subscribed by MutationObserverBinding
    /// to queue attribute MutationRecords. Null when no observer is installed.</summary>
    internal Action<Element, string, string?, string?>? AttributeMutated { get; set; }

    /// <summary>Fired after a childList mutation: (target parent, addedNodes,
    /// removedNodes, previousSibling, nextSibling) — one of added/removed is
    /// non-empty. A DocumentFragment insertion reports all moved children in a
    /// single call (one MutationRecord per DOM §4.3). Subscribed by
    /// MutationObserverBinding to queue childList MutationRecords.</summary>
    internal Action<Node, IReadOnlyList<Node>?, IReadOnlyList<Node>?, Node?, Node?>? ChildListMutated { get; set; }

    /// <summary>Fired after a CharacterData (Text/Comment/CDATA) data change:
    /// (target, a reader of the old data). Subscribed by MutationObserverBinding for characterData
    /// MutationRecords.</summary>
    internal Action<Node, CharacterData.PreviousData>? CharacterDataMutated { get; set; }

    /// <summary>HTML iframe "removing steps": raised once for each <c>iframe</c>
    /// or <c>frame</c> element that leaves this document's tree, after it is
    /// disconnected.</summary>
    public event Action<Element>? FrameElementRemoved;

    internal Action<Element>? FrameElementRemovedHandlers => FrameElementRemoved;

    internal bool HasOpaqueRanges { get; set; }

    internal bool HasRadiosWithFormAttribute { get; set; }

    internal bool MayHaveCustomFormControls { get; set; }
    internal bool MayHaveCustomFormReferences { get; set; }

    /// <summary>Host state changed so operations waiting for visibility or system focus can retry.</summary>
    public event Action? ViewActivated;

    internal void NotifyViewActivated() => ViewActivated?.Invoke();

    /// <summary>The document's registry. A document without a browsing
    /// context can acquire a scoped registry through initialize().</summary>
    internal ICustomElementHost? CustomElementHost { get; set; }

    // The HTML layer supplies CSS color parsing for input elements.
    internal Func<string, bool, bool, string>? SerializeInputColor { get; set; }

    // An inert document can contain elements with explicit scoped registries
    // while keeping its own registry null.
    internal ICustomElementHost? ScopedReactionHost { get; set; }

    internal ICustomElementHost? CustomElementReactionHost => CustomElementHost ?? ScopedReactionHost;

    /// <summary>Raise <see cref="NodeConnected"/> for <paramref name="node"/>
    /// if a host has subscribed. Called from the tree-mutation path.</summary>
    internal void NotifyNodeConnected(Node node) => NodeConnected?.Invoke(node);

    public DocumentType? DocType
    {
        get
        {
            for (var child = FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is DocumentType type)
                {
                    return type;
                }
            }

            return null;
        }
    }

    public QuirksMode Mode { get; internal set; } = QuirksMode.NoQuirks;

    /// <summary>Queues a task on the HTML user interaction task source of the document's window. Null for a
    /// document that no window with an event loop holds.</summary>
    internal Action<Action>? UserInteractionTaskQueue { get; set; }

    /// <summary>The associated window's microtask queue for DOM updates.</summary>
    internal Action<Action>? QueueDomMicrotask { get; set; }
    internal bool MayHoldSelectedContent { get; private set; }
    internal bool MayHaveParserFormOwners { get; set; }

    internal bool WindowDiscarded { get; set; }
    internal bool IsInitialAboutBlank { get; set; }
    internal int UnloadCounter { get; set; }
    internal int PlannedFormNavigations { get; set; }

    /// <summary>Queues <paramref name="task"/> on the user interaction task source. Returns false, and drops
    /// the task, when the document has no task queue.</summary>
    internal bool QueueUserInteractionTask(Action task)
    {
        if (UserInteractionTaskQueue is not { } queue)
        {
            return false;
        }

        queue(task);
        return true;
    }

    private DomSelection? _selection;

    internal DomSelection? ExistingSelection => _selection;

    /// <summary>Selection API §3: the selection associated with this document.
    /// Script reaches it only when the document has a browsing context.</summary>
    public DomSelection Selection => _selection ??= new DomSelection(this);

    /// <summary>HTML §6.8.2 design mode enabled: every HTML element of the document is editable.</summary>
    public bool DesignModeEnabled { get; private set; }

    /// <summary>HTML §6.8.2 <c>designMode</c>: <c>"on"</c> or <c>"off"</c>. Setting another value
    /// does nothing. Turning it on collapses the selection to the start of the document and
    /// focuses the viewport.</summary>
    public string DesignMode
    {
        get => DesignModeEnabled ? "on" : "off";
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            bool enable;
            if (value.Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                enable = true;
            }
            else if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                enable = false;
            }
            else
            {
                return;
            }

            if (enable == DesignModeEnabled)
            {
                return;
            }

            DesignModeEnabled = enable;
            NoteStyleInputChange();
            BumpMutationVersion();
            BumpLayoutInvalidationVersion();
            if (enable)
            {
                // The focusing steps for the document element: its focusable area is the viewport,
                // so the focused element gets blur and focusout.
                Selection.Collapse(this, 0);
                HtmlFocus.FocusViewport(this, EventDispatch.Direct);
            }
        }
    }

    private Editing.Editor? _editor;

    /// <summary>The document's editing state: undo history, pending typing style and the active
    /// composition of its editing hosts.</summary>
    public Editing.Editor Editor => _editor ??= new Editing.Editor(this);

    /// <summary>DOM §4.5 createRange: a live range at (this, 0).</summary>
    public DomRange CreateRange() => new(this);

    /// <summary>True when this is an HTML document (created by the HTML parser
    /// or <c>createHTMLDocument</c>). False for XML documents created via
    /// <c>implementation.createDocument</c>. Affects name-casing in
    /// <c>createAttribute</c> (HTML lower-cases, XML preserves).</summary>
    public bool IsHtml { get; set; } = true;

    /// <summary>HTML "allow declarative shadow roots": whether the HTML parser turns a
    /// <c>template</c> with <c>shadowrootmode</c> into a shadow root while parsing this
    /// document, including markup that <c>document.write</c> adds. True for a document
    /// that navigation creates; false for <c>DOMParser</c>, <c>createHTMLDocument</c>
    /// and fragment parsing.</summary>
    public bool AllowDeclarativeShadowRoots { get; init; }

    internal bool IsFragmentParserDocument { get; init; }

    /// <summary>HTML "an iframe srcdoc document": the parser never puts it in quirks
    /// or limited-quirks mode, whatever its doctype.</summary>
    public bool IsIframeSrcdocDocument { get; init; }

    private static readonly Url.Url AboutBlankUrl = new("about", null, null, "blank", null, null);

    private Func<Url.Url>? _urlSource;
    private Url.Url? _aboutBaseUrl;
    private FrozenBaseUrl? _frozenBaseUrl;

    // Set once an HTML base element belongs to this document, so documents
    // without one skip the base element checks on every insertion and removal.
    private bool _mayHoldBaseElement;

    // HTML §4.2.3: the first base element with an href in tree order, and the
    // URL its href parsed to when it froze. Url is null when the href did not
    // parse or named a data: or javascript: URL.
    private sealed record FrozenBaseUrl(Element Element, Url.Url? Url);

    /// <summary>HTML "the document's URL": about:blank until the host gives the
    /// document one through <see cref="SetUrl"/> or <see cref="SetUrlSource"/>.</summary>
    public Url.Url Url => _urlSource?.Invoke() ?? AboutBlankUrl;

    /// <summary>Whether the host has given the document its URL.</summary>
    public bool HasUrl => _urlSource is not null;

    /// <summary>The host's Content Security Policy <c>base-uri</c> check, or null
    /// for a document without a policy. It returns whether a <c>base</c> element
    /// may set the document base URL to the URL, and reports any violation itself.
    /// The host sets it before it gives the document its URL.</summary>
    public Func<Element, Url.Url, bool>? BaseUrlCheck { get; set; }

    internal Action<Element, string>? OpenBackgroundLink { get; set; }

    internal Action<Document>? ConsumePickerActivation { get; set; }

    /// <summary>Gives a new document its URL before its script runs.
    /// <paramref name="aboutBaseUrl"/> is HTML's "about base URL": the creator's
    /// document base URL for an about:blank or about:srcdoc document, or null.
    /// A <c>base</c> element the parser already inserted freezes its URL again,
    /// against the new fallback base URL.</summary>
    public void SetUrl(Url.Url url, Url.Url? aboutBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(url);
        _urlSource = () => url;
        _aboutBaseUrl = aboutBaseUrl;
        RefreezeBaseUrl();
    }

    /// <summary>Has the document's URL follow <paramref name="source"/>, such as a
    /// session history entry that <c>pushState</c> changes. A <c>base</c> element
    /// freezes its URL against the source's current URL now, and later URL changes
    /// leave that frozen URL as it is.</summary>
    public void SetUrlSource(Func<Url.Url> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _urlSource = source;
        RefreezeBaseUrl();
    }

    /// <summary>HTML "fallback base URL": the about base URL for an about:blank or
    /// about:srcdoc document that has one, otherwise the document's URL.</summary>
    public Url.Url FallbackBaseUrl
    {
        get
        {
            var url = Url;
            return _aboutBaseUrl is { } aboutBase && url is { Scheme: "about", Host: null, Path: "blank" or "srcdoc" }
                ? aboutBase
                : url;
        }
    }

    /// <summary>HTML "document base URL": the frozen base URL of the first
    /// <c>base</c> element with an <c>href</c> in tree order, or the fallback base
    /// URL. Every relative URL the document resolves goes through it.</summary>
    public Url.Url BaseUrl
    {
        get
        {
            // The base-uri check runs on read, as a policy can arrive after the
            // base element froze. A blocked or failed href gives the current
            // fallback base URL.
            if (_frozenBaseUrl is { Url: { } frozen } entry && (BaseUrlCheck?.Invoke(entry.Element, frozen) ?? true))
            {
                return frozen;
            }

            return FallbackBaseUrl;
        }
    }

    /// <summary>Parses <paramref name="url"/> against the document base URL.
    /// Returns null when it does not parse.</summary>
    public Url.Url? ResolveUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Starling.Url.UrlParser.Parse(url, BaseUrl, CharacterSet) is { IsOk: true } parsed ? parsed.Value : null;
    }

    internal void NoteElementOwned(Element element)
    {
        if (element.IsFormAssociatedCustomElement)
        {
            MayHaveCustomFormControls = true;
        }

        if (!MayHoldSelectedContent && element is { Namespace: Element.HtmlNamespace, LocalName: "selectedcontent" })
        {
            MayHoldSelectedContent = true;
        }

        if (!MayHaveParserFormOwners && element.FormStateIfAny?.ParserFormOwner is not null)
        {
            MayHaveParserFormOwners = true;
        }

        if (!_mayHoldBaseElement && IsHtmlBase(element))
        {
            _mayHoldBaseElement = true;
        }
    }

    internal void NoteBaseHrefChanged(Element baseElement)
    {
        if (IsInDocumentTree(baseElement))
        {
            UpdateFrozenBaseUrl(hrefChanged: baseElement);
        }
    }

    private void NoteBaseElementsMoved(Node parent, Node child)
    {
        if (_mayHoldBaseElement && HoldsBaseElement(child) && IsInDocumentTree(parent))
        {
            UpdateFrozenBaseUrl(hrefChanged: null);
        }
    }

    private void RefreezeBaseUrl()
    {
        _frozenBaseUrl = null;
        if (_mayHoldBaseElement)
        {
            UpdateFrozenBaseUrl(hrefChanged: null);
        }
    }

    // HTML §4.2.3: a base element freezes its URL when it becomes the first base
    // element with an href in tree order, and again when the href of that first
    // element changes. Otherwise the frozen URL stays, even when the fallback
    // base URL moves.
    private void UpdateFrozenBaseUrl(Element? hrefChanged)
    {
        var first = FirstBaseElementWithHref();
        if (first is null)
        {
            _frozenBaseUrl = null;
            return;
        }

        if (_frozenBaseUrl is { } current && ReferenceEquals(current.Element, first) && !ReferenceEquals(first, hrefChanged))
        {
            return;
        }

        var parsed = Starling.Url.UrlParser.Parse(first.GetAttribute("href") ?? "", FallbackBaseUrl, CharacterSet);
        var url = parsed is { IsOk: true } && parsed.Value.Scheme is not ("data" or "javascript") ? parsed.Value : null;
        _frozenBaseUrl = new FrozenBaseUrl(first, url);
    }

    private Element? FirstBaseElementWithHref()
    {
        foreach (var node in Descendants())
        {
            if (node is Element element && IsHtmlBase(element) && element.HasAttribute("href"))
            {
                return element;
            }
        }

        return null;
    }

    private static bool HoldsBaseElement(Node root)
    {
        if (root is Element element && IsHtmlBase(element))
        {
            return true;
        }

        if (root.FirstChild is null)
        {
            return false;
        }

        foreach (var node in root.Descendants())
        {
            if (node is Element descendant && IsHtmlBase(descendant))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHtmlBase(Element element) => element is { LocalName: "base", Namespace: Element.HtmlNamespace };

    /// <summary>HTML §3.1.4 current document readiness. A document that no loader
    /// drives is complete.</summary>
    public DocumentReadyState ReadyState { get; private set; } = DocumentReadyState.Complete;

    /// <summary>HTML §3.1.4 "update the current document readiness": sets the
    /// readiness and fires <c>readystatechange</c> when it changes.</summary>
    public void UpdateReadiness(DocumentReadyState readiness)
    {
        if (ReadyState == readiness)
        {
            return;
        }

        ReadyState = readiness;
        DispatchEvent(new Events.Event("readystatechange", new Events.EventInit(Bubbles: false, Cancelable: false)));
    }

    /// <summary>DOM §4.5 — the document's content type. Until one is set it is
    /// "text/html" for an HTML document and "application/xml" for any other.
    /// <c>createDocument</c> sets it from the root element's namespace
    /// (HTML → application/xhtml+xml, SVG → image/svg+xml, else application/xml).</summary>
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public string ContentType
    {
        get => field ?? (IsHtml ? "text/html" : "application/xml");
        set;
    }

    /// <summary>DOM §4.5 the document's encoding, as an Encoding Standard name
    /// such as "UTF-8" or "windows-1252". A loader sets it to the encoding it
    /// decoded the response with. Documents created by script stay UTF-8.</summary>
    public string CharacterSet { get; set; } = "UTF-8";

    // ---- DOM §4.9 — createAttribute / createAttributeNS --------------------

    /// <summary>DOM §4.9 createAttribute — creates a new detached Attr node
    /// with the given local name and no namespace. Case is preserved by this
    /// method; the JS binding is responsible for lower-casing on HTML documents.</summary>
    public AttrNode CreateAttribute(string localName)
    {
        ArgumentException.ThrowIfNullOrEmpty(localName);
        return new AttrNode(localName) { OwnerDocument = this };
    }

    /// <summary>DOM §4.9 createAttributeNS — creates a new detached Attr node
    /// with a namespace URI and qualified name. Name validation and
    /// namespace/prefix consistency checks are enforced by the JS binding layer
    /// (ValidateQualifiedName) before calling this method.</summary>
    public AttrNode CreateAttributeNS(string? @namespace, string qualifiedName)
    {
        ArgumentException.ThrowIfNullOrEmpty(qualifiedName);
        var attr = AttrNode.CreateNamespaced(qualifiedName, @namespace);
        attr.OwnerDocument = this;
        return attr;
    }

    public Element CreateElement(string tagName, string? @namespace = null)
    {
        Element e = IsHtmlTemplate(tagName, @namespace)
            ? new HtmlTemplateElement(tagName, @namespace)
            : @namespace == Svg.SvgElement.SvgNamespace
            ? Element.CreateNamespaced(@namespace, tagName)
            : new Element(tagName, @namespace);
        e.OwnerDocument = this;
        NoteElementOwned(e);
        return e;
    }

    /// <summary>DOM §4.5 createElementNS — preserves the qualified name's case and
    /// splits the prefix (unlike <see cref="CreateElement(string,string?)"/>).</summary>
    public Element CreateElementNS(string? @namespace, string qualifiedName)
    {
        // <template> is HTML-only, so the rare createElementNS("…/xhtml",
        // "template") still needs the specialized type for template.content.
        var local = LocalNameOf(qualifiedName);
        Element e = local == "template" && @namespace == Element.HtmlNamespace
            ? new HtmlTemplateElement(qualifiedName, local, qualifiedName.Length == local.Length ? null : qualifiedName[..^(local.Length + 1)])
            : Element.CreateNamespaced(@namespace, qualifiedName);
        e.OwnerDocument = this;
        NoteElementOwned(e);
        return e;
    }

    /// <summary>DOM §4.5 createElement in a non-HTML document. Unlike
    /// <see cref="CreateElementNS"/>, a colon does not split a prefix.</summary>
    public Element CreateUnprefixedElement(string? @namespace, string localName)
    {
        Element e = localName == "template" && @namespace == Element.HtmlNamespace
            ? new HtmlTemplateElement(localName, @namespace)
            : Element.CreateUnprefixed(@namespace, localName);
        e.OwnerDocument = this;
        NoteElementOwned(e);
        return e;
    }

    // True when (tagName, namespace) names the HTML <template> element. A null or
    // empty namespace is the HTML namespace in this engine's element model.
    private static bool IsHtmlTemplate(string tagName, string? @namespace)
        => string.Equals(tagName, "template", StringComparison.OrdinalIgnoreCase)
           && (string.IsNullOrEmpty(@namespace) || @namespace == Element.HtmlNamespace);

    private static string LocalNameOf(string qualifiedName)
    {
        var i = qualifiedName.IndexOf(':', StringComparison.Ordinal);
        return i >= 0 ? qualifiedName[(i + 1)..] : qualifiedName;
    }

    public Text CreateText(string data) => CreateTextNode(data);

    public Text CreateTextNode(string data)
        => new(data) { OwnerDocument = this };

    public Comment CreateComment(string data)
        => new(data) { OwnerDocument = this };

    public CData CreateCDataSection(string data)
        => new(data) { OwnerDocument = this };

    public ProcessingInstruction CreateProcessingInstruction(string target, string data)
        => new(target, data) { OwnerDocument = this };

    public DocumentFragment CreateDocumentFragment()
        => new() { OwnerDocument = this };

    public DocumentType CreateDocumentType(string name, string publicId = "", string systemId = "")
        => new(name, publicId, systemId) { OwnerDocument = this };

    public Element? DocumentElement
    {
        get
        {
            for (var child = FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Element element)
                {
                    return element;
                }
            }

            return null;
        }
    }

    public Element? Head
    {
        get
        {
            for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
            {
                if (node is Element { LocalName: "head" } element)
                {
                    return element;
                }
            }

            return null;
        }
    }

    public Element? Body
    {
        get
        {
            for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
            {
                if (node is Element { LocalName: "body" } element)
                {
                    return element;
                }
            }

            return null;
        }
    }

    private DocumentNamedElements? _namedElements;

    /// <summary>False when no element of the document tree has
    /// <paramref name="name"/> as its ID, or as the name of an element kind
    /// that named-property lookups match; such a lookup then matches nothing.
    /// True means a match is possible, not certain. The first call indexes the
    /// tree; later tree and attribute changes keep the index current.</summary>
    internal bool MayHaveNamedElement(string name) => NamedElements.MayContain(name);

    /// <summary>The index behind <see cref="MayHaveNamedElement"/>, built on first use.</summary>
    internal DocumentNamedElements NamedElements => _namedElements ??= DocumentNamedElements.Build(this);

    internal void NoteNamedAttributeChange(Element element, string localName, string? oldValue, string? newValue)
    {
        if (_namedElements is { } named && IsInDocumentTree(element))
        {
            named.AttributeChanged(element, localName, oldValue, newValue);
        }
    }

    // The document tree excludes shadow trees, so the walk stops at a shadow root.
    internal bool IsInDocumentTree(Node node)
    {
        var current = node;
        while (current.ParentNode is { } parent)
        {
            current = parent;
        }

        return ReferenceEquals(current, this);
    }

    public Element? GetElementById(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.Length == 0)
        {
            return null;
        }

        for (var node = FirstChild; node is not null; node = node.NextInSubtree(this))
        {
            if (node is Element element && element.Id == id)
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>The document's doctype child, or null. DOM §4.5 <c>doctype</c>.</summary>
    public DocumentType? Doctype
    {
        get
        {
            for (var n = FirstChild; n is not null; n = n.NextSibling)
            {
                if (n is DocumentType dt)
                {
                    return dt;
                }
            }

            return null;
        }
    }

    // One live collection per argument while a caller holds it, as browsers return the same object for
    // the same argument, so repeated calls between mutations reuse one walk. The references are weak
    // because a collection's last walk holds the elements it found, even after they leave the document.
    private Dictionary<string, WeakReference<LiveElementCollection>>? _tagCollections;
    private Dictionary<string, WeakReference<LiveElementCollection>>? _classCollections;
    private Dictionary<string, WeakReference<LiveElementCollection>>? _nameCollections;

    private LiveElementCollection Collection(ref Dictionary<string, WeakReference<LiveElementCollection>>? cache, string key,
        Func<Document, string, LiveElementCollection> create)
    {
        cache ??= new(StringComparer.Ordinal);
        if (cache.TryGetValue(key, out var held) && held.TryGetTarget(out var collection))
        {
            return collection;
        }

        foreach (var (name, reference) in cache)
        {
            if (!reference.TryGetTarget(out _))
            {
                cache.Remove(name);
            }
        }

        collection = create(this, key);
        cache[key] = new WeakReference<LiveElementCollection>(collection);
        return collection;
    }

    public IReadOnlyList<Element> GetElementsByTagName(string name) => ElementsByTagName(name);

    // Engine traversals keep the snapshot enumerator unboxed.
    internal LiveElementCollection ElementsByTagName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Collection(ref _tagCollections, name, static (doc, key) =>
        {
            var htmlName = Starling.Common.Text.AsciiCase.Lowercase(key);
            var htmlDocument = doc.IsHtml;
            return new LiveElementCollection(doc, element => element.HasQualifiedName(key, htmlName, htmlDocument));
        });
    }

    public IReadOnlyList<Element> GetElementsByClassName(string names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return Collection(ref _classCollections, names, static (doc, key) =>
        {
            // DOM §4.2.6: the class names are an ordered set split on ASCII whitespace.
            var classes = key.Split(HtmlInputTypes.AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries);
            return new LiveElementCollection(doc, element => element.HasAllClasses(classes));
        });
    }

    /// <summary>HTML §3.1.5 <c>getElementsByName</c>: the elements whose <c>name</c> attribute is
    /// <paramref name="name"/>, live.</summary>
    internal IReadOnlyList<Element> ElementsNamed(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Collection(ref _nameCollections, name, static (doc, key) =>
            new LiveElementCollection(doc, element => element.GetAttribute("name") == key));
    }

    public IReadOnlyList<Element> GetElementsByTagNameNS(string? @namespace, string localName)
    {
        ArgumentNullException.ThrowIfNull(localName);
        var anyNs = @namespace == "*";
        var anyLocal = localName == "*";
        var ns = string.IsNullOrEmpty(@namespace) ? null : @namespace;
        return new LiveElementCollection(this, element =>
            (anyNs || element.NamespaceURI == ns)
            && (anyLocal || element.LocalName.Equals(localName, StringComparison.Ordinal)));
    }

    /// <summary>
    /// DOM §4.5.1 — create and initialize a new Document with a minimal HTML
    /// skeleton: a doctype, an &lt;html&gt; root, a &lt;head&gt; (optionally with
    /// a &lt;title&gt; child whose text is <paramref name="title"/>), and a
    /// &lt;body&gt;. Returns the document ready for use as an off-screen context
    /// for fragment parsing (e.g. DOMImplementation.createHTMLDocument).
    /// </summary>
    /// <param name="title">
    /// The text content for the &lt;title&gt; element. When <c>null</c> the spec
    /// says no &lt;title&gt; element is created; an empty string creates a
    /// &lt;title&gt; with empty text (matching jQuery's
    /// <c>createHTMLDocument("")</c> call).
    /// </param>
    public static Document CreateHtmlDocument(string? title = null)
    {
        var doc = new Document();

        // 1. DOCTYPE
        var doctype = doc.CreateDocumentType("html");
        doc.AppendChild(doctype);

        // 2. <html>
        var html = doc.CreateElement("html");
        doc.AppendChild(html);

        // 3. <head> (+ optional <title>)
        var head = doc.CreateElement("head");
        html.AppendChild(head);
        if (title is not null)
        {
            var titleEl = doc.CreateElement("title");
            titleEl.AppendChild(doc.CreateTextNode(title));
            head.AppendChild(titleEl);
        }

        // 4. <body>
        var body = doc.CreateElement("body");
        html.AppendChild(body);

        return doc;
    }
}

public enum QuirksMode
{
    NoQuirks,
    LimitedQuirks,
    Quirks,
}
