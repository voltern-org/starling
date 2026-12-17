// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class MutationObservationBindings
{
    private static readonly ConditionalWeakTable<JsRealm, MutationNotifications> Notifications = new();

    internal static MutationNotifications NotificationsFor(JsRealm realm) =>
        Notifications.GetValue(realm, static r => new MutationNotifications(r.Microtasks.Enqueue));

    private static partial Func<MutationObserver> ConstructMutationObserver(JsRealm realm, MutationCallbackAdapter callback) => () =>
        NotificationsFor(realm).CreateObserver(observer =>
        {
            var records = observer.TakeRecords();
            if (records.Count != 0)
            {
                callback.InvokeAndReport(IdlInterfaces.Wrap(realm, observer), WrapRecords(realm, records), observer);
            }
        });

    private static partial JsValue MutationObserverObserve(JsRealm realm, MutationObserver self, JsValue[] args)
    {
        var target = IdlMarshal.ToInterface<Node>(realm, IdlMarshal.Argument(args, 0), "Node");
        self.Observe(target, ParseOptions(realm, IdlMarshal.Argument(args, 1)));
        return JsValue.Undefined;
    }

    private static partial JsValue MutationObserverTakeRecords(JsRealm realm, MutationObserver self, JsObject wrapper) =>
        JsValue.Object(new JsArray(realm, WrapRecords(realm, self.TakeRecords())));

    private static JsValue[] WrapRecords(JsRealm realm, IReadOnlyList<MutationRecord> records)
    {
        var batch = new JsValue[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            batch[i] = IdlInterfaces.Wrap(realm, records[i]);
        }

        return batch;
    }

    // [SameObject] NodeLists, created on first read. A record is wrapped in one realm only.
    private static readonly ConditionalWeakTable<MutationRecord, NodeLists> RecordNodeLists = new();

    private sealed record NodeLists(JsValue Added, JsValue Removed);

    private static NodeLists ListsOf(JsRealm realm, MutationRecord record) =>
        RecordNodeLists.GetValue(record, r =>
        {
            var children = r as MutationRecord.Children;
            IReadOnlyList<Node> added = children?.Added ?? [];
            IReadOnlyList<Node> removed = children?.Removed ?? [];
            return new NodeLists(NodeBindings.BuildNodeList(realm, () => added), NodeBindings.BuildNodeList(realm, () => removed));
        });

    private static partial JsValue MutationRecordType(JsRealm realm, MutationRecord self, JsObject wrapper) => JsValue.String(self switch
    {
        MutationRecord.Children => "childList",
        MutationRecord.Attribute => "attributes",
        MutationRecord.Data => "characterData",
        _ => throw new InvalidOperationException("Unknown mutation record."),
    });

    private static partial JsValue MutationRecordAddedNodes(JsRealm realm, MutationRecord self, JsObject wrapper) => ListsOf(realm, self).Added;

    private static partial JsValue MutationRecordRemovedNodes(JsRealm realm, MutationRecord self, JsObject wrapper) => ListsOf(realm, self).Removed;

    private static partial JsValue MutationRecordPreviousSibling(JsRealm realm, MutationRecord self, JsObject wrapper) =>
        IdlMarshal.Wrap(realm, (self as MutationRecord.Children)?.Previous);

    private static partial JsValue MutationRecordNextSibling(JsRealm realm, MutationRecord self, JsObject wrapper) =>
        IdlMarshal.Wrap(realm, (self as MutationRecord.Children)?.Next);

    private static partial JsValue MutationRecordAttributeName(JsRealm realm, MutationRecord self, JsObject wrapper) =>
        IdlMarshal.WrapString((self as MutationRecord.Attribute)?.Name);

    // The DOM reports attribute changes by local name only, so no record
    // carries a namespace.
    private static partial JsValue MutationRecordAttributeNamespace(JsRealm realm, MutationRecord self, JsObject wrapper) => JsValue.Null;

    private static partial JsValue MutationRecordOldValue(JsRealm realm, MutationRecord self, JsObject wrapper) => IdlMarshal.WrapString(self switch
    {
        MutationRecord.Attribute attribute => attribute.OldValue,
        MutationRecord.Data data => data.OldValue,
        _ => null,
    });

    private static MutationObserverInit ParseOptions(JsRealm realm, JsValue raw)
    {
        if (!raw.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("MutationObserver.observe: options must be an object"));
        }

        // Web IDL: a dictionary member exists unless its value is undefined. Returns null when it does not exist.
        static bool? Member(JsObject options, string name)
        {
            var value = options.Get(name);
            return value.IsUndefined ? null : JsValue.ToBoolean(value);
        }

        var o = raw.AsObject;
        var childList = JsValue.ToBoolean(o.Get("childList"));
        var attributes = Member(o, "attributes");
        var characterData = Member(o, "characterData");
        var subtree = JsValue.ToBoolean(o.Get("subtree"));
        var attributeOldValue = Member(o, "attributeOldValue");
        var characterDataOldValue = Member(o, "characterDataOldValue");

        List<string>? attributeFilter = null;
        var afRaw = o.Get("attributeFilter");
        if (!afRaw.IsUndefined)
        {
            if (!afRaw.IsObject || afRaw.AsObject is not JsArray arr)
            {
                throw new JsThrow(realm.NewTypeError("MutationObserver.observe: attributeFilter must be a sequence of strings"));
            }

            attributeFilter = new List<string>(arr.Length);
            for (var i = 0; i < arr.Length; i++)
            {
                attributeFilter.Add(JsValue.ToStringValue(arr[i]));
            }
        }

        // DOM §4.3.1 observe() steps 1 to 6.
        if ((attributeOldValue is not null || attributeFilter is not null) && attributes is null)
        {
            attributes = true;
        }

        if (characterDataOldValue is not null && characterData is null)
        {
            characterData = true;
        }

        static ObservedValue Select(bool? enabled, bool? oldValue) => enabled != true ? ObservedValue.Ignore : oldValue == true ? ObservedValue.ChangesWithOldValue : ObservedValue.Changes;
        var init = MutationObserverInit.Create(childList, Select(attributes, attributeOldValue), Select(characterData, characterDataOldValue), subtree, attributeFilter)
            ?? throw new JsThrow(realm.NewTypeError("MutationObserver.observe: options must include at least one of childList, attributes, or characterData"));

        if (attributeOldValue == true && attributes == false)
        {
            throw new JsThrow(realm.NewTypeError("MutationObserver.observe: attributeOldValue is true but attributes is false"));
        }

        if (attributeFilter is not null && attributes == false)
        {
            throw new JsThrow(realm.NewTypeError("MutationObserver.observe: attributeFilter is present but attributes is false"));
        }

        if (characterDataOldValue == true && characterData == false)
        {
            throw new JsThrow(realm.NewTypeError("MutationObserver.observe: characterDataOldValue is true but characterData is false"));
        }

        return init;
    }
}
