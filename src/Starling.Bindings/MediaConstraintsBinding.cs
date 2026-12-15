// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Html.MediaCapture;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Media Capture and Streams constraint dictionaries and the
/// <c>OverconstrainedError</c> interface of a window realm.</summary>
internal static class MediaConstraintsBinding
{
    private const string InterfaceName = "OverconstrainedError";

    private static readonly ConditionalWeakTable<JsRealm, JsObject> ErrorPrototypes = new();

    /// <summary>§4.3.8 <c>MediaTrackConstraints</c>: Web IDL converts the
    /// inherited set members, then <c>advanced</c>. Members Starling does not
    /// support are not read.</summary>
    public static MediaTrackConstraints ToConstraints(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "MediaTrackConstraints");
        var basic = ToSet(realm, dictionary);
        var advancedValue = IdlMarshal.DictionaryMember(realm, dictionary, "advanced");
        IReadOnlyList<IReadOnlyList<MediaConstraintEntry>> advanced = advancedValue.IsUndefined
            ? []
            : IdlMarshal.ToSequence(realm, advancedValue, item => ToSet(realm, IdlMarshal.ToDictionary(realm, item, "MediaTrackConstraintSet")));
        return new MediaTrackConstraints(basic, advanced);
    }

    private static List<MediaConstraintEntry> ToSet(JsRealm realm, JsObject? dictionary)
    {
        var entries = new List<MediaConstraintEntry>();
        foreach (var name in MediaConstraintSelection.SupportedNames)
        {
            var member = IdlMarshal.DictionaryMember(realm, dictionary, name);
            if (member.IsUndefined)
            {
                continue;
            }

            entries.Add(new MediaConstraintEntry(name, MediaConstraintSelection.IsText(name)
                ? ToText(realm, member)
                : ToNumber(realm, member, MediaConstraintSelection.IsUnsignedLong(name))));
        }

        return entries;
    }

    // (unsigned long or ConstrainULongRange) and (double or ConstrainDoubleRange):
    // null and objects are the dictionary. Its inherited max and min come first.
    private static MediaConstraint ToNumber(JsRealm realm, JsValue value, bool unsignedLong)
    {
        if (!value.IsNullish && !value.IsObject)
        {
            return new BareNumberConstraint(Number(value));
        }

        var range = IdlMarshal.ToDictionary(realm, value, unsignedLong ? "ConstrainULongRange" : "ConstrainDoubleRange");
        var max = Optional(IdlMarshal.DictionaryMember(realm, range, "max"));
        var min = Optional(IdlMarshal.DictionaryMember(realm, range, "min"));
        var exact = Optional(IdlMarshal.DictionaryMember(realm, range, "exact"));
        var ideal = Optional(IdlMarshal.DictionaryMember(realm, range, "ideal"));
        return new NumberRangeConstraint(min, max, exact, ideal);

        double? Optional(JsValue member) => member.IsUndefined ? null : Number(member);

        double Number(JsValue member) => unsignedLong ? (uint)IdlMarshal.ToUnsignedLong(realm, member) : IdlMarshal.ToDouble(realm, member);
    }

    // (DOMString or sequence<DOMString> or ConstrainDOMStringParameters).
    private static MediaConstraint ToText(JsRealm realm, JsValue value)
    {
        if (value.IsNullish || (value.IsObject && !IsIterable(realm, value)))
        {
            var parameters = IdlMarshal.ToDictionary(realm, value, "ConstrainDOMStringParameters");
            var exact = IdlMarshal.DictionaryMember(realm, parameters, "exact");
            var ideal = IdlMarshal.DictionaryMember(realm, parameters, "ideal");
            return new TextParametersConstraint(
                exact.IsUndefined ? [] : Strings(realm, exact),
                ideal.IsUndefined ? [] : Strings(realm, ideal));
        }

        return new BareTextConstraint(Strings(realm, value));
    }

    // (DOMString or sequence<DOMString>).
    private static List<string> Strings(JsRealm realm, JsValue value) => IsIterable(realm, value)
        ? IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToDomString(realm, item))
        : [IdlMarshal.ToDomString(realm, value)];

    private static bool IsIterable(JsRealm realm, JsValue value) =>
        value.IsObject && !AbstractOperations.GetMethod(realm.ActiveVm, value, SymbolCtor.Iterator).IsNullish;

    /// <summary>The constraints as a new <c>MediaTrackConstraints</c> object.</summary>
    public static JsValue FromConstraints(JsRealm realm, MediaTrackConstraints constraints)
    {
        var result = FromSet(realm, constraints.Basic);
        if (constraints.Advanced.Count > 0)
        {
            var sets = new List<JsValue>(constraints.Advanced.Count);
            foreach (var set in constraints.Advanced)
            {
                sets.Add(JsValue.Object(FromSet(realm, set)));
            }

            result.Set("advanced", NodeBindings.MakeArray(realm, sets));
        }

        return JsValue.Object(result);
    }

    private static JsObject FromSet(JsRealm realm, IReadOnlyList<MediaConstraintEntry> set)
    {
        var result = new JsObject(realm.ObjectPrototype);
        foreach (var entry in set)
        {
            result.Set(entry.Name, entry.Value switch
            {
                BareNumberConstraint bare => JsValue.Number(bare.Value),
                NumberRangeConstraint range => JsValue.Object(Range(realm, range)),
                BareTextConstraint bare => Strings(realm, bare.Values),
                TextParametersConstraint parameters => JsValue.Object(Parameters(realm, parameters)),
                _ => JsValue.Undefined,
            });
        }

        return result;
    }

    private static JsObject Range(JsRealm realm, NumberRangeConstraint range)
    {
        var result = new JsObject(realm.ObjectPrototype);
        SetNumber(result, "min", range.Min);
        SetNumber(result, "max", range.Max);
        SetNumber(result, "exact", range.Exact);
        SetNumber(result, "ideal", range.Ideal);
        return result;
    }

    private static JsObject Parameters(JsRealm realm, TextParametersConstraint parameters)
    {
        var result = new JsObject(realm.ObjectPrototype);
        if (parameters.Exact.Count > 0)
        {
            result.Set("exact", Strings(realm, parameters.Exact));
        }

        if (parameters.Ideal.Count > 0)
        {
            result.Set("ideal", Strings(realm, parameters.Ideal));
        }

        return result;
    }

    private static JsValue Strings(JsRealm realm, IReadOnlyList<string> values)
    {
        if (values.Count == 1)
        {
            return JsValue.String(values[0]);
        }

        var items = new List<JsValue>(values.Count);
        foreach (var value in values)
        {
            items.Add(JsValue.String(value));
        }

        return NodeBindings.MakeArray(realm, items);
    }

    /// <summary>§4.3.8 <c>MediaTrackSettings</c>: each setting the source has.
    /// <c>aspectRatio</c> is rounded to ten decimal places.</summary>
    public static JsValue FromSettings(JsRealm realm, MediaTrackSettings settings)
    {
        var result = new JsObject(realm.ObjectPrototype);
        SetString(result, "deviceId", settings.DeviceId);
        SetString(result, "groupId", settings.GroupId);
        SetNumber(result, "width", settings.Width);
        SetNumber(result, "height", settings.Height);
        SetNumber(result, "aspectRatio", settings.AspectRatio is { } ratio ? Math.Round(ratio, 10) : null);
        SetNumber(result, "frameRate", settings.FrameRate);
        SetNumber(result, "sampleRate", settings.SampleRate);
        SetNumber(result, "sampleSize", settings.SampleSize);
        SetNumber(result, "channelCount", settings.ChannelCount);
        return JsValue.Object(result);
    }

    /// <summary>§4.3.8 <c>MediaTrackCapabilities</c> of a source with one
    /// settings dictionary: each numeric setting is a range of one value.</summary>
    public static JsValue FromCapabilities(JsRealm realm, MediaTrackSettings settings)
    {
        var result = new JsObject(realm.ObjectPrototype);
        SetString(result, "deviceId", settings.DeviceId);
        SetString(result, "groupId", settings.GroupId);
        SetRange(realm, result, "width", settings.Width);
        SetRange(realm, result, "height", settings.Height);
        SetRange(realm, result, "aspectRatio", settings.AspectRatio is { } ratio ? Math.Round(ratio, 10) : null);
        SetRange(realm, result, "frameRate", settings.FrameRate);
        SetRange(realm, result, "sampleRate", settings.SampleRate);
        SetRange(realm, result, "sampleSize", settings.SampleSize);
        SetRange(realm, result, "channelCount", settings.ChannelCount);
        return JsValue.Object(result);
    }

    private static void SetString(JsObject target, string name, string? value)
    {
        if (value is not null)
        {
            target.Set(name, JsValue.String(value));
        }
    }

    private static void SetNumber(JsObject target, string name, double? value)
    {
        if (value is { } number)
        {
            target.Set(name, JsValue.Number(number));
        }
    }

    private static void SetRange(JsRealm realm, JsObject target, string name, double? value)
    {
        if (value is { } number)
        {
            var range = new JsObject(realm.ObjectPrototype);
            range.Set("min", JsValue.Number(number));
            range.Set("max", JsValue.Number(number));
            target.Set(name, JsValue.Object(range));
        }
    }

    /// <summary>A new <c>OverconstrainedError</c> whose <c>constraint</c> is
    /// <paramref name="constraint"/>.</summary>
    public static JsValue MakeError(JsRealm realm, string constraint, string message)
    {
        Install(realm);
        ErrorPrototypes.TryGetValue(realm, out var prototype);
        return JsValue.Object(new OverconstrainedErrorObject(prototype!, constraint, message));
    }

    /// <summary>§4.3.9 the <c>OverconstrainedError</c> interface, which inherits
    /// from <c>DOMException</c>, in a window realm.</summary>
    public static void Install(JsRealm realm)
    {
        if (ErrorPrototypes.TryGetValue(realm, out _))
        {
            return;
        }

        DomExceptionBinding.Install(realm);
        var domException = AbstractOperations.Get(realm.ActiveVm, realm.GlobalObject, "DOMException").AsObject;
        var proto = new JsObject(realm.DomExceptionPrototype!);
        ErrorPrototypes.AddOrUpdate(realm, proto);
        var ctor = new JsNativeFunction(realm, InterfaceName, 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, InterfaceName);
            if (args.Length < 1)
            {
                throw new JsThrow(realm.NewTypeError("OverconstrainedError: 1 argument required."));
            }

            var constraint = IdlMarshal.ToDomString(realm, args[0]);
            var message = args.Length > 1 && !args[1].IsUndefined ? IdlMarshal.ToDomString(realm, args[1]) : "";
            return JsValue.Object(new OverconstrainedErrorObject(IdlInterfaces.NewTargetPrototype(realm, newTarget, InterfaceName, proto), constraint, message));
        }, isConstructor: true);
        ctor.SetPrototypeOf(domException);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String(InterfaceName), writable: false, enumerable: false, configurable: true));
        IdlInterfaces.Getter(realm, proto, "constraint", thisValue =>
            thisValue.IsObject && thisValue.AsObject is OverconstrainedErrorObject error
                ? JsValue.String(error.Constraint)
                : throw new JsThrow(realm.NewTypeError("OverconstrainedError.constraint: illegal invocation.")));
        realm.GlobalObject.DefineOwnProperty(InterfaceName,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private sealed class OverconstrainedErrorObject(JsObject prototype, string constraint, string message)
        : DomExceptionBinding.DomExceptionObject(prototype, InterfaceName, message)
    {
        public string Constraint { get; } = constraint;
    }
}
