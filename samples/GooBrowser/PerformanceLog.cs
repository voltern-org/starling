// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Threading.Channels;
using Starling.Common.Diagnostics;

namespace Starling.Samples.GooBrowser;

internal sealed class PerformanceLog : IDisposable
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(1024);
    private readonly ActivityListener _listener;
    private readonly Task _writer;

    public PerformanceLog(string directory)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == StarlingTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = Record,
        };
        _lines.Writer.TryWrite($"{DateTime.UtcNow:O} goo.start pid={Environment.ProcessId}");
        ActivitySource.AddActivityListener(_listener);
        _writer = Task.Run(() => WriteAsync(directory));
    }

    private void Record(Activity activity)
    {
        var status = activity.GetTagItem("http.status_code") as int?;
        var name = activity.OperationName;
        if (activity.Duration.TotalMilliseconds < 50 && activity.Status != ActivityStatusCode.Error
            && status is not >= 300 && name != "input.release" && !name.StartsWith("engine.layout ", StringComparison.Ordinal))
        {
            return;
        }

        // Some span names include a URL or script label. Never persist arbitrary names, tags or error messages.
        var operation = name switch
        {
            "input.release" or "input.dispatch" or "goo.present" or "goo.advance" or "session.tasks" or "session.wait"
            or "net.http" or "net.dns" or "net.tcp_connect" or "net.tls_handshake"
            or "js.parse+compile" or "js.execute" or "html.parse" or "css.parse"
            or "engine.run_scripts.critical" or "engine.run_scripts.deferred" or "engine.run_scripts.settle"
            or "engine.layout_frame" or "engine.paint_frame" or "paint.style_cascade" or "paint.layout"
            or "paint.layout.incremental" or "paint.display_list" or "paint.submit" or "layout.run" => name,
            _ when name.StartsWith("engine.layout ", StringComparison.Ordinal) => "navigation",
            _ when name.StartsWith("engine.relayout ", StringComparison.Ordinal) => "relayout",
            _ when name.StartsWith("js.run ", StringComparison.Ordinal) => "js.run",
            _ => null,
        };
        if (operation is null)
        {
            return;
        }

        var result = status?.ToString() ?? activity.Status.ToString();
        _lines.Writer.TryWrite(FormattableString.Invariant(
            $"{activity.StartTimeUtc:O} {operation} {activity.Duration.TotalMilliseconds:F1}ms {result} trace={activity.TraceId}"));
    }

    private async Task WriteAsync(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Join(directory, "performance.log");
            while (await _lines.Reader.WaitToReadAsync())
            {
                using (var file = new StreamWriter(path, append: true) { AutoFlush = true })
                {
                    await foreach (var line in _lines.Reader.ReadAllAsync())
                    {
                        file.WriteLine(line);
                        if (file.BaseStream.Position >= MaxBytes)
                        {
                            break;
                        }
                    }

                    if (file.BaseStream.Position < MaxBytes)
                    {
                        return;
                    }
                }

                File.Move(path, path + ".1", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _lines.Writer.TryComplete();
            _listener.Dispose();
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _lines.Writer.TryComplete();
        _writer.GetAwaiter().GetResult();
    }
}
