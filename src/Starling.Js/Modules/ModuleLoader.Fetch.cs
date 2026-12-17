// SPDX-License-Identifier: Apache-2.0
using System.Runtime.ExceptionServices;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Modules;

public sealed partial class ModuleLoader
{
    /// <summary>The host fetch of each module that is on the network, shared by
    /// every graph load that waits for it. Loop thread only.</summary>
    private readonly Dictionary<ModuleKey, PendingFetch> _inFlight = new();

    /// <summary>Fetches that finished on another thread and wait for the loop
    /// thread. Guarded by its own monitor.</summary>
    private readonly Queue<PendingFetch> _finished = new();

    /// <summary>Fetches the host finished at once, waiting to be taken up
    /// without recursion. Loop thread only.</summary>
    private readonly Queue<PendingFetch> _finishedAtOnce = new();

    private TaskCompletionSource? _fetchFinishedSignal;
    private bool _takingUpFetches;

    /// <summary>Runs on the thread that finished a host fetch, after the fetch
    /// is queued for <see cref="RunCompletedFetches"/>. A host whose loop sleeps
    /// between tasks wakes it here.</summary>
    public Action? FetchCompleted { get; set; }

    /// <summary>HTML "create a CSS module script": builds the constructed style
    /// sheet that a <c>type: "css"</c> module exports from its source text, on
    /// the loop thread. Null when the host has no CSSOM, so that type is a
    /// TypeError. The factory throws a <see cref="JsThrow"/> to fail the import.</summary>
    public Func<string, JsValue>? CssModuleFactory { get; set; }

    /// <summary>The value passed to <see cref="FetchScriptGraph"/> for the graph
    /// whose module fetch the loader is starting, while it calls the host's
    /// fetch method; null otherwise and for the graph of a dynamic import.</summary>
    public object? StartingFetchFor { get; private set; }

    private volatile int _inFlightCount;

    /// <summary>True while a module fetch is on the network. Any thread may ask.</summary>
    public bool HasFetchesInFlight => _inFlightCount > 0;

    /// <summary>True while a finished fetch waits for <see cref="RunCompletedFetches"/>.
    /// Any thread may ask.</summary>
    public bool HasCompletedFetches
    {
        get
        {
            lock (_finished)
            {
                return _finished.Count > 0;
            }
        }
    }

    /// <summary>Completes when the fetches on the network now have finished. Their
    /// modules then wait for <see cref="RunCompletedFetches"/>, and the imports
    /// they name may start more fetches. Loop thread only.</summary>
    public Task WhenFetchesSettle()
    {
        if (_inFlight.Count == 0)
        {
            return Task.CompletedTask;
        }

        var fetches = new Task[_inFlight.Count];
        var i = 0;
        foreach (var pending in _inFlight.Values)
        {
            fetches[i++] = pending.Task;
        }

        return Task.WhenAll(fetches).ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Completes once a fetch has finished that <see cref="RunCompletedFetches"/>
    /// has not taken up, at once when one is waiting. Loop thread only.</summary>
    public Task WhenFetchCompletes()
    {
        lock (_finished)
        {
            if (_finished.Count > 0)
            {
                return Task.CompletedTask;
            }

            _fetchFinishedSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _fetchFinishedSignal.Task;
        }
    }

    /// <summary>The networking task for every fetch that has finished: parse and
    /// register each module, start the fetches its imports need, and finish the
    /// graph loads that no longer wait for anything. A finished load links and
    /// evaluates its graph here. Runs on the loop thread, inside the runtime.
    /// Returns true when a fetch was taken up.</summary>
    public bool RunCompletedFetches()
    {
        var ran = false;
        while (true)
        {
            PendingFetch? next;
            lock (_finished)
            {
                if (!_finished.TryDequeue(out next))
                {
                    return ran;
                }
            }

            ran = true;
            TakeUp(next);
        }
    }

    /// <summary>HTML §8.1.4.2 "fetch a module script graph" for a script
    /// element: starts fetching the graph rooted at the registered or absolute
    /// <paramref name="url"/>. The fetches run on other threads. The graph is
    /// loaded once <see cref="RunCompletedFetches"/> has taken up every one of
    /// them, or at once when the host served every module at once.
    /// <paramref name="hostDefined"/> is <see cref="StartingFetchFor"/> while
    /// this graph's fetches start.</summary>
    public ModuleScriptGraph FetchScriptGraph(string url, object? hostDefined)
    {
        var graph = new ModuleScriptGraph();
        graph.Load = StartLoad(new ModuleKey(url, ModuleType.JavaScript), withDependencies: true, hostDefined, _ => graph.MarkLoaded());
        return graph;
    }

    /// <summary>HTML "run a module script" for a loaded graph that
    /// <see cref="ModuleScriptGraph.Fetched"/>: links and evaluates it, then
    /// performs a microtask checkpoint. Throws a module's parse failure, a link
    /// error, or an evaluation error known by the end of the checkpoint.</summary>
    /// <exception cref="InvalidOperationException">The graph has not loaded.</exception>
    public void EvaluateScriptGraph(ModuleScriptGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.IsLoaded)
        {
            throw new InvalidOperationException("The module graph has not finished loading.");
        }

        var record = Walk(graph.Load!);
        Link(record);
        EvaluateToPromise(record);
        _runtime.Realm.Microtasks.DrainAll();
        if (record.EvaluationError is { } error)
        {
            throw error;
        }
    }

    /// <summary>Starts loading <paramref name="root"/> and, with
    /// <paramref name="withDependencies"/>, every module its static imports
    /// reach. <paramref name="loaded"/> runs on the loop thread once nothing is
    /// left to fetch, at once when the host served every module at once.</summary>
    private GraphLoad StartLoad(ModuleKey root, bool withDependencies, object? hostDefined, Action<GraphLoad> loaded)
    {
        var load = new GraphLoad(root, hostDefined, loaded);
        load.Pending++;
        Request(load, root, withDependencies);
        TakeUpFinishedAtOnce();
        Release(load);
        return load;
    }

    /// <summary>Drives the loads on this thread, waiting for host fetches,
    /// until <paramref name="done"/> holds or nothing is left to fetch. For a
    /// host that pumps no event loop.</summary>
    /// <exception cref="OperationCanceledException">The runtime's abort token
    /// was cancelled. The loads in progress are abandoned and their fetches cancelled.</exception>
    private void DriveUntil(Func<bool> done)
    {
        var abortToken = _runtime.AbortToken;
        try
        {
            // A fetch that the cancellation ended may have finished the load, so
            // the token is checked before the load counts as done.
            while (true)
            {
                abortToken.ThrowIfCancellationRequested();
                if (done())
                {
                    return;
                }

                if (RunCompletedFetches())
                {
                    continue;
                }

                if (_inFlight.Count == 0)
                {
                    return;
                }

                WaitForFinishedFetch(abortToken);
            }
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            AbandonLoads();
            throw;
        }
    }

    private void WaitForFinishedFetch(CancellationToken abortToken)
    {
        using var wake = abortToken.UnsafeRegister(
            static state =>
            {
                lock (state!)
                {
                    Monitor.PulseAll(state);
                }
            },
            _finished);
        lock (_finished)
        {
            while (_finished.Count == 0)
            {
                abortToken.ThrowIfCancellationRequested();
                Monitor.Wait(_finished);
            }
        }
    }

    /// <summary>Forgets every fetch in flight, so their results are dropped
    /// and a later load fetches again. Their tokens were cancelled with the
    /// runtime's abort token.</summary>
    private void AbandonLoads()
    {
        foreach (var pending in _inFlight.Values)
        {
            pending.Abandoned = true;
        }

        _inFlight.Clear();
        _inFlightCount = 0;
        _finishedAtOnce.Clear();
        lock (_finished)
        {
            _finished.Clear();
        }
    }

    private void Request(GraphLoad load, ModuleKey key, bool withDependencies)
    {
        if (_registry.TryGetValue(key, out var registered))
        {
            if (withDependencies)
            {
                RequestDependencies(load, registered);
            }

            return;
        }

        if (withDependencies)
        {
            load.WithDependencies.Add(key);
        }

        if (load.Failures.ContainsKey(key) || !load.Requested.Add(key))
        {
            return;
        }

        load.Pending++;
        if (_inFlight.TryGetValue(key, out var shared))
        {
            shared.Waiters.Add(load);
            return;
        }

        var token = _runtime.AbortToken;
        Task<ModuleContent> task;
        StartingFetchFor = load.HostDefined;
        try
        {
            task = FetchContentAsync(key, token);
        }
        catch (Exception ex)
        {
            task = Task.FromException<ModuleContent>(ex);
        }
        finally
        {
            StartingFetchFor = null;
        }

        var pending = new PendingFetch(key, task);
        pending.Waiters.Add(load);
        if (task.IsCompleted)
        {
            _finishedAtOnce.Enqueue(pending);
            return;
        }

        _inFlight[key] = pending;
        _inFlightCount = _inFlight.Count;
        task.ContinueWith(
            static (_, state) => ((ModuleLoader)((object[])state!)[0]).Finished((PendingFetch)((object[])state)[1]),
            new object[] { this, pending },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // On the thread that finished the fetch.
    private void Finished(PendingFetch pending)
    {
        // Reading the exception marks it observed, for a fetch whose load was abandoned.
        _ = pending.Task.Exception;
        TaskCompletionSource? signal;
        lock (_finished)
        {
            _finished.Enqueue(pending);
            Monitor.PulseAll(_finished);
            signal = _fetchFinishedSignal;
            _fetchFinishedSignal = null;
        }

        signal?.TrySetResult();
        FetchCompleted?.Invoke();
    }

    private void TakeUp(PendingFetch pending)
    {
        if (pending.Abandoned)
        {
            return;
        }

        _inFlight.Remove(pending.Key);
        _inFlightCount = _inFlight.Count;
        Complete(pending);
        TakeUpFinishedAtOnce();
        foreach (var load in pending.Waiters)
        {
            Release(load);
        }
    }

    private void TakeUpFinishedAtOnce()
    {
        if (_takingUpFetches)
        {
            return;
        }

        _takingUpFetches = true;
        try
        {
            while (_finishedAtOnce.TryDequeue(out var pending))
            {
                Complete(pending);
                foreach (var load in pending.Waiters)
                {
                    Release(load);
                }
            }
        }
        finally
        {
            _takingUpFetches = false;
        }
    }

    /// <summary>Parses and registers the fetched module once, then hands the
    /// module, or its failure, to every load that waited for it.</summary>
    private void Complete(PendingFetch pending)
    {
        var key = pending.Key;
        var task = pending.Task;
        var unfetched = !task.IsCompletedSuccessfully || task.Result is ModuleContent.Unavailable;
        ModuleRecord? record = null;
        ExceptionDispatchInfo? failure = null;
        if (_registry.TryGetValue(key, out var existing))
        {
            record = existing;
        }
        else
        {
            try
            {
                // The task has finished, so this reads its result or rethrows
                // the host's exception without waiting.
                record = CreateModule(key, task.GetAwaiter().GetResult());
                _registry[key] = record;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }

        foreach (var load in pending.Waiters)
        {
            if (record is null)
            {
                load.Failures[key] = failure!;
                if (unfetched)
                {
                    load.Unfetched.Add(key);
                }
            }
            else if (load.WithDependencies.Contains(key))
            {
                RequestDependencies(load, record);
            }
        }
    }

    // A load whose count reaches zero has nothing left to fetch.
    private void Release(GraphLoad load)
    {
        if (--load.Pending == 0)
        {
            load.Loaded(load);
        }
    }

    /// <summary>Requests what <see cref="Walk"/> will load for
    /// <paramref name="record"/>, and stops where that walk will throw.</summary>
    private void RequestDependencies(GraphLoad load, ModuleRecord record)
    {
        if (record.Status != ModuleStatus.Unlinked || !load.Expanded.Add(record))
        {
            return;
        }

        foreach (var dep in record.RequestedModules)
        {
            ModuleType type;
            string? url;
            try
            {
                type = ModuleTypeFor(dep.Attributes);
                url = _host.Resolve(dep.Specifier, record.Url);
            }
            catch (JsThrow)
            {
                return;
            }

            if (url is null)
            {
                return;
            }

            Request(load, new ModuleKey(url, type), dep.Phase != Ast.ImportPhase.Source);
        }
    }

    private async Task<ModuleContent> FetchContentAsync(ModuleKey key, CancellationToken cancellationToken)
    {
        if (key.Type == ModuleType.JavaScript && _host.GetModuleSourceClassName(key.Url) is { } className)
        {
            return new ModuleContent.HostSource(className);
        }

        if (key.Type == ModuleType.Bytes)
        {
            var bytes = await _host.FetchBytesAsync(key.Url, cancellationToken).ConfigureAwait(false);
            return bytes is null ? new ModuleContent.Unavailable() : new ModuleContent.Bytes(bytes);
        }

        var cache = _runtime.SourceCache;
        var source = await _host.FetchSourceAsync(key.Url, key.Type, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return new ModuleContent.Unavailable();
        }

        // A JavaScript module parses and compiles while the rest of the graph
        // is fetched. A source that does not parse throws when the loader
        // takes it, as a parse on this thread would.
        return key.Type == ModuleType.JavaScript
            ? new ModuleContent.Script(BackgroundCompile.Module(cache, source, key.Url, cancellationToken))
            : new ModuleContent.Text(source);
    }

    /// <summary>One host fetch and the loads that wait for it.</summary>
    private sealed class PendingFetch(ModuleKey key, Task<ModuleContent> task)
    {
        public ModuleKey Key { get; } = key;

        public Task<ModuleContent> Task { get; } = task;

        public List<GraphLoad> Waiters { get; } = [];

        public bool Abandoned { get; set; }
    }

    /// <summary>ECMA-262 GraphLoadingState: one graph being loaded. Loop thread only.</summary>
    internal sealed class GraphLoad(ModuleKey root, object? hostDefined, Action<GraphLoad> loaded)
    {
        public ModuleKey Root { get; } = root;

        public object? HostDefined { get; } = hostDefined;

        public Action<GraphLoad> Loaded { get; } = loaded;

        /// <summary>PendingModulesCount, plus one held while the load starts.</summary>
        public int Pending { get; set; }

        public HashSet<ModuleKey> Requested { get; } = [];

        /// <summary>Modules whose dependencies are wanted once they load. A
        /// module requested only in the source phase is not in this set.</summary>
        public HashSet<ModuleKey> WithDependencies { get; } = [];

        public HashSet<ModuleRecord> Expanded { get; } = [];

        /// <summary>The failure of each module this load could not fetch or
        /// parse. <see cref="Walk"/> rethrows an entry when it reaches that
        /// module, so the error that surfaces is the first one in import order,
        /// not the first fetch to fail.</summary>
        public Dictionary<ModuleKey, ExceptionDispatchInfo> Failures { get; } = [];

        /// <summary>The modules this load could not fetch, as opposed to ones it
        /// fetched but could not parse.</summary>
        public HashSet<ModuleKey> Unfetched { get; } = [];
    }
}

/// <summary>The module graph of one module script, from
/// <see cref="ModuleLoader.FetchScriptGraph"/>.</summary>
public sealed class ModuleScriptGraph
{
    internal ModuleScriptGraph()
    {
    }

    internal ModuleLoader.GraphLoad? Load { get; set; }

    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes on the loop thread once nothing in the graph is left
    /// to fetch.</summary>
    public Task Loaded => _loaded.Task;

    /// <summary>True once nothing in the graph is left to fetch.</summary>
    public bool IsLoaded => _loaded.Task.IsCompleted;

    internal void MarkLoaded() => _loaded.TrySetResult();

    /// <summary>False when a module in the loaded graph could not be fetched,
    /// so the script element gets <c>error</c>. A module that does not parse
    /// leaves this true. Its error surfaces when the graph is evaluated.</summary>
    public bool Fetched => IsLoaded && Load!.Unfetched.Count == 0;
}

/// <summary>What a host fetch produced for one module.</summary>
internal abstract record ModuleContent
{
    private ModuleContent()
    {
    }

    public sealed record Text(string Source) : ModuleContent;

    public sealed record HostSource(string ClassName) : ModuleContent;

    /// <summary>A JavaScript module's source and its compile, which may still run.</summary>
    public sealed record Script(PendingCompile<ModuleCompilation> Compile) : ModuleContent;

    public sealed record Bytes(byte[] Data) : ModuleContent;

    /// <summary>The host has no such module.</summary>
    public sealed record Unavailable : ModuleContent;
}
