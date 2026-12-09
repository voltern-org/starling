// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text;

namespace Starling.Mcp;

/// <summary>The clients, calls and refusals behind <see cref="StarlingMcpServer.GetStatus"/>. Every list has a fixed
/// limit and every string a fixed length, because a client chooses the names, versions and URLs it holds.</summary>
internal sealed class McpActivityLog
{
    private const int MaxClients = 16;
    private const int MaxSessions = 64;
    private const int MaxEntries = 50;
    private const int MaxNameLength = 64;
    private const int MaxSummaryLength = 160;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<string, ClientIdentity> _sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOrder = new();
    private readonly Dictionary<ClientIdentity, ClientStats> _clients = [];
    private readonly McpActivityEntry[] _entries = new McpActivityEntry[MaxEntries];
    private int _entryCount;
    private int _nextEntry;
    private int _refused;

    public McpActivityLog(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>Records a client's <c>initialize</c> request and returns the session ID that names it in its later
    /// requests: 32 hexadecimal digits, which MCP 2025-11-25 allows in <c>MCP-Session-Id</c>.</summary>
    public (string SessionId, ClientIdentity Client) Initialized(string? title, string? name, string? version, string? userAgent)
    {
        var client = new ClientIdentity(Clean(title, MaxNameLength) ?? Clean(name, MaxNameLength) ?? Clean(userAgent, MaxNameLength), Clean(version, MaxNameLength));
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        lock (_lock)
        {
            _sessions[sessionId] = client;
            _sessionOrder.Enqueue(sessionId);
            if (_sessionOrder.Count > MaxSessions)
            {
                _sessions.Remove(_sessionOrder.Dequeue());
            }

            Touch(client);
        }

        return (sessionId, client);
    }

    /// <summary>Records a request after <c>initialize</c> and returns its client: the one its session ID names, or one
    /// named by its <c>User-Agent</c> when the ID is missing or unknown, as after the server restarts.</summary>
    public ClientIdentity Serving(string? sessionId, string? userAgent)
    {
        lock (_lock)
        {
            if (sessionId is null || !_sessions.TryGetValue(sessionId, out var client))
            {
                client = new ClientIdentity(Clean(userAgent, MaxNameLength), Version: null);
            }

            Touch(client);
            return client;
        }
    }

    public void Called(ClientIdentity client, string tool, string? summary, bool failed, TimeSpan duration)
    {
        var entry = new McpActivityEntry.ToolCall(
            _time.GetUtcNow(), client.Name, Clean(tool, MaxNameLength) ?? "", Clean(summary, MaxSummaryLength), failed, duration);
        lock (_lock)
        {
            Touch(client).Calls++;
            Add(entry);
        }
    }

    public void Refused(string? userAgent, McpRefusalReason reason)
    {
        var agent = Clean(userAgent, MaxNameLength);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            _refused++;
            // A run of refusals from one agent is one line, so a flood of them cannot push the calls out.
            if (_entryCount > 0 && Newest() is McpActivityEntry.Refusal last && last.UserAgent == agent && last.Reason == reason)
            {
                _entries[(_nextEntry + MaxEntries - 1) % MaxEntries] = new McpActivityEntry.Refusal(now, agent, reason, last.Count + 1);
                return;
            }

            Add(new McpActivityEntry.Refusal(now, agent, reason, 1));
        }
    }

    public McpServerStatus Snapshot()
    {
        lock (_lock)
        {
            var clients = _clients
                .OrderByDescending(pair => pair.Value.LastSeen)
                .Select(pair => new McpClientSummary(pair.Key.Name, pair.Key.Version, pair.Value.Calls, pair.Value.LastSeen))
                .ToArray();
            var activity = new McpActivityEntry[_entryCount];
            for (var i = 0; i < _entryCount; i++)
            {
                activity[i] = _entries[(_nextEntry + MaxEntries - 1 - i) % MaxEntries];
            }

            return new McpServerStatus(_refused, clients, activity);
        }
    }

    private ClientStats Touch(ClientIdentity client)
    {
        var now = _time.GetUtcNow();
        if (!_clients.TryGetValue(client, out var stats))
        {
            if (_clients.Count == MaxClients)
            {
                _clients.Remove(_clients.MinBy(pair => pair.Value.LastSeen).Key);
            }

            stats = new ClientStats();
            _clients[client] = stats;
        }

        stats.LastSeen = now;
        return stats;
    }

    private McpActivityEntry Newest() => _entries[(_nextEntry + MaxEntries - 1) % MaxEntries];

    private void Add(McpActivityEntry entry)
    {
        _entries[_nextEntry] = entry;
        _nextEntry = (_nextEntry + 1) % MaxEntries;
        _entryCount = Math.Min(_entryCount + 1, MaxEntries);
    }

    // Control characters could break a host's single-line rows, so they become spaces.
    private static string? Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cut = text.Length > maxLength;
        var length = cut ? maxLength - 1 : text.Length;
        if (cut && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        var clean = new StringBuilder(length + 1);
        foreach (var c in text.AsSpan(0, length))
        {
            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        if (cut)
        {
            clean.Append('…');
        }

        var result = clean.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    private sealed class ClientStats
    {
        public int Calls { get; set; }

        public DateTimeOffset LastSeen { get; set; }
    }
}

/// <summary>A client as it named itself. Two sessions with the same name and version count as one client.</summary>
internal readonly record struct ClientIdentity(string? Name, string? Version);
