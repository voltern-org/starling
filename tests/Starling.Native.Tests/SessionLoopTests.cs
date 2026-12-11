// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Starling.Native.Tests;

/// <summary>The engine runs a session's page between calls, and runs none of it once
/// <c>starling_session_destroy</c> returns.</summary>
[TestClass]
public sealed class SessionLoopTests
{
    // Guards against a hang only.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task A_page_runs_between_calls_and_runs_no_script_after_destroy_returns()
    {
        // Each request is held, and the page asks again only once a response arrives.
        using var server = new HeldServer();
        var page = Path.Combine(Path.GetTempPath(), $"starling-loop-{Guid.NewGuid():N}.html");
        File.WriteAllText(page, "<script>function tick() { fetch('" + server.Url
            + "').then(function () {}, function () {}).then(tick); } setTimeout(tick, 50);</script>");
        var session = Create(200, 100);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, session);
            Assert.AreEqual(0, Navigate(session, new Uri(page).AbsoluteUri));

            await server.FirstRequest.WaitAsync(HangGuard);
            Destroy(session);
            session = IntPtr.Zero;
            server.ReleaseAll();
            await Task.Delay(300);

            Assert.AreEqual(1, server.Requests, "no page script runs after destroy returns");
        }
        finally
        {
            if (session != IntPtr.Zero)
            {
                Destroy(session);
            }

            File.Delete(page);
        }
    }

    [TestMethod]
    public async Task Navigating_reads_a_link_load_from_another_thread_while_the_click_waits_for_the_network()
    {
        using var server = new HeldServer();
        var page = Path.Combine(Path.GetTempPath(), $"starling-navigating-{Guid.NewGuid():N}.html");
        File.WriteAllText(page, "<a href='" + server.Url
            + "' style='position:absolute;left:0;top:0;width:200px;height:100px;display:block'>go</a>");
        var session = Create(200, 100);
        try
        {
            Assert.AreEqual(0, Navigate(session, new Uri(page).AbsoluteUri));
            Assert.AreEqual(0, Navigating(session), "a loaded page with nothing in flight");

            var click = Task.Run(() => Click(session, 50, 50));
            await server.FirstRequest.WaitAsync(HangGuard);
            Assert.IsFalse(click.IsCompleted, "the click waits for the held response");
            Assert.AreEqual(1, Navigating(session));

            server.ReleaseAll();
            Assert.AreEqual(0, await click.WaitAsync(HangGuard));
            Assert.AreEqual(0, Navigating(session), "the load ended");
        }
        finally
        {
            Destroy(session);
            File.Delete(page);
        }
    }

    private static unsafe int Navigating(IntPtr session)
    {
        delegate* unmanaged<IntPtr, int> navigating = &NativeExports.Navigating;
        return navigating(session);
    }

    private static unsafe int Click(IntPtr session, double x, double y)
    {
        delegate* unmanaged<IntPtr, double, double, int> click = &NativeExports.Click;
        return click(session, x, y);
    }

    private static unsafe IntPtr Create(int width, int height)
    {
        delegate* unmanaged<int, int, IntPtr> create = &NativeExports.SessionCreate;
        return create(width, height);
    }

    private static unsafe void Destroy(IntPtr session)
    {
        delegate* unmanaged<IntPtr, void> destroy = &NativeExports.SessionDestroy;
        destroy(session);
    }

    private static unsafe int Navigate(IntPtr session, string url)
    {
        delegate* unmanaged<IntPtr, byte*, int> navigate = &NativeExports.Navigate;
        var text = Marshal.StringToCoTaskMemUTF8(url);
        try
        {
            return navigate(session, (byte*)text);
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    // Counts requests and answers none until released.
    private sealed class HeldServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public HeldServer()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/tick";

        public int Requests => Volatile.Read(ref _requests);

        public Task FirstRequest => _first.Task;

        public void ReleaseAll() => _release.TrySetResult();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // The server is shutting down.
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var head = new StringBuilder();
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    Interlocked.Increment(ref _requests);
                    _first.TrySetResult();
                    await _release.Task.WaitAsync(_stop.Token);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    // The client or the server went away.
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
