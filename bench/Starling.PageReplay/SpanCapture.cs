// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Starling.Common.Diagnostics;

namespace Starling.PageReplay;

internal sealed record SpanTotal(string Name, int Count, double TotalMs);

/// <summary>Keeps every engine span that ends during a run. The spans are written after the run, so the
/// export adds no file work to the time it measures.</summary>
internal sealed class SpanCapture : IDisposable
{
    public const string TriggerTag = "layout.trigger";

    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly ActivityListener _listener;
    private readonly DateTime _startUtc = DateTime.UtcNow;

    public SpanCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == StarlingTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = _spans.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public int Count => _spans.Count;

    /// <summary>The spans named <paramref name="name"/> that ended within <paramref name="untilMs"/> of the
    /// start of the capture, or all of them when it is null.</summary>
    public SpanTotal Total(string name, double? untilMs)
    {
        var count = 0;
        var totalMs = 0d;
        foreach (var span in _spans)
        {
            var endMs = (span.StartTimeUtc - _startUtc).TotalMilliseconds + span.Duration.TotalMilliseconds;
            if (span.OperationName == name && (untilMs is null || endMs <= untilMs))
            {
                count++;
                totalMs += span.Duration.TotalMilliseconds;
            }
        }

        return new SpanTotal(name, count, totalMs);
    }

    /// <summary>The spans named <paramref name="name"/>, grouped by the script read that forced the layout.</summary>
    public List<SpanTotal> TotalsByTrigger(string name)
    {
        var totals = new Dictionary<string, (int Count, double TotalMs)>(StringComparer.Ordinal);
        foreach (var span in _spans)
        {
            if (span.OperationName != name)
            {
                continue;
            }

            var trigger = span.GetTagItem(TriggerTag)?.ToString() ?? "(none)";
            totals.TryGetValue(trigger, out var total);
            totals[trigger] = (total.Count + 1, total.TotalMs + span.Duration.TotalMilliseconds);
        }

        return [.. totals.Select(static pair => new SpanTotal(pair.Key, pair.Value.Count, pair.Value.TotalMs)).OrderByDescending(static total => total.TotalMs)];
    }

    /// <summary>Writes one JSON object per line. <c>startMs</c> counts from the start of the capture.</summary>
    public void WriteJsonLines(string path)
    {
        using var stream = File.Create(path);
        var newline = "\n"u8.ToArray();
        foreach (var span in _spans)
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("name", span.OperationName);
                writer.WriteNumber("startMs", Math.Round((span.StartTimeUtc - _startUtc).TotalMilliseconds, 3));
                writer.WriteNumber("durationMs", Math.Round(span.Duration.TotalMilliseconds, 3));
                writer.WriteString("spanId", span.SpanId.ToString());
                writer.WriteString("parentSpanId", span.ParentSpanId.ToString());
                writer.WriteStartObject("tags");
                foreach (var tag in span.TagObjects)
                {
                    writer.WriteString(tag.Key, tag.Value?.ToString());
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            stream.Write(newline);
        }
    }

    public void Dispose() => _listener.Dispose();
}
