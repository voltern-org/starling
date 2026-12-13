// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Godot;
using Starling.Engine;
using static Godot.RenderingDevice;

namespace Starling.Hosting.Godot;

internal sealed class GpuTarget(RenderingDevice device)
{
    private sealed record SourceBinding(Rid Texture, Rid UniformSet);

    private readonly BrowserSourceCache<SourceBinding> _sources = new(binding =>
    {
        device.FreeRid(binding.UniformSet);
        device.FreeRid(binding.Texture);
    });

    private Rid _attachment;
    private Rid _framebuffer;
    private Rid _shader;
    private Rid _pipeline;
    private Rid _sampleShader;
    private Rid _samplePipeline;
    private Rid _sampler;

    internal static ValueTask OnRenderThreadAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }));
        return new ValueTask(completion.Task);
    }

    internal Texture2Drd CreateTexture(int width, int height)
    {
        var limit = device.LimitGet(Limit.MaxTextureSize2D);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((ulong)width, limit, nameof(width));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((ulong)height, limit, nameof(height));

        const DataFormat format = DataFormat.R8G8B8A8Unorm;
        const TextureUsageBits usage = TextureUsageBits.SamplingBit | TextureUsageBits.ColorAttachmentBit;
        if (!device.TextureIsFormatSupportedForUsage(format, usage))
        {
            throw new NotSupportedException("The rendering device cannot sample an RGBA8 color attachment.");
        }

        using var description = new RDTextureFormat
        {
            Format = format,
            Width = (uint)width,
            Height = (uint)height,
            UsageBits = usage,
        };
        // Texture2DRD also creates an sRGB sampling view of this UNORM attachment.
        description.AddShareableFormat(format);
        description.AddShareableFormat(DataFormat.R8G8B8A8Srgb);
        using var view = new RDTextureView();
        var texture = new Texture2Drd();
        try
        {
            _attachment = Require(device.TextureCreate(description, view), "texture");
            _framebuffer = Require(device.FramebufferCreate([_attachment]), "framebuffer");
            _shader = Require(CreateShader("""
                #version 450
                layout(push_constant, std430) uniform Fill { vec4 color; } fill;
                layout(location = 0) out vec4 result;
                void main() { result = fill.color; }
                """), "shader");
            _pipeline = Require(CreatePipeline(_shader), "pipeline");
            _sampleShader = Require(CreateShader("""
                #version 450
                layout(set = 0, binding = 0) uniform sampler2D source;
                layout(push_constant, std430) uniform Fill { vec4 color; vec4 rect; vec4 uv; } fill;
                layout(location = 0) out vec4 result;
                void main() {
                    vec2 point = (gl_FragCoord.xy - fill.rect.xy) / fill.rect.zw;
                    result = fill.color * texture(source, mix(fill.uv.xy, fill.uv.zw, point));
                }
                """), "sample shader");
            _samplePipeline = Require(CreatePipeline(_sampleShader), "sample pipeline");
            using var sampler = new RDSamplerState
            {
                MinFilter = SamplerFilter.Linear,
                MagFilter = SamplerFilter.Linear,
                RepeatU = SamplerRepeatMode.ClampToEdge,
                RepeatV = SamplerRepeatMode.ClampToEdge,
            };
            _sampler = Require(device.SamplerCreate(sampler), "sampler");
            texture.TextureRdRid = _attachment;
            return texture;
        }
        catch
        {
            texture.Dispose();
            FreeResources();
            throw;
        }
    }

    private static Rid Require(Rid rid, string resource) => rid.IsValid
        ? rid : throw new InvalidOperationException($"Godot could not create the browser {resource}.");

    private SourceBinding CreateSource(BrowserSource source)
    {
        using var format = new RDTextureFormat
        {
            Format = DataFormat.R8G8B8A8Unorm,
            Width = (uint)source.Width,
            Height = (uint)source.Height,
            UsageBits = TextureUsageBits.SamplingBit | TextureUsageBits.CanUpdateBit,
        };
        using var view = new RDTextureView();
        var texture = Require(device.TextureCreate(format, view), "source texture");
        try
        {
            if (device.TextureUpdate(texture, 0, source.Rgba.Span) != Error.Ok)
            {
                throw new InvalidOperationException("Godot could not upload the browser source.");
            }

            using var uniform = new RDUniform { UniformType = UniformType.SamplerWithTexture, Binding = 0 };
            uniform.AddId(_sampler);
            uniform.AddId(texture);
            var set = Require(device.UniformSetCreate([uniform], _sampleShader, 0), "source uniform set");
            return new SourceBinding(texture, set);
        }
        catch
        {
            device.FreeRid(texture);
            throw;
        }
    }

    private Rid CreateShader(string fragment)
    {
        // A single triangle covers the attachment. The scissor selects each integer rectangle.
        using var source = new RDShaderSource
        {
            SourceVertex = """
                #version 450
                void main() {
                    vec2 corners[3] = vec2[](vec2(-1,-1), vec2(3,-1), vec2(-1,3));
                    gl_Position = vec4(corners[gl_VertexIndex], 0, 1);
                }
                """,
            SourceFragment = fragment,
        };
        using var code = device.ShaderCompileSpirVFromSource(source);
        if (code.CompileErrorVertex.Length != 0 || code.CompileErrorFragment.Length != 0)
        {
            throw new InvalidOperationException($"Browser shader: {code.CompileErrorVertex}{code.CompileErrorFragment}");
        }

        return device.ShaderCreateFromSpirV(code);
    }

    private Rid CreatePipeline(Rid shader)
    {
        using var rasterization = new RDPipelineRasterizationState();
        using var multisample = new RDPipelineMultisampleState();
        using var depth = new RDPipelineDepthStencilState();
        using var blend = new RDPipelineColorBlendStateAttachment
        {
            EnableBlend = true,
            SrcColorBlendFactor = BlendFactor.SrcAlpha,
            SrcAlphaBlendFactor = BlendFactor.One,
            DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
            DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
        };
        using var colors = new RDPipelineColorBlendState { Attachments = [blend] };
        return device.RenderPipelineCreate(shader, device.FramebufferGetFormat(_framebuffer), -1,
            RenderPrimitive.Triangles, rasterization, multisample, depth, colors);
    }

    internal ValueTask DrawAsync(Texture2Drd texture, ReadOnlyMemory<BrowserFill> fills) =>
        OnRenderThreadAsync(() => Draw(fills.Span));

    private void Draw(ReadOnlySpan<BrowserFill> fills)
    {
        // RenderingDevice forbids texture updates while recording a draw list.
        _sources.Prepare(fills, CreateSource);
        ReadOnlySpan<Color> clear = [ToColor(fills[0])];
        long list = device.DrawListBegin(_framebuffer, DrawFlags.ClearColor0, clear, 1, 0, null, 0);
        if (list < 0)
        {
            throw new InvalidOperationException("Godot could not begin the browser draw list.");
        }

        try
        {
            Rid pipeline = default;
            Span<Vector4> constants = stackalloc Vector4[3];
            foreach (ref readonly var fill in fills[1..])
            {
                var next = fill.Source is null ? _pipeline : _samplePipeline;
                if (pipeline != next)
                {
                    device.DrawListBindRenderPipeline(list, next);
                    pipeline = next;
                }

                device.DrawListEnableScissor(list, new Rect2(fill.X, fill.Y, fill.Width, fill.Height));
                var color = ToColor(fill);
                constants[0] = new Vector4(color.R, color.G, color.B, color.A);
                if (fill.Source is { } source)
                {
                    device.DrawListBindUniformSet(list, _sources[source].UniformSet, 0);
                    constants[1] = new Vector4(fill.X, fill.Y, fill.Width, fill.Height);
                    constants[2] = new Vector4(fill.U0, fill.V0, fill.U1, fill.V1);
                }

                var bytes = MemoryMarshal.AsBytes(fill.Source is null ? constants[..1] : constants);
                device.DrawListSetPushConstant(list, bytes, (uint)bytes.Length);
                device.DrawListDraw(list, false, 1, 3);
            }
        }
        finally
        {
            device.DrawListEnd();
        }

        static Color ToColor(BrowserFill fill) => Color.Color8(fill.R, fill.G, fill.B, fill.A);
    }

    internal ValueTask ReleaseAsync(Texture2Drd texture)
    {
        // Changing the binding notifies canvas nodes on the caller's thread.
        texture.TextureRdRid = default;
        texture.Dispose();
        return OnRenderThreadAsync(FreeResources);
    }

    private void FreeResources()
    {
        _sources.Dispose();
        Free(_sampler);
        Free(_samplePipeline);
        Free(_sampleShader);
        Free(_pipeline);
        Free(_shader);
        Free(_framebuffer);
        Free(_attachment);

        void Free(Rid rid)
        {
            if (rid.IsValid)
            {
                device.FreeRid(rid);
            }
        }
    }
}
