// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>The <c>fetch()</c> and XMLHttpRequest fetches a realm's script has in flight, which HTML "abort a
/// document" cancels without ending the realm.</summary>
internal static class ScriptFetchStops
{
    private static readonly ConditionalWeakTable<JsRuntime, Registry> Registries = new();

    /// <summary>Registers <paramref name="cancel"/> until the returned scope is disposed. A stop runs it on the
    /// script thread.</summary>
    public static IDisposable Register(JsRuntime runtime, Action cancel)
    {
        var registry = Registries.GetValue(runtime, static _ => new Registry());
        var entry = new Entry(registry, cancel);
        lock (registry.Lock)
        {
            registry.Entries.Add(entry);
        }

        return entry;
    }

    /// <summary>Cancels every fetch registered now. A fetch a cancel starts is not cancelled.</summary>
    public static void CancelAll(JsRuntime runtime)
    {
        if (!Registries.TryGetValue(runtime, out var registry))
        {
            return;
        }

        Entry[] entries;
        lock (registry.Lock)
        {
            entries = [.. registry.Entries];
            registry.Entries.Clear();
        }

        foreach (var entry in entries)
        {
            entry.Cancel();
        }
    }

    private sealed class Registry
    {
        public Lock Lock { get; } = new();
        public HashSet<Entry> Entries { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private sealed class Entry(Registry registry, Action cancel) : IDisposable
    {
        public void Cancel() => cancel();

        public void Dispose()
        {
            lock (registry.Lock)
            {
                registry.Entries.Remove(this);
            }
        }
    }
}
