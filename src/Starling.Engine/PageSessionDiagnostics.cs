// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;

namespace Starling.Engine;

public sealed record PageConsoleEntry(DateTimeOffset Timestamp, LogLevel Level, string Message);
public sealed record PageNetworkEntry(string Url, string Method, int? StatusCode, TimeSpan Duration, string? Error);

internal sealed class PageSessionDiagnostics : ILoggerFactory
{
    internal static readonly AsyncLocal<PageSessionDiagnostics?> Current = new();
    private readonly ILoggerFactory _forward;
    private readonly ActivityListener _listener;
    private readonly object _sync = new();
    private readonly Queue<PageConsoleEntry> _console = new();
    private readonly Queue<PageNetworkEntry> _network = new();
    private bool _disposed;

    internal PageSessionDiagnostics(ILoggerFactory? forward)
    {
        _forward = forward ?? NullLoggerFactory.Instance;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == StarlingTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Current.Value == this
                ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = activity =>
            {
                if (Current.Value == this && activity.OperationName == "net.http")
                {
                    activity.SetCustomProperty("Starling.PageSession", this);
                }
            },
            ActivityStopped = activity =>
            {
                if (ReferenceEquals(activity.GetCustomProperty("Starling.PageSession"), this))
                {
                    Add(_network, new PageNetworkEntry(
                        activity.GetTagItem("http.url")?.ToString() ?? "",
                        activity.GetTagItem("http.method")?.ToString() ?? "",
                        activity.GetTagItem("http.status_code") is int code ? code : null,
                        activity.Duration, activity.Status == ActivityStatusCode.Error ? activity.StatusDescription : null));
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public ILogger CreateLogger(string categoryName)
        => new SessionLogger(this, categoryName, _forward.CreateLogger(categoryName));

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("Configure the host logger factory instead.");

    internal IReadOnlyList<PageConsoleEntry> ConsoleSnapshot()
    {
        lock (_sync)
        {
            return _console.ToArray();
        }
    }

    internal IReadOnlyList<PageNetworkEntry> NetworkSnapshot()
    {
        lock (_sync)
        {
            return _network.ToArray();
        }
    }

    private void Add<T>(Queue<T> buffer, T entry)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            // Long-lived embedding sessions retain only the latest 512 entries.
            if (buffer.Count == 512)
            {
                buffer.Dequeue();
            }
            buffer.Enqueue(entry);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
        }
        _listener.Dispose();
    }

    private sealed class SessionLogger(PageSessionDiagnostics owner, string category, ILogger forward) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => forward.BeginScope(state);
        public bool IsEnabled(LogLevel level) => category == "Starling.engine.js" || forward.IsEnabled(level);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (category == "Starling.engine.js")
            {
                owner.Add(owner._console, new PageConsoleEntry(DateTimeOffset.UtcNow, logLevel, formatter(state, exception)));
            }
            forward.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
