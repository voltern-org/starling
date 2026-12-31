// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

public sealed class DomImplementation(Document owner)
{
    public DocumentType CreateDocumentType(string name, string publicId, string systemId)
    {
        if (name.AsSpan().IndexOfAny("> \t\n\r\f\0") >= 0)
        {
            throw DomException.Create("InvalidCharacterError", $"'{name}' is not a valid doctype name");
        }

        return owner.CreateDocumentType(name, publicId, systemId);
    }

    public Document CreateDocument(string? ns, string qualifiedName, DocumentType? doctype)
    {
        var document = new Document
        {
            IsHtml = false,
            SerializeInputColor = owner.OutsideTemplates().SerializeInputColor,
            ContentType = ns switch
            {
                Element.HtmlNamespace => "application/xhtml+xml",
                "http://www.w3.org/2000/svg" => "image/svg+xml",
                _ => "application/xml",
            },
        };
        HtmlDetails.InheritTasks(document, owner);
        var root = qualifiedName.Length == 0 ? null : document.CreateQualifiedElement(ns, qualifiedName);
        if (doctype is not null)
        {
            document.AppendChild(doctype);
        }

        if (root is not null)
        {
            document.AppendChild(root);
        }

        return document;
    }

    public Document CreateHTMLDocument(string? title)
    {
        var document = Document.CreateHtmlDocument(title);
        HtmlDetails.InheritTasks(document, owner);
        var context = owner.OutsideTemplates();
        document.SerializeInputColor = context.SerializeInputColor;
        document.InactiveStyleUpdate = context.StyleBlockUpdated is { } update ? new(update) : context.InactiveStyleUpdate;
        return document;
    }

    public bool HasFeature() => true;
}
