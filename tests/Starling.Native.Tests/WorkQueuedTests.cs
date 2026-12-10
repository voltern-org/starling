// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Text;

namespace Starling.Native.Tests;

/// <summary>A host loop through <c>starling_set_work_queued_callback</c> and <c>starling_run_tasks</c>.</summary>
[TestClass]
public sealed unsafe class WorkQueuedTests
{
    // Guards against a hang only.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [TestMethod]
    public void A_compile_that_finishes_on_another_thread_calls_the_callback_and_run_tasks_shows_its_result()
    {
        var page = Path.Combine(Path.GetTempPath(), $"starling-work-queued-{Guid.NewGuid():N}.html");
        File.WriteAllText(page, "<title>start</title><script>"
            + "WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])).then(function () { document.title = 'compiled'; });"
            + "</script>");
        using var wakes = new SemaphoreSlim(0);
        var context = GCHandle.Alloc(wakes);
        delegate* unmanaged<int, int, IntPtr> create = &NativeExports.SessionCreate;
        delegate* unmanaged<IntPtr, void> destroy = &NativeExports.SessionDestroy;
        delegate* unmanaged<IntPtr, delegate* unmanaged<IntPtr, void>, IntPtr, int> setCallback = &NativeExports.SetWorkQueuedCallback;
        delegate* unmanaged<IntPtr, int> runTasks = &NativeExports.RunTasks;
        var session = create(200, 100);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, session);
            Assert.AreEqual(0, setCallback(session, &Fire, GCHandle.ToIntPtr(context)));
            Assert.AreEqual(0, Navigate(session, new Uri(page).AbsoluteUri));

            var title = Title(session);
            for (var count = 0; title != "compiled" && count < 20; count++)
            {
                Assert.IsTrue(wakes.Wait(HangGuard), "The compile finishes on another thread while the host sleeps.");
                Assert.AreEqual(0, runTasks(session));
                title = Title(session);
            }

            Assert.AreEqual("compiled", title);
            Assert.AreEqual(0, setCallback(session, null, IntPtr.Zero));
        }
        finally
        {
            destroy(session);
            context.Free();
            File.Delete(page);
        }
    }

    [UnmanagedCallersOnly]
    private static void Fire(IntPtr context) => ((SemaphoreSlim)GCHandle.FromIntPtr(context).Target!).Release();

    private static int Navigate(IntPtr session, string url)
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

    private static string Title(IntPtr session)
    {
        delegate* unmanaged<IntPtr, byte*, nuint, nuint*, int> title = &NativeExports.Title;
        var buffer = stackalloc byte[256];
        nuint length;
        Assert.AreEqual(0, title(session, buffer, 256, &length));
        return Encoding.UTF8.GetString(buffer, (int)length);
    }
}
