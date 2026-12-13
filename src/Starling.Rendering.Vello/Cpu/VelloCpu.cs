// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Rendering.Vello;

public static class VelloCpu
{
    /// <summary>Uses the host paint services for measurement and script canvas rasterization.</summary>
    public static RenderServices CreateServices() => new Painter().Services with
    {
        CreateBitmapDevice = static () => new Device(),
    };

    private sealed class Device : IRenderDevice<BitmapView>
    {
        public ValueTask<IFrameLease<BitmapView>> SubmitAsync(RenderPlan plan, IFrameLease<BitmapView>? previous,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(plan);
            cancellationToken.ThrowIfCancellationRequested();
            plan.Preflight(static pass => pass.Item is null or FillRect or FillRoundedRect or StrokeRect
                or StrokeRoundedRect or StrokeSegments or DrawText or DrawTextDecoration or DrawBorderSides
                or DrawTextShadow or DrawBoxShadow or DrawImage or DrawBackgroundLayer
                or DrawVectorImage { Image: SvgImage or DocumentImage } or PushBlendGroup or PushFilter);

            var extent = plan.Extent;
            if (extent.Width > ushort.MaxValue || extent.Height > ushort.MaxValue)
            {
                throw new NotSupportedException("Vello CPU surface dimensions cannot exceed 65535 pixels.");
            }

            // Resolve all paths and sources before allocating the output. Never mutate a previous lease.
            using var images = new MemoryStream();
            var commands = new CpuScene(images, cancellationToken).Encode(plan);
            cancellationToken.ThrowIfCancellationRequested();
            var rgba = new byte[extent.RgbaLength];
            if (Native.Render(commands, (nuint)commands.Length, images.GetBuffer(), (nuint)images.Length,
                (ushort)extent.Width, (ushort)extent.Height, rgba, (nuint)rgba.Length) == 0)
            {
                throw new InvalidOperationException("Vello CPU failed to rasterize the scene.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = new RenderedBitmap(extent.Width, extent.Height, rgba);
            return ValueTask.FromResult(BitmapFrames.Own(bitmap, plan.Scale));
        }
    }

    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int RenderScene(double[] commands, nuint count, byte[] images, nuint bytes,
            ushort width, ushort height, [Out] byte[] output, nuint length);

        internal static readonly RenderScene Render = Marshal.GetDelegateForFunctionPointer<RenderScene>(
            NativeLibrary.GetExport(NativeLibrary.Load("starling_vello_cpu", typeof(VelloCpu).Assembly, null),
                "starling_vello_cpu_render"));
    }
}
