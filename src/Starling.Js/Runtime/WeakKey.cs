// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>A value that passed §9.13 CanBeHeldWeakly: an object, or a symbol
/// that <c>Symbol.for</c> did not create. <c>default</c> is not a valid key.</summary>
public readonly struct WeakKey
{
    private WeakKey(JsValue value, object target)
    {
        Value = value;
        Target = target;
    }

    public JsValue Value { get; }

    /// <summary>The <see cref="JsObject"/> or <see cref="JsSymbol"/> that identifies the key.</summary>
    public object Target { get; }

    /// <summary>Returns false for a primitive other than a symbol and for a
    /// symbol in <paramref name="realm"/>'s <c>Symbol.for</c> registry.</summary>
    internal static bool TryCreate(JsRealm realm, JsValue value, out WeakKey key)
    {
        if (value.IsObject)
        {
            key = new WeakKey(value, value.AsObject);
            return true;
        }

        if (value.IsSymbol && !IsRegistered(realm, value.AsSymbol))
        {
            key = new WeakKey(value, value.AsSymbol);
            return true;
        }

        key = default;
        return false;
    }

    /// <summary>Like <see cref="TryCreate"/>, but throws a TypeError naming
    /// <paramref name="what"/>.</summary>
    internal static WeakKey Require(JsRealm realm, JsValue value, string what)
    {
        if (!TryCreate(realm, value, out var key))
        {
            throw new JsThrow(realm.NewTypeError($"{what} must be an object or a non-registered symbol"));
        }

        return key;
    }

    private static bool IsRegistered(JsRealm realm, JsSymbol symbol)
        => symbol.Description is not null
            && realm.SymbolRegistry.TryGetValue(symbol.Description, out var entry)
            && ReferenceEquals(entry, symbol);
}
