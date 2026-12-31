// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>HTML §9.5 <c>BroadcastChannel</c>. Windows and workers that
/// share an origin and a <see cref="BroadcastChannelHub"/> reach each other.</summary>
internal static class BroadcastChannelBinding
{
    internal sealed class RealmChannels(BroadcastChannelHub hub)
    {
        public BroadcastChannelHub Hub { get; } = hub;

        /// <summary>The origin of the current document. Channels match by
        /// same-origin, so an opaque origin reaches only its own document.</summary>
        public required Url.Origin Origin { get; set; }

        /// <summary>False once the realm's document stopped being fully active.</summary>
        public bool Active { get; set; } = true;

        public JsRealm? LoopOwner { get; set; }

        public List<BroadcastChannel> Open { get; } = [];
    }

    private static readonly ConditionalWeakTable<JsRealm, RealmChannels> Realms = new();

    /// <summary>Defines <c>BroadcastChannel</c> in a window or worker realm.</summary>
    /// <param name="runtime">The global object's runtime.</param>
    /// <param name="hub">The host's hub.</param>
    /// <param name="origin">The origin of the environment.</param>
    public static void Install(JsRuntime runtime, BroadcastChannelHub hub, Url.Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var realm = runtime.Realm;
        if (Realms.TryGetValue(realm, out var existing))
        {
            existing.Origin = origin;
            existing.Active = true;
            return;
        }

        Realms.Add(realm, new RealmChannels(hub) { Origin = origin });
        BroadcastChannelBindings.Install(realm);
        IdlInterfaces.RegisterWrapper<BroadcastChannel>(realm, (prototype, implementation) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        });

        // Both handler names are also Window-reflecting body handlers, which
        // the generator leaves to code on other interfaces.
        var prototype = IdlInterfaces.ExistingPrototype(realm, "BroadcastChannel");
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "message", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "messageerror", reflectWindow: false);
    }

    /// <summary>Takes the realm's channels out of the hub when its document
    /// stops being fully active. Channels it creates later are never eligible.</summary>
    public static void Shutdown(JsRuntime runtime)
    {
        if (!Realms.TryGetValue(runtime.Realm, out var channels))
        {
            return;
        }

        channels.Active = false;
        foreach (var channel in channels.Open)
        {
            channel.Deactivate();
        }

        channels.Open.Clear();
    }

    // HTML §9.5 orders one agent's recipients by creation time. A queue
    // per frame would group tasks by window and change that order.
    internal static void SetLoopOwner(JsRealm frame, JsRealm owner) => Channels(frame).LoopOwner = owner;

    internal static RealmChannels Channels(JsRealm realm) =>
        Realms.TryGetValue(realm, out var channels) ? channels : throw new InvalidOperationException("BroadcastChannel is not installed.");

    // HTML §9.5 "message delivery": a task on the destination's event loop.
    // A realm that no session pumps runs it as a microtask.
    internal static void Deliver(JsRealm realm, WindowEventLoop? loop, StrongBox<BroadcastChannel?> box, SerializedValue message, string origin)
    {
        void Run()
        {
            if (box.Value is not { } channel)
            {
                return;
            }

            channel.DeliveryDone();
            if (channel.Closed || !channel.Eligible)
            {
                return;
            }

            var target = WebSocketBinding.Target(realm, channel);
            JsValue data;
            try
            {
                data = StructuredClone.Deserialize(realm, message);
            }
            catch (JsThrow)
            {
                MessagingBinding.DispatchMessage(realm, target, "messageerror", JsValue.Null, origin, "");
                return;
            }

            MessagingBinding.DispatchMessage(realm, target, "message", data, origin, "");
        }

        if (loop is not null)
        {
            loop.Post(Run);
        }
        else
        {
            realm.Microtasks.Enqueue(Run);
        }
    }
}

internal static partial class BroadcastChannelBindings
{
    private static partial Func<BroadcastChannel> ConstructBroadcastChannel(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "BroadcastChannel", "constructor");
        var name = IdlMarshal.ToDomString(realm, args[0]);
        return () =>
        {
            var channels = BroadcastChannelBinding.Channels(realm);
            channels.Open.RemoveAll(static c => c.Closed);
            var origin = channels.Origin;
            var box = new StrongBox<BroadcastChannel?>();
            var loop = WindowEventLoop.For(channels.LoopOwner ?? realm);
            var channel = channels.Hub.Open(origin, name, (message, from) => BroadcastChannelBinding.Deliver(realm, loop, box, message, from));
            box.Value = channel;
            if (channels.Active)
            {
                channels.Open.Add(channel);
            }
            else
            {
                channel.Deactivate();
            }

            return channel;
        };
    }

    // HTML §9.5 postMessage(): an ineligible channel returns before the closed check.
    private static partial JsValue BroadcastChannelPostMessage(JsRealm realm, BroadcastChannel self, JsObject wrapper, JsValue message)
    {
        if (!self.Eligible)
        {
            return JsValue.Undefined;
        }

        if (self.Closed)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "BroadcastChannel.postMessage: the channel is closed.");
        }

        self.PostMessage(StructuredClone.Serialize(realm, message));
        return JsValue.Undefined;
    }
}
