// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Css.Values;

namespace Starling.Engine;

/// <summary>Bind linear clamp sampling and straight source-over (RGB: SrcAlpha, alpha: One, destination: OneMinusSrcAlpha).</summary>
public interface IBrowserGpuPass<TSource> where TSource : class
{
    TSource Upload(BrowserSource source);
    void Release(TSource source);
    void Begin(in BrowserQuad clear);
    void Draw(TSource source, in BrowserQuad quad);
    /// <summary>Close any open pass, including after a failed Begin or Draw.</summary>
    void End();
}

/// <summary>One renderer per target. Render and dispose on the device thread, outside active passes.</summary>
public sealed class BrowserGpuRenderer<TSource>(IBrowserGpuPass<TSource> pass) : IDisposable where TSource : class
{
    private readonly BrowserSourceCache<TSource> _sources = new(pass.Release);
    private readonly Func<BrowserSource, TSource> _upload = pass.Upload;
    private TSource? _white;
    private bool _disposed;

    public void Render(ReadOnlySpan<BrowserFill> fills, bool linear)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Devices can forbid texture updates while a pass is open.
        _sources.Prepare(fills, _upload);
        if (_white is null)
        {
            foreach (ref readonly var fill in fills[1..])
            {
                if (fill.Source is null)
                {
                    _white = pass.Upload(BrowserSource.White);
                    break;
                }
            }
        }

        try
        {
            pass.Begin(new BrowserQuad(fills[0], linear));
            foreach (ref readonly var fill in fills[1..])
            {
                pass.Draw(fill.Source is { } source ? _sources[source] : _white!, new BrowserQuad(fill, linear));
            }
        }
        finally
        {
            pass.End();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _sources.Dispose();
        }
        finally
        {
            if (_white is { } white)
            {
                _white = null;
                pass.Release(white);
            }
        }
    }
}

/// <summary>Three std430 vectors. The same data drives fixed-function quad and programmable triangle devices.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct BrowserQuad
{
    public readonly Vector4 Tint;
    public readonly Vector4 Bounds;
    public readonly Vector4 Uv;

    internal BrowserQuad(in BrowserFill fill, bool linear)
    {
        Tint = new Vector4(Channel(fill.R), Channel(fill.G), Channel(fill.B), fill.A / 255f);
        Bounds = new Vector4(fill.X, fill.Y, fill.Width, fill.Height);
        Uv = fill.Source is null ? new Vector4(0, 0, 1, 1) : new Vector4(fill.U0, fill.V0, fill.U1, fill.V1);

        float Channel(byte value) => linear ? (float)ColorConversion.SrgbToLinear(value / 255d) : value / 255f;
    }

    /// <summary>Pixel XY and UV in triangle strip order.</summary>
    public Vector4 Vertex(int index) => new(
        (index & 1) == 0 ? Bounds.X : Bounds.X + Bounds.Z,
        (index & 2) == 0 ? Bounds.Y : Bounds.Y + Bounds.W,
        (index & 1) == 0 ? Uv.X : Uv.Z,
        (index & 2) == 0 ? Uv.Y : Uv.W);

    /// <summary>Scale and translation for devices with a built-in Y-up clip-space quad and a viewport at Bounds.</summary>
    public Vector4 ClipTransform
    {
        get
        {
            float x = 1f / (Uv.Z - Uv.X);
            float y = 1f / (Uv.W - Uv.Y);
            return new Vector4(x, y, (1f - Uv.X - Uv.Z) * x, (Uv.Y + Uv.W - 1f) * y);
        }
    }

    /// <summary>Scissor the fullscreen triangle to Bounds.</summary>
    public static string VertexShader => """
        #version 450
        void main() {
            vec2 corners[3] = vec2[](vec2(-1,-1), vec2(3,-1), vec2(-1,3));
            gl_Position = vec4(corners[gl_VertexIndex], 0, 1);
        }
        """;

    public static string FragmentShader => """
        #version 450
        layout(set = 0, binding = 0) uniform sampler2D source;
        layout(push_constant, std430) uniform Quad { vec4 tint; vec4 bounds; vec4 uv; } quad;
        layout(location = 0) out vec4 result;
        void main() {
            vec2 point = (gl_FragCoord.xy - quad.bounds.xy) / quad.bounds.zw;
            result = quad.tint * texture(source, mix(quad.uv.xy, quad.uv.zw, point));
        }
        """;
}
