// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Dom.Events;
using Starling.Js.Runtime;
using Value = Starling.Js.Hosting.SerializedValue;

namespace Starling.Bindings;

/// <summary>Host event behind a <c>MessageEvent</c> wrapper.</summary>
internal sealed class MessageEventHost(string type, EventInit init, JsObject ports) : Event(type, init)
{
    public JsValue Data { get; set; } = JsValue.Null;
    public string Origin { get; set; } = "";
    public string LastEventId { get; set; } = "";
    public JsValue Source { get; set; } = JsValue.Null;

    /// <summary>The frozen array that <c>ports</c> returns on every read.</summary>
    public JsObject Ports { get; set; } = ports;
}

/// <summary>A message after StructuredSerializeWithTransfer: no references
/// into any realm, so any thread may carry it. <see cref="Ports"/> are the
/// transferred ports, which no realm owns until the message arrives.</summary>
internal sealed record SerializedMessage(Value Data, MessagePortHost[] Ports,
    StreamTransfer[]? StreamTransfers = null, StreamSignal Signal = StreamSignal.None);

/// <summary>One end of a message channel (HTML §9.4.3). The two ends can live
/// in realms on different threads, so every field is read and written under
/// <see cref="MessagingBinding.PortLock"/>.</summary>
internal sealed class MessagePortHost : EventTarget
{
    public MessagePortHost? Entangled { get; set; }

    /// <summary>The realm whose script holds this port, or null while the
    /// port travels in a message.</summary>
    public JsRealm? Owner { get; set; }

    /// <summary>True once the port message queue is enabled by <c>start()</c>
    /// or by setting <c>onmessage</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>True after <c>close()</c> or after the port was transferred.</summary>
    public bool Closed { get; set; }

    public Queue<SerializedMessage> Pending { get; } = new();

    /// <summary>Set only on private stream ports. No script wrapper is created.</summary>
    public Action<SerializedMessage>? StreamReceiver { get; set; }
}

/// <summary>
/// HTML §9.4 messaging: <c>MessageEvent</c>, <c>MessageChannel</c>,
/// <c>MessagePort</c> and <c>window.postMessage</c>. Messages are structured
/// clones delivered as tasks on a per-realm queue that the realm's event loop
/// pumps. A port can be transferred to a worker, whose realm runs on another
/// thread.
/// </summary>
internal static class MessagingBinding
{
    private sealed class RealmState(JsObject messageEventPrototype, JsObject portPrototype)
    {
        public JsObject MessageEventPrototype { get; } = messageEventPrototype;
        public JsObject PortPrototype { get; } = portPrototype;

        /// <summary>The task queue, or null when no event loop pumps this realm.</summary>
        public Queue<Action>? Tasks { get; set; }
    }

    /// <summary>Guards the state of every <see cref="MessagePortHost"/>.</summary>
    internal static readonly Lock PortLock = new();

    private static readonly ConditionalWeakTable<JsRealm, RealmState> States = [];
    private static readonly ConditionalWeakTable<JsObject, JsObject[]> ChannelPorts = [];

    /// <summary>Define <c>MessageEvent</c> and the <c>MessagePort</c> interface.</summary>
    public static void InstallMessageEvent(JsRealm realm, JsObject eventPrototype)
    {
        var proto = new JsObject(eventPrototype);
        ErrorReporting.Getter<MessageEventHost>(realm, proto, "MessageEvent", "data", e => e.Data);
        ErrorReporting.Getter<MessageEventHost>(realm, proto, "MessageEvent", "origin", e => JsValue.String(e.Origin));
        ErrorReporting.Getter<MessageEventHost>(realm, proto, "MessageEvent", "lastEventId", e => JsValue.String(e.LastEventId));
        ErrorReporting.Getter<MessageEventHost>(realm, proto, "MessageEvent", "source", e => e.Source);
        ErrorReporting.Getter<MessageEventHost>(realm, proto, "MessageEvent", "ports", e => JsValue.Object(e.Ports));
        EventTargetBinding.DefineSubtypeCtor(realm, proto, "MessageEvent", (type, init) =>
        {
            var source = ToSource(realm, Member(init, "source"));
            var ports = Member(init, "ports");
            return new MessageEventHost(type, EventTargetBinding.ReadInit(init), FrozenArray(realm, ports.IsUndefined ? [] : ToPorts(realm, ports)))
            {
                Data = Member(init, "data") is { IsUndefined: false } data ? data : JsValue.Null,
                Origin = ErrorReporting.InitString(init, "origin"),
                LastEventId = ErrorReporting.InitString(init, "lastEventId"),
                Source = source,
            };
        });

        // HTML §9.2 initMessageEvent(type, bubbles, cancelable, data, origin,
        // lastEventId, source, ports): does nothing while the event is being
        // dispatched.
        EventTargetBinding.DefineMethod(realm, proto, "initMessageEvent", (thisV, args) =>
        {
            if (!EventTargetBinding.TryGetHostEvent(thisV, out var host) || host is not MessageEventHost e)
            {
                throw new JsThrow(realm.NewTypeError("Illegal invocation: receiver is not a MessageEvent"));
            }

            IdlMarshal.RequireArguments(realm, args, 1, "MessageEvent", "initMessageEvent");
            var type = IdlMarshal.ToDomString(realm, args[0]);
            var bubbles = JsValue.ToBoolean(Arg(args, 1));
            var cancelable = JsValue.ToBoolean(Arg(args, 2));
            var data = Arg(args, 3).IsUndefined ? JsValue.Null : Arg(args, 3);
            var origin = Arg(args, 4).IsUndefined ? "" : IdlMarshal.ToUsvString(realm, Arg(args, 4));
            var lastEventId = Arg(args, 5).IsUndefined ? "" : IdlMarshal.ToDomString(realm, Arg(args, 5));
            var source = ToSource(realm, Arg(args, 6));
            var ports = Arg(args, 7).IsUndefined ? [] : ToPorts(realm, Arg(args, 7));
            if (e.IsBeingDispatched)
            {
                return JsValue.Undefined;
            }

            e.InitEvent(type, bubbles, cancelable);
            e.Data = data;
            e.Origin = origin;
            e.LastEventId = lastEventId;
            e.Source = source;
            e.Ports = FrozenArray(realm, ports);
            return JsValue.Undefined;
        }, length: 1);

        var portProto = new JsObject(realm.EventTargetPrototype ?? realm.ObjectPrototype);
        EventTargetBinding.DefineMethod(realm, portProto, "postMessage", (thisV, args) =>
        {
            var self = Port(realm, thisV);
            IdlMarshal.RequireArguments(realm, args, 1, "MessagePort", "postMessage");
            var message = Serialize(realm, args[0], ReadTransfer(realm, Arg(args, 1)), self, sameAgentCluster: true);
            PostPortMessage(realm, self, message);
            return JsValue.Undefined;
        }, length: 1);
        EventTargetBinding.DefineMethod(realm, portProto, "start", (thisV, _) =>
        {
            Start(realm, Port(realm, thisV));
            return JsValue.Undefined;
        }, length: 0);
        EventTargetBinding.DefineMethod(realm, portProto, "close", (thisV, _) =>
        {
            ClosePort(Port(realm, thisV));
            return JsValue.Undefined;
        }, length: 0);

        // Setting onmessage enables the port message queue (HTML §9.4.3).
        EventTargetBinding.DefineEventHandlerAccessor(realm, portProto, "message", reflectWindow: false);
        var handler = portProto.GetOwnPropertyDescriptor("onmessage")!.Value;
        EventTargetBinding.DefineAccessor(realm, portProto, "onmessage",
            (thisV, args) => AbstractOperations.Call(realm.ActiveVm, JsValue.Object(handler.Getter!), thisV, args),
            (thisV, args) =>
            {
                AbstractOperations.Call(realm.ActiveVm, JsValue.Object(handler.Setter!), thisV, args);
                if (EventTargetBinding.ResolveHost(thisV) is MessagePortHost port)
                {
                    Start(realm, port);
                }

                return JsValue.Undefined;
            });
        EventTargetBinding.DefineEventHandlerAccessor(realm, portProto, "messageerror", reflectWindow: false);
        DefineInterface(realm, "MessagePort", portProto, new JsNativeFunction(realm, "MessagePort", 0,
            (_, _) => throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false));

        States.AddOrUpdate(realm, new RealmState(proto, portProto));
    }

    /// <summary>Give the realm a task queue and define <c>MessageChannel</c>
    /// and <c>window.postMessage</c>. The session drains the queue with
    /// <see cref="RunPendingTasks(JsRuntime)"/>.</summary>
    public static void Install(JsRuntime runtime)
    {
        if (!InstallChannel(runtime))
        {
            return;
        }

        var realm = runtime.Realm;
        var state = States.TryGetValue(realm, out var s) ? s : throw new InvalidOperationException("MessageEvent is not installed.");

        // HTML §9.4.1 window.postMessage(message, targetOrigin, transfer) and
        // window.postMessage(message, options). The caller may be script of another window.
        EventTargetBinding.DefineMethod(realm, realm.GlobalObject, "postMessage", (receiver, args) =>
        {
            var target = WindowBinding.WindowReceiver(realm, receiver, "postMessage");
            PostToWindow(JsVm.RunningRealm ?? realm, target, realm, args);
            return JsValue.Undefined;
        }, length: 1);
    }

    /// <summary>HTML §9.3.3. The incumbent window supplies the source and origin,
    /// the receiver gets the message and the operation's realm supplies errors.</summary>
    internal static void PostToWindow(JsRealm caller, JsRealm target, JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Window", "postMessage");
        var sender = WindowProxies.OriginOf(caller);
        var message = Prepare(realm, sender, args, out var required);
        if (!States.TryGetValue(target, out var state))
        {
            return;
        }

        WindowEventLoop.Post(target, () =>
        {
            // The target may navigate while the task is queued.
            if (required is null || required == WindowProxies.OriginOf(target))
            {
                DeliverToWindow(target, state, message, sender, JsValue.Object(WindowProxies.For(target, caller)));
            }
        });
    }

    private static SerializedMessage Prepare(JsRealm realm, Url.Origin sender, JsValue[] args, out Url.Origin? required)
    {
        var second = Arg(args, 1);
        string targetOrigin;
        List<JsValue> transfer;
        if (args.Length < 3 && (second.IsNullish || second.IsObject))
        {
            // Web IDL reads inherited dictionary members before targetOrigin.
            transfer = ReadTransferOptions(realm, second);
            var origin = IdlMarshal.DictionaryMember(realm, second.IsObject ? second.AsObject : null, "targetOrigin");
            targetOrigin = origin.IsUndefined ? "/" : IdlMarshal.ToUsvString(realm, origin);
        }
        else
        {
            targetOrigin = IdlMarshal.ToUsvString(realm, second);
            var list = Arg(args, 2);
            transfer = list.IsUndefined ? [] : Iterate(realm, list);
        }

        required = targetOrigin switch
        {
            "/" => sender,
            "*" => null,
            _ when Url.UrlParser.Parse(targetOrigin) is { IsOk: true } parsedTarget => Url.Origin.Of(parsedTarget.Value),
            _ => throw DomExceptionBinding.Throw(realm, "SyntaxError", $"Invalid target origin '{targetOrigin}'."),
        };
        return Serialize(realm, args[0], transfer, source: null, sameAgentCluster: true);
    }

    // "window post message steps" 8: fire messageerror when the data cannot be deserialized.
    private static void DeliverToWindow(JsRealm realm, RealmState state, SerializedMessage message, Url.Origin sender, JsValue source)
    {
        var ports = Adopt(realm, message.Ports);
        MessageEventHost ev;
        try
        {
            ev = new MessageEventHost("message", default, FrozenArray(realm, ports))
            {
                Data = StructuredClone.Deserialize(realm, message, ports),
                Origin = sender.Serialize(),
                Source = source,
            };
        }
        catch (JsThrow)
        {
            ev = new MessageEventHost("messageerror", default, FrozenArray(realm, [])) { Origin = sender.Serialize(), Source = source };
        }

        ev.IsTrusted = true;
        ErrorReporting.DispatchAtGlobal(realm, ev, state.MessageEventPrototype);
    }

    /// <summary>Give the realm a task queue and define <c>MessageChannel</c>.
    /// Returns false when <c>MessageEvent</c> is not installed.</summary>
    public static bool InstallChannel(JsRuntime runtime)
    {
        var realm = runtime.Realm;
        if (!States.TryGetValue(realm, out var state))
        {
            return false;
        }

        state.Tasks = new Queue<Action>();

        var channelProto = new JsObject(realm.ObjectPrototype);
        foreach (var (name, index) in new[] { ("port1", 0), ("port2", 1) })
        {
            EventTargetBinding.DefineAccessor(realm, channelProto, name, (thisV, _) =>
                thisV.IsObject && ChannelPorts.TryGetValue(thisV.AsObject, out var ports)
                    ? JsValue.Object(ports[index])
                    : throw new JsThrow(realm.NewTypeError($"'get {name}' called on an object that is not a valid instance of MessageChannel.")));
        }

        DefineInterface(realm, "MessageChannel", channelProto, new JsNativeFunction(realm, "MessageChannel", 0, (newTarget, _) =>
        {
            var first = new MessagePortHost { Owner = realm };
            var second = new MessagePortHost { Owner = realm, Entangled = first };
            first.Entangled = second;
            var channel = new JsObject(IdlInterfaces.NewTargetPrototype(realm, newTarget, "MessageChannel", channelProto));
            ChannelPorts.Add(channel, [NewPort(state, first), NewPort(state, second)]);
            return JsValue.Object(channel);
        }, isConstructor: true));
        return true;
    }

    /// <summary>Queue a task for the session to run, or return false when no
    /// session pumps this realm.</summary>
    public static bool TryQueueTask(JsRealm realm, Action task)
    {
        if (States.TryGetValue(realm, out var state) && state.Tasks is { } tasks)
        {
            tasks.Enqueue(task);
            return true;
        }

        return false;
    }

    /// <summary>Queue a task for <paramref name="target"/> from script running
    /// in <paramref name="from"/>. A task from another realm may come from
    /// another thread, so it goes through <see cref="WindowEventLoop.Post(JsRealm, Action)"/>.</summary>
    internal static void PostTask(JsRealm target, JsRealm? from, Action task)
    {
        if (ReferenceEquals(target, from))
        {
            QueueTask(target, task);
            return;
        }

        WindowEventLoop.Post(target, task);
    }

    /// <summary>Fire a trusted <c>MessageEvent</c> that carries no ports at
    /// <paramref name="target"/>.</summary>
    public static void DispatchMessage(JsRealm realm, EventTarget target, string type, JsValue data, string origin, string lastEventId)
    {
        if (!States.TryGetValue(realm, out var state))
        {
            return;
        }

        var ev = new MessageEventHost(type, default, FrozenArray(realm, []))
        {
            Data = data,
            Origin = origin,
            LastEventId = lastEventId,
            IsTrusted = true,
        };
        EventTargetBinding.Track(realm, new JsEventWrapper(state.MessageEventPrototype, ev));
        target.DispatchEvent(ev);
    }

    /// <summary>True when a session pumps the realm's task queue.</summary>
    public static bool HasTaskQueue(JsRealm realm) => States.TryGetValue(realm, out var state) && state.Tasks is not null;

    internal static void DispatchConnect(JsRealm realm, EventTarget target, MessagePortHost inside)
    {
        var ports = Adopt(realm, [inside]);
        var ev = new MessageEventHost("connect", default, FrozenArray(realm, ports))
        {
            Data = JsValue.String(""),
            Source = JsValue.Object(ports[0]),
            IsTrusted = true,
        };
        var state = States.TryGetValue(realm, out var installed) ? installed : throw new InvalidOperationException("MessagePort is not installed.");
        EventTargetBinding.Track(realm, new JsEventWrapper(state.MessageEventPrototype, ev));
        target.DispatchEvent(ev);
    }

    /// <summary>HTML "message port post message steps", receiving side: take
    /// the transferred ports into <paramref name="realm"/>, deserialize the
    /// data and fire <c>message</c> at <paramref name="target"/>, or
    /// <c>messageerror</c> when the data cannot be deserialized. Both events
    /// carry <paramref name="origin"/> and <paramref name="source"/>.</summary>
    internal static void DispatchSerialized(JsRealm realm, EventTarget target, SerializedMessage message, string origin, JsValue source)
    {
        if (!States.TryGetValue(realm, out var state))
        {
            return;
        }

        var ports = Adopt(realm, message.Ports);
        MessageEventHost ev;
        try
        {
            ev = new MessageEventHost("message", default, FrozenArray(realm, ports))
            {
                Data = StructuredClone.Deserialize(realm, message, ports),
                Origin = origin,
                Source = source,
                IsTrusted = true,
            };
        }
        catch (JsThrow)
        {
            ev = new MessageEventHost("messageerror", default, FrozenArray(realm, [])) { Origin = origin, Source = source, IsTrusted = true };
        }

        EventTargetBinding.Track(realm, new JsEventWrapper(state.MessageEventPrototype, ev));
        ErrorReporting.RunWithVm(realm, () => target.DispatchEvent(ev));
    }

    public static bool HasPendingTasks(JsRealm realm) =>
        States.TryGetValue(realm, out var state) && state.Tasks is { Count: > 0 };

    /// <summary>Runs the window's tasks, each followed by a microtask checkpoint, including the tasks they queue, until
    /// none is left or the <see cref="System.Diagnostics.Stopwatch"/> timestamp <paramref name="deadline"/> has passed.
    /// When <paramref name="atLeastOne"/> is true the first task runs whatever the deadline. Returns true when a task
    /// ran.</summary>
    public static bool RunPendingTasks(JsRuntime runtime, long deadline, bool atLeastOne)
    {
        if (!States.TryGetValue(runtime.Realm, out var state) || state.Tasks is not { } tasks)
        {
            return false;
        }

        var ran = false;
        while ((!ran && atLeastOne) || System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
        {
            if (!tasks.TryDequeue(out var task))
            {
                break;
            }

            runtime.WithActiveVm(task);
            ran = true;
        }

        return ran;
    }

    /// <summary>Run the tasks queued before this call, each followed by a
    /// microtask checkpoint. Tasks they queue run on the next call.</summary>
    public static void RunPendingTasks(JsRuntime runtime)
    {
        if (!States.TryGetValue(runtime.Realm, out var state) || state.Tasks is not { } tasks)
        {
            return;
        }

        for (var count = tasks.Count; count > 0 && tasks.TryDequeue(out var task); count--)
        {
            runtime.WithActiveVm(task);
        }
    }

    /// <summary>Web IDL overload resolution for <c>postMessage(message,
    /// transfer)</c> and <c>postMessage(message, options)</c>: an object with
    /// <c>@@iterator</c> is the transfer sequence, anything else is a
    /// <c>StructuredSerializeOptions</c> dictionary.</summary>
    internal static List<JsValue> ReadTransfer(JsRealm realm, JsValue second)
    {
        if (second.IsObject)
        {
            var method = AbstractOperations.GetMethod(realm.ActiveVm, second, Js.Intrinsics.SymbolCtor.Iterator);
            if (!method.IsNullish)
            {
                // Web IDL overload resolution passes the method it already
                // read to the sequence conversion, including for accessors.
                var vm = realm.ActiveVm;
                var iterator = AbstractOperations.Call(vm, method, second, []);
                if (!iterator.IsObject)
                {
                    throw new JsThrow(realm.NewTypeError("The transfer iterator must return an object."));
                }
                return ReadObjects(realm, new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false));
            }
        }

        return ReadTransferOptions(realm, second);
    }

    internal static List<JsValue> ReadTransferOptions(JsRealm realm, JsValue value)
    {
        var options = IdlMarshal.ToDictionary(realm, value, "StructuredSerializeOptions");
        var transfer = IdlMarshal.DictionaryMember(realm, options, "transfer");
        return transfer.IsUndefined ? [] : Iterate(realm, transfer);
    }

    /// <summary>HTML StructuredSerializeWithTransfer for a transfer list of
    /// <c>ArrayBuffer</c>, <c>ImageBitmap</c>, <c>OffscreenCanvas</c>, <c>MessagePort</c> and
    /// streams and <c>MediaSourceHandle</c> objects. Transferred buffers and bitmaps are
    /// detached. Each transferred port is replaced by a new port that takes
    /// over its entanglement and queued messages. A <c>MediaSourceHandle</c> transfers only when
    /// <paramref name="sameAgentCluster"/> is true; otherwise its receiving realm checks the agent cluster.</summary>
    internal static SerializedMessage Serialize(JsRealm realm, JsValue message, List<JsValue> transfer, MessagePortHost? source, bool sameAgentCluster)
    {
        var memory = new Dictionary<JsObject, Value>(ReferenceEqualityComparer.Instance);
        var buffers = new List<(JsArrayBuffer Source, Value.Buffer Holder)>();
        var hosts = new List<MessagePortHost>();
        var handles = new List<Dom.Media.MediaSourceHandle>();
        List<object>? streams = null;
        List<(Html.Canvas.ImageBitmap Source, Value.ImageBitmap Holder)>? bitmaps = null;
        List<(Html.Canvas.OffscreenCanvas Source, Value.TransferredCanvas Holder)>? canvases = null;
        foreach (var item in transfer)
        {
            if (!item.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Value in the transfer list is not an object."));
            }

            var obj = item.AsObject;
            if (memory.ContainsKey(obj))
            {
                throw DomExceptionBinding.Throw(realm, "DataCloneError", "The transfer list contains a value twice.");
            }

            if (obj is JsArrayBuffer { IsShared: true })
            {
                throw DomExceptionBinding.Throw(realm, "DataCloneError", "A SharedArrayBuffer cannot be transferred.");
            }

            if (obj is JsArrayBuffer { IsImmutable: false } buffer)
            {
                if (buffer.IsDetached)
                {
                    throw DomExceptionBinding.Throw(realm, "DataCloneError", "An ArrayBuffer is detached and could not be cloned.");
                }

                var holder = Value.Buffer.PendingTransfer(buffer.ByteLength, buffer.MaxByteLength);
                memory.Add(obj, holder);
                buffers.Add((buffer, holder));
            }
            else if (obj is IdlInterfaces.PlatformObject { Implementation: ReadableStream or WritableStream or TransformStream } platform)
            {
                memory.Add(obj, new Value.TransferredStream(streams?.Count ?? 0));
                (streams ??= []).Add(platform.Implementation);
            }
            else if (IdlInterfaces.Unwrap<Html.Canvas.ImageBitmap>(item) is { } bitmap)
            {
                var holder = new Value.ImageBitmap();
                memory.Add(obj, holder);
                (bitmaps ??= []).Add((bitmap, holder));
            }
            else if (IdlInterfaces.Unwrap<Html.Canvas.OffscreenCanvas>(item) is { } canvas)
            {
                var holder = new Value.TransferredCanvas(AgentClusters.Of(realm));
                memory.Add(obj, holder);
                (canvases ??= []).Add((canvas, holder));
            }
            else if (EventTargetBinding.ResolveHost(item) is MessagePortHost port)
            {
                bool closed;
                lock (PortLock)
                {
                    closed = port.Closed;
                }

                if (ReferenceEquals(port, source) || closed)
                {
                    throw DomExceptionBinding.Throw(realm, "DataCloneError", "The MessagePort cannot be transferred.");
                }

                memory.Add(obj, new Value.TransferredPort(hosts.Count));
                hosts.Add(port);
            }
            else if (IdlInterfaces.Unwrap<Dom.Media.MediaSourceHandle>(item) is { } handle)
            {
                // Media Source Extensions §4.1 transfer steps.
                if (!handle.CanTransfer)
                {
                    throw DomExceptionBinding.Throw(realm, "DataCloneError", "The MediaSourceHandle was transferred or assigned as srcObject.");
                }

                if (!sameAgentCluster)
                {
                    throw DomExceptionBinding.Throw(realm, "DataCloneError", "A MediaSourceHandle cannot leave its agent cluster.");
                }

                memory.Add(obj, new Value.TransferredMediaSourceHandle(handle.ForReceiver(), AgentClusters.Of(realm)));
                handles.Add(handle);
            }
            else
            {
                throw DomExceptionBinding.Throw(realm, "DataCloneError", "The object cannot be transferred.");
            }
        }

        var data = StructuredClone.Serialize(realm, message, memory);
        foreach (var (buffer, holder) in buffers)
        {
            if (buffer.IsDetached)
            {
                throw DomExceptionBinding.Throw(realm, "DataCloneError", "An ArrayBuffer was detached during serialization.");
            }
            holder.CompleteTransfer(buffer.GetSpan().ToArray());
        }

        if (canvases is not null)
        {
            foreach (var (canvas, holder) in canvases)
            {
                IdlInterfaces.Run(realm, canvas.ValidateTransfer);
                holder.Width = canvas.Width;
                holder.Height = canvas.Height;
                holder.Language = canvas.InheritedLanguage;
                holder.RightToLeft = canvas.InheritedRightToLeft;
                holder.Placeholder = canvas.Placeholder;
            }
        }

        if (bitmaps is not null)
        {
            // A getter in the graph can close a listed bitmap. Validate the
            // final state before detaching anything owned by the sender.
            foreach (var (sourceBitmap, holder) in bitmaps)
            {
                holder.Pixels = CanvasBindings.CopyBitmap(realm, sourceBitmap);
            }
        }

        var streamTransfers = streams is null ? null : StreamTransfer.TransferAll(realm, streams);
        if (bitmaps is not null)
        {
            foreach (var (sourceBitmap, _) in bitmaps)
            {
                sourceBitmap.Close();
            }
        }

        if (canvases is not null)
        {
            foreach (var (canvas, _) in canvases)
            {
                canvas.Detach();
            }
        }

        foreach (var (buffer, _) in buffers)
        {
            buffer.Detach();
        }

        foreach (var handle in handles)
        {
            handle.MarkDetached();
        }

        var moved = new MessagePortHost[hosts.Count];
        lock (PortLock)
        {
            for (var i = 0; i < hosts.Count; i++)
            {
                var old = hosts[i];
                var next = new MessagePortHost { Entangled = old.Entangled };
                if (old.Entangled is { } peer)
                {
                    peer.Entangled = next;
                }

                while (old.Pending.TryDequeue(out var pending))
                {
                    next.Pending.Enqueue(pending);
                }

                old.Entangled = null;
                old.Closed = true;
                moved[i] = next;
            }
        }

        return new SerializedMessage(data, moved, streamTransfers);
    }

    /// <summary>Make <paramref name="realm"/> the owner of ports that arrived
    /// in a message and return their wrappers.</summary>
    internal static JsObject[] Adopt(JsRealm realm, MessagePortHost[] hosts)
    {
        if (hosts.Length == 0)
        {
            return [];
        }

        var state = States.TryGetValue(realm, out var s) ? s : throw new InvalidOperationException("MessagePort is not installed.");
        lock (PortLock)
        {
            foreach (var host in hosts)
            {
                host.Owner = realm;
            }
        }

        return Array.ConvertAll(hosts, host => NewPort(state, host));
    }

    internal static List<JsValue> Iterate(JsRealm realm, JsValue iterable)
    {
        if (!iterable.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Expected a sequence of objects."));
        }

        return ReadObjects(realm, AbstractOperations.GetIterator(realm, realm.ActiveVm, iterable));
    }

    private static List<JsValue> ReadObjects(JsRealm realm, IteratorRecord iterator)
    {
        var items = new List<JsValue>();
        var vm = realm.ActiveVm;
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            var value = AbstractOperations.IteratorValue(vm, step);
            if (!value.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Expected an object in the sequence."));
            }
            items.Add(value);
        }

        return items;
    }

    private static void QueueTask(JsRealm realm, Action task)
    {
        if (!TryQueueTask(realm, task))
        {
            ErrorReporting.RunWithVm(realm, task);
        }
    }

    internal static void PostPortMessage(JsRealm realm, MessagePortHost source, SerializedMessage message)
    {
        MessagePortHost? target;
        JsRealm? owner;
        lock (PortLock)
        {
            target = source.Entangled;
            if (target is null)
            {
                return;
            }

            target.Pending.Enqueue(message);
            owner = target.Enabled ? target.Owner : null;
        }

        if (owner is not null)
        {
            PostTask(owner, realm, () => Deliver(owner, target));
        }
    }

    internal static void ClosePort(MessagePortHost port)
    {
        lock (PortLock)
        {
            port.Closed = true;
            port.StreamReceiver = null;
            if (port.Entangled is { } other)
            {
                other.Entangled = null;
                port.Entangled = null;
            }
        }
    }

    internal static void StartStreamPort(JsRealm realm, MessagePortHost port, Action<SerializedMessage> receive)
    {
        lock (PortLock)
        {
            port.Owner = realm;
            port.StreamReceiver = receive;
        }
        Start(realm, port);
    }

    private static void Start(JsRealm realm, MessagePortHost port)
    {
        int count;
        lock (PortLock)
        {
            if (port.Enabled)
            {
                return;
            }

            port.Enabled = true;
            count = port.Pending.Count;
        }

        for (var i = 0; i < count; i++)
        {
            QueueTask(realm, () => Deliver(realm, port));
        }
    }

    private static void Deliver(JsRealm realm, MessagePortHost port)
    {
        SerializedMessage? message;
        Action<SerializedMessage>? receive;
        lock (PortLock)
        {
            if (port.Closed || !port.Enabled || !ReferenceEquals(port.Owner, realm) || !port.Pending.TryDequeue(out message))
            {
                return;
            }

            receive = port.StreamReceiver;
        }

        if (receive is not null)
        {
            receive(message);
            return;
        }

        DispatchSerialized(realm, port, message, "", JsValue.Null);
    }

    private static JsValue ToSource(JsRealm realm, JsValue source)
    {
        if (!source.IsUndefined && !source.IsNull && !(source.IsObject && ReferenceEquals(source.AsObject, realm.GlobalObject))
            && EventTargetBinding.ResolveHost(source) is not MessagePortHost)
        {
            throw new JsThrow(realm.NewTypeError("MessageEvent: 'source' is not a Window or MessagePort"));
        }

        return source.IsUndefined ? JsValue.Null : source;
    }

    private static JsObject[] ToPorts(JsRealm realm, JsValue ports) =>
        [.. Iterate(realm, ports).ConvertAll(port =>
            EventTargetBinding.ResolveHost(port) is MessagePortHost
                ? port.AsObject
                : throw new JsThrow(realm.NewTypeError("MessageEvent: 'ports' contains a value that is not a MessagePort")))];

    private static JsObject NewPort(RealmState state, MessagePortHost host)
    {
        var wrapper = new JsObject(state.PortPrototype);
        EventTargetBinding.BindWrapper(wrapper, host);
        return wrapper;
    }

    private static MessagePortHost Port(JsRealm realm, JsValue thisV) =>
        EventTargetBinding.ResolveHost(thisV) as MessagePortHost
            ?? throw new JsThrow(realm.NewTypeError("Illegal invocation: receiver is not a MessagePort"));

    /// <summary>The MessageEvent that <c>document.createEvent("MessageEvent")</c> returns.</summary>
    internal static Event CreateLegacyEvent(JsRealm realm) => new MessageEventHost("", default, FrozenArray(realm, []));

    /// <summary>The script object of a MessageEvent this realm created.</summary>
    internal static JsObject Wrap(JsRealm realm, Event ev) =>
        EventTargetBinding.Track(realm, new JsEventWrapper(
            States.TryGetValue(realm, out var state) ? state.MessageEventPrototype : throw new InvalidOperationException("MessageEvent is not installed."), ev));

    private static JsArray FrozenArray(JsRealm realm, JsObject[] items)
    {
        var array = new JsArray(realm, Array.ConvertAll(items, JsValue.Object));
        foreach (var key in new List<JsPropertyKey>(array.OwnPropertyKeys))
        {
            var d = array.GetOwnPropertyDescriptor(key)!.Value;
            array.DefineOwnProperty(key, PropertyDescriptor.Data(d.Value, writable: false, enumerable: d.Enumerable, configurable: false));
        }

        array.PreventExtensions();
        return array;
    }

    private static void DefineInterface(JsRealm realm, string name, JsObject proto, JsNativeFunction ctor)
    {
        ctor.DefineOwnProperty("prototype", PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor", PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(proto, name);
        realm.GlobalObject.DefineOwnProperty(name, PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static JsValue Arg(JsValue[] args, int index) => args.Length > index ? args[index] : JsValue.Undefined;

    private static JsValue Member(JsValue dictionary, string key) =>
        dictionary.IsObject ? dictionary.AsObject.Get(key) : JsValue.Undefined;
}
