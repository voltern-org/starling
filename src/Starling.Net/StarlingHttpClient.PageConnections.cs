// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http;

namespace Starling.Net;

public sealed partial class StarlingHttpClient
{
    // A session borrows the transport, never another session's HTTP client, cookies or cache.
    private sealed class PageConnections(HttpMessageHandler fallback) : DelegatingHandler(fallback)
    {
        internal readonly record struct Key(Site Partition, string Host, int Port, bool Credentials);
        private sealed record Pool(SecureConnector Connector, HttpMessageInvoker Sender);

        private const int Capacity = 32;
        private static readonly HttpRequestOptionsKey<HttpMessageInvoker> SenderKey = new("Starling.PageSender");
        private static readonly Lock Gate = new();
        private static readonly OrderedDictionary<Key, Pool> Idle = [];
        private readonly Dictionary<Key, Pool> _leased = [];
        private bool _closed;

        public SecureConnector? Select(HttpRequestMessage message, Key key)
        {
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (!_leased.TryGetValue(key, out var pool))
                {
                    if (_leased.Count >= Capacity)
                    {
                        return null;
                    }

                    if (!Idle.Remove(key, out pool))
                    {
                        var options = new StarlingHttpClientOptions();
                        var connector = new SecureConnector(options.AlpnProtocols);
                        var sockets = CreateSockets(options, connector);
                        sockets.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
                        pool = new Pool(connector, new HttpMessageInvoker(sockets));
                    }

                    _leased.Add(key, pool);
                }

                message.Options.Set(SenderKey, pool.Sender);
                return pool.Connector;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Options.TryGetValue(SenderKey, out var sender)
                ? sender.SendAsync(request, cancellationToken)
                : base.SendAsync(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (Gate)
                {
                    _closed = true;
                    foreach (var (key, pool) in _leased)
                    {
                        if (!Idle.TryAdd(key, pool))
                        {
                            pool.Sender.Dispose();
                        }
                        else if (Idle.Count > Capacity)
                        {
                            var oldest = Idle.GetAt(0).Value;
                            Idle.RemoveAt(0);
                            oldest.Sender.Dispose();
                        }
                    }

                    _leased.Clear();
                }
            }

            base.Dispose(disposing);
        }
    }
}
