// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

/// <summary>
/// Content patching: a <c>template</c> start tag with a <c>for</c> attribute
/// replaces the content that processing instruction markers delimit
/// (WHATWG HTML §4.12.3 and the template steps of §13.2.6.4.4).
/// </summary>
public sealed partial class HtmlTreeBuilder
{
    /// <summary>§13.2.4.2 "parser namespace": a template that patches content
    /// has the namespace of that content.</summary>
    private static string ParserNamespace(Element element)
        => element is HtmlTemplateElement { ContentPatch: { } patch } ? patch.ContentNamespace : element.Namespace;

    /// <summary>
    /// The <c>for</c> branch of the "in head" template start tag steps.
    /// Returns false when the ordinary template steps apply. Otherwise the
    /// template is on the stack of open elements and is not in the tree.
    /// </summary>
    private bool TryStartContentPatch(StartTagToken start)
    {
        // A valid shadowrootmode supersedes for, also where the parser
        // inserts that template as an ordinary element.
        if (ShadowRootModeOf(start) is not null || !HasAttribute(start, "for"))
        {
            return false;
        }

        var template = (HtmlTemplateElement)CreateElementForToken(start, HtmlNs);
        var (scope, referenceChild) = AppropriatePlaceForInserting();
        if (referenceChild is not null && !ReferenceEquals(referenceChild.ParentNode, scope))
        {
            _openElements.Push(template);
            return true;
        }

        if (!PrepareContentPatching(ContentPatchScope(scope), template))
        {
            return false;
        }

        _openElements.Push(template);
        SwitchTemplateMode(ParserNamespace(template) == HtmlNs ? InsertionMode.InTemplate : InsertionMode.InBody);
        return true;
    }

    // A template in body can patch head. A fragment parser whose context or
    // target is body does not have body on its stack.
    private Node ContentPatchScope(Node scope) =>
        scope is Element element && ReferenceEquals(element.OwnerDocument?.Body, element)
            && _openElements.Contains(element) && element.ParentNode is { } bodyParent
            ? bodyParent
            : scope;

    /// <summary>§4.12.3 "prepare content patching". On success the template
    /// holds the patch and the nodes between the markers are removed.</summary>
    private bool PrepareContentPatching(Node scope, HtmlTemplateElement template)
    {
        if (!_contentPatchingAllowed)
        {
            return false;
        }

        // Fragment parser nodes are in a temporary document, so the
        // definition comes from the document of the context element.
        var registryDocument = _fragmentContext?.OwnerDocument ?? _document;
        if (registryDocument.CustomElementHost?.HasDefinitionFor(template) == true)
        {
            return false;
        }

        var markerName = template.GetAttribute("for");
        if (string.IsNullOrEmpty(markerName) || FindMarkers(scope, markerName) is not var (startMarker, endMarker))
        {
            return false;
        }

        var insertionTarget = startMarker.ParentNode!;
        var patchTarget = insertionTarget switch
        {
            // The root of a fragment parser stands for the fragment that receives its children.
            _ when _fragmentContext is not null && ReferenceEquals(insertionTarget, _openElements[0]) => _fragmentContext,
            ShadowRoot shadowRoot => shadowRoot.Host,
            HtmlTemplateElement.TemplateContents contents => contents.Host,
            // The fragment that the HTML fragment parsing algorithm returns.
            DocumentFragment => _fragmentContext,
            _ => insertionTarget as Element,
        };
        if (patchTarget is { Namespace: MathMlNs, LocalName: "annotation-xml" }
            || (patchTarget is not null && IsMathMlTextIntegrationPoint(patchTarget)))
        {
            return false;
        }

        template.ContentPatch = new TemplateContentPatch(insertionTarget, startMarker, endMarker, ParserContextNamespace(patchTarget));
        if (ReferenceEquals(startMarker, endMarker))
        {
            return true;
        }

        var removedNodes = new List<Node>();
        for (var node = startMarker.NextSibling; node is not null && !ReferenceEquals(node, endMarker); node = node.NextSibling)
        {
            removedNodes.Add(node);
        }

        // A removal can run script, such as a pagehide listener of a removed
        // frame. That script must not write into this parser.
        var scopeInsertion = DynamicMarkupInsertion.For(scope as Document ?? scope.OwnerDocument ?? _document);
        var parserInsertion = DynamicMarkupInsertion.For(_document);
        scopeInsertion.ThrowOnDynamicMarkupInsertionCounter++;
        if (!ReferenceEquals(parserInsertion, scopeInsertion))
        {
            parserInsertion.ThrowOnDynamicMarkupInsertionCounter++;
        }

        try
        {
            foreach (var node in removedNodes)
            {
                // The script of an earlier removal can move the node. It is removed from where it is now.
                node.ParentNode?.RemoveChild(node);
            }
        }
        finally
        {
            if (!ReferenceEquals(parserInsertion, scopeInsertion))
            {
                parserInsertion.ThrowOnDynamicMarkupInsertionCounter--;
            }

            scopeInsertion.ThrowOnDynamicMarkupInsertionCounter--;
        }

        return true;
    }

    /// <summary>§4.12.3 "find markers": the first <c>marker</c> or
    /// <c>start</c> processing instruction below <paramref name="scope"/> whose
    /// <c>name</c> attribute is <paramref name="name"/>. A <c>marker</c> is
    /// its own end. A <c>start</c> without a matching <c>end</c> sibling has a
    /// null end.</summary>
    private (ProcessingInstruction Start, ProcessingInstruction? End)? FindMarkers(Node scope, string name)
    {
        var document = scope.OwnerDocument;
        if (_patchIndex is null || document is null || !_patchIndex.IsCurrent(scope, document))
        {
            _patchIndex = new PatchIndex(scope, document);
        }
        var instruction = _patchIndex.First(name);
        if (instruction is null)
        {
            return null;
        }
        if (instruction.Target == "marker")
        {
            return (instruction, instruction);
        }

        var depth = 0;
        for (var sibling = instruction.NextSibling; sibling is not null; sibling = sibling.NextSibling)
        {
            if (sibling is ProcessingInstruction other)
            {
                var next = PatchMarker(other.Target, depth);
                if (next == 1)
                {
                    return (instruction, other);
                }
                depth = next - 2;
            }
        }
        return (instruction, null);
    }

    // Patches often arrive in reverse order, after all placeholders.
    // Keep only the latest scope and discard consumed entries on lookup.
    private PatchIndex? _patchIndex;

    private sealed class PatchIndex
    {
        private readonly Node _scope;
        private readonly Document? _document;
        private readonly int _version;
        private readonly Dictionary<string, Queue<ProcessingInstruction>> _byName = new(StringComparer.Ordinal);

        internal PatchIndex(Node scope, Document? document)
        {
            _scope = scope;
            _document = document;
            _version = document?.ProcessingInstructionVersion ?? 0;
            foreach (var node in scope.Descendants())
            {
                if (node is not ProcessingInstruction instruction || instruction.GetAttribute("name") is not { Length: > 0 } name
                    || PatchMarker(instruction.Target, -1) == 1)
                {
                    continue;
                }
                if (!_byName.TryGetValue(name, out var matches))
                {
                    matches = new Queue<ProcessingInstruction>(1);
                    _byName.Add(name, matches);
                }
                matches.Enqueue(instruction);
            }
        }

        internal bool IsCurrent(Node scope, Document document)
            => scope == _scope && document == _document && document.ProcessingInstructionVersion == _version;

        internal ProcessingInstruction? First(string name)
        {
            if (_byName.TryGetValue(name, out var matches))
            {
                while (matches.TryPeek(out var instruction))
                {
                    if (_scope.Contains(instruction))
                    {
                        return instruction;
                    }
                    matches.Dequeue();
                }
            }
            return null;
        }
    }

    // A negative depth looks for a starting instruction. Once inside a
    // range, 1 stops the scan and higher results carry the depth plus two.
    private static int PatchMarker(string target, int depth)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlPatchMarker(target, depth) is > 0 and var result)
        {
            return result;
        }
#endif
        if (depth < 0)
        {
            return target switch { "marker" => 3, "start" => 2, _ => 1 };
        }
        return depth + (target switch { "start" => 3, "end" => 1, _ => 2 });
    }

    /// <summary>§13.2.4.2 "resolve a parser context namespace" for an element
    /// or the host of a fragment. Null stands for a fragment without a host.</summary>
    private static string ParserContextNamespace(Element? node)
    {
        if (node is null)
        {
            return HtmlNs;
        }

        if (node is HtmlTemplateElement)
        {
            return ParserNamespace(node);
        }

        return !IsHtmlIntegrationPoint(node) && node.Namespace is SvgNs or MathMlNs ? node.Namespace : HtmlNs;
    }

    /// <summary>The template end tag steps for a template that patches
    /// content: remove its markers and end the patch. An aborted fragment
    /// parser keeps the markers.</summary>
    private void FinishContentPatch()
    {
        for (var i = _openElements.Count - 1; i >= 0; i--)
        {
            if (_openElements[i] is not HtmlTemplateElement template)
            {
                continue;
            }

            if (template.ContentPatch is { } patch)
            {
                if (_adjusted is not { Aborted: true })
                {
                    patch.StartMarker.ParentNode?.RemoveChild(patch.StartMarker);
                    patch.EndMarker?.ParentNode?.RemoveChild(patch.EndMarker);
                }

                template.ContentPatch = null;
            }

            return;
        }
    }
}
