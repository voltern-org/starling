// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Native;

public static unsafe partial class NativeExports
{
    [UnmanagedCallersOnly(EntryPoint = "starling_set_device_scale")]
    public static int SetDeviceScale(IntPtr session, double scale)
    {
        try
        {
            Get(session).Page.SetDeviceScaleAsync(scale).GetAwaiter().GetResult();
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_frame_size")]
    public static int FrameSize(IntPtr session, int* width, int* height)
    {
        try
        {
            var size = Get(session).Page.GetFrameSizeAsync().GetAwaiter().GetResult();
            *width = size.Width;
            *height = size.Height;
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_set_load_frame_callback")]
    public static int SetLoadFrameCallback(
        IntPtr session, delegate* unmanaged<IntPtr, byte*, int, int, void> callback, IntPtr context)
    {
        try
        {
            Get(session).SetLoadFrameCallback(callback is null ? null : new LoadFrameCallback(callback, context));
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_set_work_queued_callback")]
    public static int SetWorkQueuedCallback(IntPtr session, delegate* unmanaged<IntPtr, void> callback, IntPtr context)
    {
        try
        {
            Get(session).SetWorkQueuedCallback(callback is null ? null : new WorkQueuedCallback(callback, context));
            return Ok;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "starling_needs_render")]
    public static int NeedsRender(IntPtr session)
    {
        try
        {
            return Get(session).Page.NeedsRenderAsync().GetAwaiter().GetResult() ? 1 : 0;
        }
        catch (Exception ex)
        {
            return Fail(session, NativeFailure.From(ex));
        }
    }
}
