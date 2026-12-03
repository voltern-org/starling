// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Test262.Tests;

/// <summary>The <c>$262.agent</c> host API (test262 INTERPRETING.md) for one
/// scenario. Each agent runs its script on its own thread in its own
/// <see cref="JsRuntime"/>, which may block in <c>Atomics.wait</c>.
/// Disposing stops every agent.</summary>
internal sealed class Test262Agents : IDisposable
{
    private static readonly long Origin = Stopwatch.GetTimestamp();

    private readonly CancellationTokenSource _stop;

    private readonly List<Agent> _agents = [];

    private readonly ConcurrentQueue<string> _reports = new();

    private readonly ConditionalWeakTable<JsRuntime, TimeoutJobs> _timeouts = new();

    public Test262Agents(CancellationToken abort)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(abort);
    }

    private sealed record Broadcast(JsArrayBuffer Buffer, double Id, CountdownEvent Received);

    /// <summary>Timeout jobs of one runtime. A due job joins the runtime's job
    /// queue, so a script that keeps draining jobs runs it too.</summary>
    private sealed class TimeoutJobs
    {
        private int _pending;

        // A timer that nothing references can be collected before it fires.
        private readonly ConcurrentDictionary<Timer, bool> _timers = new();

        public AutoResetEvent Due { get; } = new(false);

        public bool Pending => Volatile.Read(ref _pending) > 0;

        public void Enqueue(JsRuntime runtime, Action job, TimeSpan delay)
        {
            Interlocked.Increment(ref _pending);
            Timer? timer = null;
            timer = new Timer(_ =>
            {
                runtime.Realm.Microtasks.Enqueue(() =>
                {
                    Interlocked.Decrement(ref _pending);
                    job();
                });
                Due.Set();
                _timers.TryRemove(timer!, out var _);
                timer!.Dispose();
            });
            _timers.TryAdd(timer, true);
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        // Due stays undisposed: a callback already running may still set it.
        public void CancelTimers()
        {
            foreach (var timer in _timers.Keys)
            {
                timer.Dispose();
            }

            _timers.Clear();
        }
    }

    private sealed class Agent
    {
        public BlockingCollection<Broadcast> Inbox { get; } = [];

        public required Thread Thread { get; init; }
    }

    /// <summary>Adds <c>agent</c> to the <c>$262</c> object of the main agent's runtime.</summary>
    public void Install(JsRuntime runtime)
    {
        AttachTimeouts(runtime);
        var realm = runtime.Realm;
        var api = realm.NewOrdinaryObject();
        Define(realm, api, "start", (_, args) =>
        {
            Start(AbstractOperations.ToStringJs(realm.ActiveVm, Arg(args, 0)));
            return JsValue.Undefined;
        });
        Define(realm, api, "broadcast", (_, args) =>
        {
            if (!Arg(args, 0).IsObject || Arg(args, 0).AsObject is not JsArrayBuffer { IsShared: true } buffer)
            {
                throw new JsThrow(realm.NewTypeError("$262.agent.broadcast requires a SharedArrayBuffer"));
            }

            SendBroadcast(buffer, Arg(args, 1).IsUndefined ? 0 : AbstractOperations.ToNumber(realm, Arg(args, 1)));
            return JsValue.Undefined;
        });
        Define(realm, api, "getReport", (_, _) => _reports.TryDequeue(out var report) ? JsValue.String(report) : JsValue.Null);
        DefineClock(realm, api);
        runtime.GetGlobal("$262").AsObject.Set("agent", JsValue.Object(api));
    }

    /// <summary>Runs the runtime's timeout jobs as they fall due, until none is
    /// pending, <paramref name="done"/> returns true, or the scenario stops.</summary>
    public void DrainTimeouts(JsRuntime runtime, Func<bool> done)
    {
        if (!_timeouts.TryGetValue(runtime, out var jobs))
        {
            return;
        }

        while (jobs.Pending && !done() && !_stop.IsCancellationRequested)
        {
            jobs.Due.WaitOne(20);
            runtime.WithActiveVm(() => { });
        }
    }

    private void AttachTimeouts(JsRuntime runtime)
    {
        var jobs = _timeouts.GetValue(runtime, _ => new TimeoutJobs());
        runtime.EnqueueTimeoutJob = (job, delay) => jobs.Enqueue(runtime, job, delay);
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var agent in _agents)
        {
            agent.Thread.Join(1_000);
        }

        foreach (var (_, jobs) in _timeouts)
        {
            jobs.CancelTimers();
        }

        _stop.Dispose();
    }

    private void Start(string source)
    {
        Agent? agent = null;
        var thread = new Thread(() => Run(agent!, source), maxStackSize: 16 * 1024 * 1024) { IsBackground = true };
        agent = new Agent { Thread = thread };
        _agents.Add(agent);
        thread.Start();
    }

    /// <summary>Blocks until every agent has taken the buffer, as the
    /// specification of <c>broadcast</c> requires.</summary>
    private void SendBroadcast(JsArrayBuffer buffer, double id)
    {
        var received = new CountdownEvent(_agents.Count);
        foreach (var agent in _agents)
        {
            agent.Inbox.Add(new Broadcast(buffer, id, received));
        }

        received.Wait(_stop.Token);
    }

    private void Run(Agent agent, string source)
    {
        var runtime = new JsRuntime { AbortToken = _stop.Token, CanBlock = true };
        AttachTimeouts(runtime);
        runtime.RegisterGlobal("print", _ => JsValue.Undefined);
        var realm = runtime.Realm;
        var vm = new JsVm(runtime);
        var callback = JsValue.Undefined;
        var leaving = false;

        var api = realm.NewOrdinaryObject();
        Define(realm, api, "receiveBroadcast", (_, args) =>
        {
            callback = Arg(args, 0);
            return JsValue.Undefined;
        });
        Define(realm, api, "report", (_, args) =>
        {
            _reports.Enqueue(AbstractOperations.ToStringJs(realm.ActiveVm, Arg(args, 0)));
            return JsValue.Undefined;
        });
        Define(realm, api, "leaving", (_, _) =>
        {
            leaving = true;
            return JsValue.Undefined;
        });
        DefineClock(realm, api);
        var host = realm.NewOrdinaryObject();
        host.Set("agent", JsValue.Object(api));
        realm.GlobalObject.Set("$262", JsValue.Object(host));

        try
        {
            vm.Run(JsCompiler.Compile(new JsParser(source).ParseProgram(), "<agent>"));
            var jobs = _timeouts.GetValue(runtime, _ => new TimeoutJobs());
            while (!leaving && !_stop.IsCancellationRequested)
            {
                if (agent.Inbox.TryTake(out var message, 20, _stop.Token))
                {
                    var buffer = SharedArrayBufferCtor.CreateSharing(realm, message.Buffer);
                    message.Received.Signal();
                    runtime.WithActiveVm(() =>
                        AbstractOperations.Call(vm, callback, JsValue.Undefined, [JsValue.Object(buffer), JsValue.Number(message.Id)]));
                }
                else if (callback.IsUndefined && !jobs.Pending)
                {
                    break;
                }

                runtime.WithActiveVm(() => { });
            }
        }
        catch (Exception ex)
        {
            // An exception must not escape a thread, which would end the test
            // process. The main agent reads the failure as a report.
            _reports.Enqueue("agent failed: " + ex.Message);
        }
    }

    private static void DefineClock(JsRealm realm, JsObject api)
    {
        Define(realm, api, "sleep", (_, args) =>
        {
            var ms = AbstractOperations.ToNumber(realm, Arg(args, 0));
            Thread.Sleep(TimeSpan.FromMilliseconds(double.IsFinite(ms) ? Math.Max(ms, 0) : 0));
            return JsValue.Undefined;
        });
        Define(realm, api, "monotonicNow", (_, _) => JsValue.Number(Math.Floor(Stopwatch.GetElapsedTime(Origin).TotalMilliseconds)));
    }

    private static void Define(JsRealm realm, JsObject target, string name, Func<JsValue, JsValue[], JsValue> body)
        => target.Set(name, JsValue.Object(new JsNativeFunction(realm, name, 0, body, isConstructor: false)));

    private static JsValue Arg(JsValue[] args, int i) => i < args.Length ? args[i] : JsValue.Undefined;
}
