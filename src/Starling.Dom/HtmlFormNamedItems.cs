// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>
/// HTML §4.10.3 named properties of a <c>form</c> element: its listed controls
/// by ID or name, then its <c>img</c> elements, then the past names map, which
/// keeps answering with an element after it is renamed.
/// </summary>
public static class HtmlFormNamedItems
{
    /// <summary>The value of <c>form[name]</c>: an <see cref="Element"/>, a
    /// <see cref="RadioNodeList"/> when several elements match, or null. A single
    /// match is recorded in the past names map.</summary>
    public static object? Get(Element form, string name)
    {
        if (name.Length == 0)
        {
            return null;
        }

        var match = HtmlFormControlsCollection.For(form).NamedControl(name);
        if (match is null)
        {
            var images = Images(form, name);
            match = images.Count switch
            {
                0 => null,
                1 => images[0],
                _ => new RadioNodeList(() => Images(form, name)),
            };
        }

        if (match is RadioNodeList)
        {
            return match;
        }

        var pastNames = form.FormState.PastNames;
        if (match is Element element)
        {
            pastNames ??= form.FormState.PastNames = new(StringComparer.Ordinal);
            pastNames.Remove(name);
            pastNames.Add(name, element);
            return element;
        }

        if (pastNames is not null && pastNames.TryGetValue(name, out var past))
        {
            // An element that changed form owner leaves the map.
            if (ReferenceEquals(HtmlFormControls.FormOwner(past), form))
            {
                return past;
            }

            pastNames.Remove(name);
        }

        return null;
    }

    /// <summary>The supported property names: control names, then image names,
    /// then past names, without duplicates.</summary>
    public static IEnumerable<string> SupportedNames(Element form)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in HtmlFormControlsCollection.For(form).SupportedNames)
        {
            if (seen.Add(name))
            {
                yield return name;
            }
        }

        foreach (var image in OwnedImages(form))
        {
            var id = image.Id;
            if (id.Length > 0 && seen.Add(id))
            {
                yield return id;
            }

            if (image.GetAttribute("name") is { Length: > 0 } name && seen.Add(name))
            {
                yield return name;
            }
        }

        if (form.FormStateIfAny?.PastNames is { } pastNames)
        {
            foreach (var (name, element) in pastNames)
            {
                if (ReferenceEquals(HtmlFormControls.FormOwner(element), form) && seen.Add(name))
                {
                    yield return name;
                }
            }
        }
    }

    private static List<Element> Images(Element form, string name)
    {
        var result = new List<Element>();
        // A form in the document tree has its images indexed, so a name no
        // element carries needs no walk.
        if (form.OwnerDocument is { } document && document.IsInDocumentTree(form) && !document.MayHaveNamedElement(name))
        {
            return result;
        }

        foreach (var image in OwnedImages(form))
        {
            if (image.Id == name || image.GetAttribute("name") == name)
            {
                result.Add(image);
            }
        }

        return result;
    }

    private static IEnumerable<Element> OwnedImages(Element form)
    {
        var scope = form.FormStateIfAny?.ParserControls is { Count: > 0 } ? HtmlFormControls.TreeRoot(form) : form;
        foreach (var node in scope.Descendants())
        {
            if (node is Element { LocalName: "img", Namespace: Element.HtmlNamespace } image
                && ReferenceEquals(HtmlFormControls.FormOwner(image), form))
            {
                yield return image;
            }
        }
    }
}
