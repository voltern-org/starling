// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Headless.Browse.Terminal;

internal static class BrowseApp
{
    public const int ExitQuit = 0;
    public const int ExitNotATerminal = 2;
    public const int ExitInterrupted = 130;

    /// <summary>
    /// Runs the terminal browser on the process console. Returns 0 when the
    /// user quits, 2 when stdin or stdout is not a terminal, and 130 when
    /// interrupted by Ctrl+C, SIGTERM, or <paramref name="ct"/>. The caller
    /// owns and disposes <paramref name="driver"/>.
    /// </summary>
    internal static async Task<int> RunAsync(PageDriver driver, string startUrl, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            await Console.Error.WriteLineAsync("error: `browse` needs an interactive terminal on stdin and stdout.");
            return ExitNotATerminal;
        }

        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Without these the default handlers end the process before the
        // terminal leaves the alternate screen.
        Action<PosixSignalContext> onSignal = context =>
        {
            context.Cancel = true;
            interrupted.Cancel();
        };
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, onSignal);
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, onSignal);
        using var stdout = Console.OpenStandardOutput();
        using var input = ConsoleInput.Start();

        try
        {
            return await input.Loop.RunAsync(
                driver,
                new TerminalScreen(stdout),
                input.InitialSize,
                startUrl,
                BrowseView.Picture,
                interrupted.Token);
        }
        catch (OperationCanceledException) when (interrupted.IsCancellationRequested)
        {
            return ExitInterrupted;
        }
    }
}
