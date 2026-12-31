// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// The escape hatches of <c>Generated/SelectionBindings.g.cs</c>: the members
/// that tools/Starling.IdlGen cannot bind to a typed member of an
/// implementation. Each one is listed in
/// <c>tools/Starling.IdlGen/Data/interface-bindings/selection.json</c>.
/// </summary>
internal static partial class SelectionBindings
{
    // Selection API §5: only a document with a browsing context has a selection.
    // The realm holds that association, not the Document.
    private static partial JsValue DocumentGetSelection(JsRealm realm, Document self, JsObject wrapper) =>
        ReferenceEquals(WindowBinding.AssociatedDocument(realm), self)
            ? IdlInterfaces.Wrap(realm, self.Selection)
            : JsValue.Null;

    // Window has no implementation type. The realm holds its associated Document.
    private static partial JsValue WindowGetSelection(JsRealm realm) =>
        IdlInterfaces.Wrap(realm, WindowBinding.AssociatedDocument(realm).Selection);

    // [Selection API] the stringifier gives the selection's rendered text, as Chrome and Firefox do, which only
    // the realm's layout host can compute.
    private static partial JsValue SelectionToString(JsRealm realm, DomSelection self, JsObject wrapper) =>
        JsValue.String(self.SelectedControl is { } control ? HtmlFormControls.SelectedText(control) : self.Range is { } range
            ? Starling.Js.Hosting.RenderedText.Get(ReferenceEquals(WindowBinding.AssociatedDocument(realm), self.Document) ? WindowBinding.LayoutHostForRealm(realm) : null, range)
            : string.Empty);

    // Line moves need caret geometry, which only the realm's layout host has. Reading it lays
    // out the page, so other granularities skip it.
    private static partial JsValue SelectionModify(JsRealm realm, DomSelection self, JsObject wrapper, string? alter, string? direction, string? granularity)
    {
        var needsLayout = string.Equals(granularity, "line", StringComparison.OrdinalIgnoreCase)
            || string.Equals(granularity, "lineboundary", StringComparison.OrdinalIgnoreCase);
        var layout = needsLayout && ReferenceEquals(WindowBinding.AssociatedDocument(realm), self.Document)
            ? WindowBinding.LayoutHostForRealm(realm)?.CaretLayout
            : null;
        self.Modify(alter, direction, granularity, FocusIsRightToLeft(realm, self, direction), layout);
        return JsValue.Undefined;
    }

    // [Selection API] modify() steps 7 and 8 read the resolved text direction at the focus. Starling reads it
    // from the nearest strong character when the focus is in text, and otherwise from the computed direction
    // of the element that holds the focus. Only left and right read it.
    private static bool FocusIsRightToLeft(JsRealm realm, DomSelection self, string? direction)
    {
        if (!string.Equals(direction, "left", StringComparison.OrdinalIgnoreCase) && !string.Equals(direction, "right", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (self.FocusNode is Text text && Starling.Common.Text.BidiStrong.IsRightToLeftAt(text.Data, self.FocusOffset) is { } rightToLeft)
        {
            return rightToLeft;
        }

        var element = self.FocusNode as Element ?? self.FocusNode?.ParentElement;
        return element is not null && ReferenceEquals(WindowBinding.AssociatedDocument(realm), self.Document)
            && WindowBinding.LayoutHostForRealm(realm) is { } host
            && host.GetComputedProperty(element, "direction") == "rtl";
    }

    private static partial JsValue SelectionGetComposedRanges(JsRealm realm, DomSelection self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "GetComposedRangesOptions");
        var value = IdlMarshal.DictionaryMember(realm, options, "shadowRoots");
        var roots = value.IsUndefined ? null : IdlMarshal.ToSequence(realm, value,
            item => IdlMarshal.ToInterface<ShadowRoot>(realm, item, "ShadowRoot"));
        return self.GetComposedRange(roots) is { } range
            ? NodeBindings.MakeArray(realm, [IdlInterfaces.Wrap(realm, range)])
            : NodeBindings.MakeArray(realm, []);
    }
}
