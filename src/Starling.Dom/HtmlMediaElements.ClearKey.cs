// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Dom.Media;

namespace Starling.Dom;

internal sealed class MediaEncryptedEvent(string type, EventInit init, string initDataType, byte[]? initData) : Event(type, init)
{
    public string InitDataType { get; } = initDataType;
    public byte[]? InitData { get; } = initData;
}

internal sealed class ClearKeyStore
{
    internal Element? Attached { get; private set; }
    internal List<Dictionary<string, byte[]>> Sessions { get; } = [];

    private static readonly ConditionalWeakTable<Element, ClearKeyStore> Stores = [];

    internal static ClearKeyStore? Get(Element element) => Stores.TryGetValue(element, out var store) ? store : null;

    internal static void Set(Element element, ClearKeyStore? keys)
    {
        if (keys?.Attached is { } owner && owner != element)
        {
            throw DomException.Create("QuotaExceededError", "MediaKeys already attached to another element.");
        }

        if (Get(element) is { } previous)
        {
            previous.Attached = null;
            Stores.Remove(element);
        }

        if (keys is not null)
        {
            keys.Attached = element;
            Stores.Add(element, keys);
            keys.NotifyAvailable();
        }
    }

    internal void NotifyAvailable()
    {
        if (Attached is { } element)
        {
            HtmlMediaElements.ClearKeyLoad.KeysAvailable(element);
        }
    }
}

public static partial class HtmlMediaElements
{
    /// <summary>One per fetch. The page thread alone reads the element and session keys.</summary>
    internal sealed class ClearKeyLoad(MediaFetch fetch, Action signal)
    {
        private static readonly ConditionalWeakTable<Element, WeakReference<ClearKeyLoad>> Waiters = [];
        private readonly TaskCompletionSource<Dictionary<string, byte[]>> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile CencFile? _pending;
        private bool _announced;
        private bool _retry;

        internal bool HasQueued => _pending is not null && (!_announced || _retry) && !_ready.Task.IsCompleted;
        internal bool Waiting => _announced && !_ready.Task.IsCompleted;

        internal static void KeysAvailable(Element element)
        {
            if (Waiters.TryGetValue(element, out var waiter) && waiter.TryGetTarget(out var load) && load.Waiting)
            {
                load._retry = true;
                HostOf(element)?.Signal?.Invoke();
            }
        }

        /// <summary>Fetch thread. Returns the original bytes for clear media and null for unsupported protection.</summary>
        internal async Task<byte[]?> PrepareAsync(byte[] bytes, bool corsSameOrigin, CancellationToken ct)
        {
            try
            {
                if (CencFile.Read(bytes, corsSameOrigin) is not { } file)
                {
                    return bytes;
                }

                _pending = file;
                signal();
                var keys = await _ready.Task.WaitAsync(ct).ConfigureAwait(false);
                return file.Decrypt(keys, ct);
            }
            catch (InvalidDataException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        /// <summary>Call on every page-thread drain, including while waiting for a key.</summary>
        internal bool Pump()
        {
            if (_pending is not { } file || _ready.Task.IsCompleted)
            {
                return false;
            }

            var element = fetch.Element;
            if (!States.TryGetValue(element, out var state) || state.Generation != fetch.Generation)
            {
                return _ready.TrySetCanceled();
            }

            if (!HasQueued)
            {
                return false;
            }

            _retry = false;
            var first = !_announced;
            if (first)
            {
                _announced = true;
                Waiters.AddOrUpdate(element, new WeakReference<ClearKeyLoad>(this));
                state.DelaysLoad = false;
                element.DispatchEvent(new MediaEncryptedEvent("encrypted", default, file.InitData is null ? "" : "cenc", file.InitData) { IsTrusted = true });
                if (state.Generation != fetch.Generation)
                {
                    return _ready.TrySetCanceled();
                }
            }

            var store = ClearKeyStore.Get(element);
            var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (store is not null)
            {
                foreach (var session in store.Sessions)
                {
                    foreach (var keyId in file.KeyIds)
                    {
                        if (session.TryGetValue(keyId, out var key))
                        {
                            keys[keyId] = key;
                        }
                    }
                }
            }

            if (keys.Count == file.KeyIds.Count)
            {
                return _ready.TrySetResult(keys);
            }

            if (first)
            {
                element.DispatchEvent(new Event("waitingforkey") { IsTrusted = true });
            }

            return first;
        }
    }
}
