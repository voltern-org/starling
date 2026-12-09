// SPDX-License-Identifier: Apache-2.0
namespace Starling.Mcp;

/// <summary>What a <see cref="StarlingMcpServer"/> has served since it started. It holds no token, and of a tool
/// call's arguments only what the tool group put in <see cref="McpToolResult.Summary"/>.</summary>
/// <param name="Refused">The requests the access check refused.</param>
/// <param name="Clients">The clients that passed the access check, the most recently seen first. Each name and
/// version is the one its client reported, so a client that a host does not know can name itself anything.</param>
/// <param name="Activity">The latest tool calls and refusals, the newest first.</param>
public sealed record McpServerStatus(
    int Refused,
    IReadOnlyList<McpClientSummary> Clients,
    IReadOnlyList<McpActivityEntry> Activity);

/// <summary>A client that passed the access check.</summary>
/// <param name="Name">The title or name from the client's <c>initialize</c> request, or its <c>User-Agent</c> when
/// the request came without the server's session ID. Null when it sent neither.</param>
/// <param name="Version">The version from its <c>initialize</c> request. Null when it sent none.</param>
/// <param name="Calls">Its tool calls.</param>
/// <param name="LastSeen">When its latest request arrived.</param>
public sealed record McpClientSummary(string? Name, string? Version, int Calls, DateTimeOffset LastSeen);

/// <summary>One line of a server's activity: a tool call or a run of refused requests.</summary>
public abstract class McpActivityEntry
{
    private McpActivityEntry(DateTimeOffset time)
    {
        Time = time;
    }

    /// <summary>When the call ended, or when the latest refusal of the run arrived.</summary>
    public DateTimeOffset Time { get; }

    /// <summary>A <c>tools/call</c> request.</summary>
    public sealed class ToolCall : McpActivityEntry
    {
        internal ToolCall(DateTimeOffset time, string? client, string tool, string? summary, bool failed, TimeSpan duration)
            : base(time)
        {
            Client = client;
            Tool = tool;
            Summary = summary;
            Failed = failed;
            Duration = duration;
        }

        /// <summary>The <see cref="McpClientSummary.Name"/> of the client that called.</summary>
        public string? Client { get; }

        public string Tool { get; }

        /// <summary>The tool group's <see cref="McpToolResult.Summary"/>. Null when it gave none or the call
        /// failed before the tool ran.</summary>
        public string? Summary { get; }

        /// <summary>True when the result was a tool error.</summary>
        public bool Failed { get; }

        /// <summary>From the start of the tool's work to its result.</summary>
        public TimeSpan Duration { get; }
    }

    /// <summary>Consecutive requests from one <c>User-Agent</c> that the access check refused for one reason.</summary>
    public sealed class Refusal : McpActivityEntry
    {
        internal Refusal(DateTimeOffset time, string? userAgent, McpRefusalReason reason, int count)
            : base(time)
        {
            UserAgent = userAgent;
            Reason = reason;
            Count = count;
        }

        public McpRefusalReason Reason { get; }

        /// <summary>Null when the requests sent none.</summary>
        public string? UserAgent { get; }

        public int Count { get; }
    }
}

/// <summary>Why the access check refused a request.</summary>
public enum McpRefusalReason
{
    Unknown = 0,

    /// <summary>The request had no <c>Authorization</c> header.</summary>
    NoToken = 1,

    /// <summary>The request's credentials were not the token the server serves, as after a token change.</summary>
    WrongToken = 2,
}
