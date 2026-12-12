// SPDX-License-Identifier: Apache-2.0

namespace Starling.Headless.Browse.Terminal;

/// <summary>Reads key presses, mouse reports and size changes from the process console.</summary>
internal sealed class ConsoleInput : IDisposable
{
    private static readonly TimeSpan ResizePollInterval = TimeSpan.FromMilliseconds(200);

    private readonly CancellationTokenSource _stop = new();
    private readonly TerminalInputDecoder _decoder = new();
    private TerminalSize _lastSize;

    private ConsoleInput(TerminalSize size)
    {
        InitialSize = size;
        _lastSize = size;
    }

    public BrowseLoop Loop { get; } = new();

    /// <summary>The console size when reading started.</summary>
    public TerminalSize InitialSize { get; }

    public static ConsoleInput Start()
    {
        var input = new ConsoleInput(TerminalWindow.Current());

        // Console.ReadKey cannot be cancelled, so it gets its own background
        // thread that dies with the process instead of blocking exit.
        var reader = new Thread(input.ReadKeys) { IsBackground = true, Name = "starling-browse-keys" };
        reader.Start();
        _ = input.PollSizeAsync(input._stop.Token);
        return input;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private void ReadKeys()
    {
        while (!_stop.IsCancellationRequested)
        {
            ConsoleKeyInfo info;
            try
            {
                info = Console.ReadKey(intercept: true);
            }
            catch (InvalidOperationException)
            {
                Loop.Complete();
                return;
            }

            foreach (var input in _decoder.Feed(info, Console.KeyAvailable))
            {
                Loop.Post(input);
            }
        }
    }

    private async Task PollSizeAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(ResizePollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var size = TerminalWindow.Current();
                if (size != _lastSize)
                {
                    _lastSize = size;
                    Loop.Post(new TerminalInput.Resized(size));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
