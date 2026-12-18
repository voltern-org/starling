// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom.Events;
using Starling.Js.Hosting.Workers;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using ConsoleLevel = Starling.Js.Runtime.ConsoleLevel;

namespace Starling.Bindings;

public static partial class WorkerBinding
{
    private sealed record SharedKey(string Url, string Name);
    private sealed record SharedOptions(bool Module, RequestCredentials Credentials, bool ExtendedLifetime, bool Secure);

    // Cache name maps are scoped to one storage key in one browser session.
    // A data: script uses the constructor's partition, not its own opaque origin.
    private static readonly ConditionalWeakTable<object, Dictionary<SharedKey, SharedRun>> Partitions = [];

    private sealed class SharedConnection(PageWorkers page, JsObject port)
    {
        public PageWorkers Page { get; } = page;
        public JsObject Port { get; } = port;

        public void Error()
        {
            var realm = Page.Runtime.Realm;
            MessagingBinding.PostTask(realm, null, () =>
            {
                if (!Page.Lifetime.IsCancellationRequested)
                {
                    ErrorReporting.RunWithVm(realm, () => WebSocketBinding.Fire(WebSocketBinding.Target(realm, this), new Event("error")));
                }
            });
        }
    }

    private sealed class SharedRun : IWorkerOwner
    {
        private readonly SharedKey _key;
        private readonly Dictionary<SharedKey, SharedRun> _partition;
        private readonly List<SharedConnection> _connections = [];
        private readonly WorkerQuota _quota;
        private WorkerScope? _scope;

        public SharedRun(Dictionary<SharedKey, SharedRun> partition, SharedKey key, SharedOptions options, WorkerStart start, StarlingHttpClient http)
        {
            _key = key;
            _partition = partition;
            _quota = start.Quota;
            Options = options;
            Thread = new WorkerThread(thread =>
            {
                var (scope, steps) = WorkerScope.Create(thread, this, start);
                _scope = scope;
                return steps;
            }, _ => FireFetchError(), Exit, CancellationToken.None);
            Thread.Post(() => _scope!.Boot(), null);
            Http = new StarlingHttpClient(http);
            try
            {
                Thread.Start();
            }
            catch
            {
                Http.Dispose();
                throw;
            }
        }

        public SharedOptions Options { get; }
        public StarlingHttpClient Http { get; }
        public WorkerThread Thread { get; }

        public void Attach(SharedConnection connection, MessagePortHost inside)
        {
            _connections.Add(connection);
            Thread.Post(() => _scope!.Connect(inside), FetchBinding.TrackFetch(connection.Page.Runtime));
        }

        public bool Detach(PageWorkers page)
        {
            lock (_partition)
            {
                _connections.RemoveAll(c => c.Page == page);
                if (_connections.Count != 0)
                {
                    return false;
                }

                Remove();
                return true;
            }
        }

        private void Remove()
        {
            if (_partition.GetValueOrDefault(_key) == this)
            {
                _partition.Remove(_key);
            }
        }

        private void Exit()
        {
            lock (_partition)
            {
                Remove();
                _connections.Clear();
            }

            try
            {
                _scope?.Exit();
            }
            finally
            {
                _quota.Release();
                Http.Dispose();
            }
        }

        public IDisposable HoldPage()
        {
            lock (_partition)
            {
                return _connections.Count == 0 ? ServiceWorkerScope.NoHold.Instance : FetchBinding.TrackFetch(_connections[0].Page.Runtime);
            }
        }

        public void Console(ConsoleLevel level, string text)
        {
            lock (_partition)
            {
                foreach (var page in _connections.Select(c => c.Page).Distinct())
                {
                    var realm = page.Runtime.Realm;
                    realm.Microtasks.Enqueue(() => realm.ConsoleSink(level, text));
                }
            }
        }

        public void ForwardError(ErrorInfo info) => Console(ConsoleLevel.Error, info.Message);

        public void FireFetchError()
        {
            lock (_partition)
            {
                Remove();
                foreach (var connection in _connections)
                {
                    connection.Error();
                }
            }
        }
    }

    private static void InstallSharedWorker(JsRealm realm)
    {
        var prototype = IdlInterfaces.DefineConstructible<SharedConnection>(realm, "SharedWorker", "EventTarget", 1, args =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, "SharedWorker", "constructor");
            var text = TrustedTypeSinks.ScriptUrl(realm, args[0], "SharedWorker constructor");
            var value = IdlMarshal.Argument(args, 1);
            var dictionary = value.IsObject ? value.AsObject : null;
            var credentials = Credentials(realm, dictionary);
            var nameValue = value.IsObject || value.IsNullish ? IdlMarshal.DictionaryMember(realm, dictionary, "name") : value;
            var name = nameValue.IsUndefined ? "" : IdlMarshal.ToDomString(realm, nameValue);
            var module = Enum(realm, dictionary, "type", "classic", "classic", "module") == "module";
            var extended = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "extendedLifetime"));
            var page = PageFor(realm);
            var start = Prepare(page, text, name, module, credentials, "SharedWorker");
            var options = new SharedOptions(module, credentials, extended, start.IsSecureContext);
            return () => Connect(page, start, options);
        });
        IdlInterfaces.Getter(realm, prototype, "port", self =>
            JsValue.Object(IdlMarshal.Receiver<SharedConnection>(realm, self, "SharedWorker", "port").Port));
        Generated.DeclarativeMembersGenerated.Install(realm, "SharedWorker");
    }

    private static SharedConnection Connect(PageWorkers page, WorkerStart start, SharedOptions options)
    {
        var realm = page.Runtime.Realm;
        var outside = new MessagePortHost();
        var inside = new MessagePortHost { Entangled = outside };
        outside.Entangled = inside;
        var connection = new SharedConnection(page, MessagingBinding.Adopt(realm, [outside])[0]);
        var key = new SharedKey(start.ScriptUrl.ToString(), start.Name);
        object storage = (object?)WindowBinding.NavigatorFor(realm)?.Storage.Shelf?.Caches ?? page;
        var partition = Partitions.GetOrCreateValue(storage);
        lock (page.Workers)
        {
            lock (partition)
            {
                if (!partition.TryGetValue(key, out var run) || run.Thread.IsClosing)
                {
                    CheckQuota(page);
                    run = page.Quota.Launch(realm, () => new SharedRun(partition, key, options, start, page.Http));
                    partition[key] = run;
                }
                else if (options != run.Options)
                {
                    connection.Error();
                    return connection;
                }
                else if (!page.Shared.Contains(run))
                {
                    CheckQuota(page);
                }

                page.Shared.Add(run);
                run.Attach(connection, inside);
            }
        }

        return connection;
    }

    private static void ReleaseSharedWorkers(PageWorkers page)
    {
        SharedRun[] lastOwner;
        lock (page.Workers)
        {
            lastOwner = [.. page.Shared.Where(run => run.Detach(page))];
            page.Shared.Clear();
        }

        foreach (var run in lastOwner)
        {
            run.Thread.Terminate();
        }

        foreach (var run in lastOwner)
        {
            run.Thread.Join(JoinTimeout);
        }
    }
}
