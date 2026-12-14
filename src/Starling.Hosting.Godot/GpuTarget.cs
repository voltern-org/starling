// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Godot;
using Starling.Engine;
using static Godot.RenderingDevice;

namespace Starling.Hosting.Godot;

internal sealed class GpuTarget(RenderingDevice device) : IBrowserGpuPass<GpuTarget.SourceBinding>
{
    internal sealed record SourceBinding(Rid Texture, Rid UniformSet);

    private BrowserGpuRenderer<SourceBinding>? _renderer;
    private long _list = -1;

    public void Release(SourceBinding binding)
    {
        device.FreeRid(binding.UniformSet);
        device.FreeRid(binding.Texture);
    }

    private Rid _attachment;
    private Rid _framebuffer;
    private Rid _shader;
    private Rid _pipeline;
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
            _shader = Require(CreateShader(), "shader");
            _pipeline = Require(CreatePipeline(_shader), "pipeline");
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

    public SourceBinding Upload(BrowserSource source)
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
            var set = Require(device.UniformSetCreate([uniform], _shader, 0), "source uniform set");
            return new SourceBinding(texture, set);
        }
        catch
        {
            device.FreeRid(texture);
            throw;
        }
    }

    private Rid CreateShader()
    {
        using var source = new RDShaderSource
        {
            SourceVertex = BrowserQuad.VertexShader,
            SourceFragment = BrowserQuad.FragmentShader,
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
        OnRenderThreadAsync(() => (_renderer ??= new(this)).Render(fills.Span, linear: false));

    public void Begin(in BrowserQuad clear)
    {
        var tint = clear.Tint;
        ReadOnlySpan<Color> colors = [new(tint.X, tint.Y, tint.Z, tint.W)];
        _list = device.DrawListBegin(_framebuffer, DrawFlags.ClearColor0, colors, 1, 0, null, 0);
        if (_list < 0)
        {
            throw new InvalidOperationException("Godot could not begin the browser draw list.");
        }

        device.DrawListBindRenderPipeline(_list, _pipeline);
    }

    public void Draw(SourceBinding source, in BrowserQuad quad)
    {
        var rect = quad.Bounds;
        device.DrawListEnableScissor(_list, new Rect2(rect.X, rect.Y, rect.Z, rect.W));
        device.DrawListBindUniformSet(_list, source.UniformSet, 0);
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<BrowserQuad>(in quad));
        device.DrawListSetPushConstant(_list, bytes, (uint)bytes.Length);
        device.DrawListDraw(_list, false, 1, 3);
    }

    public void End()
    {
        if (_list >= 0)
        {
            device.DrawListEnd();
            _list = -1;
        }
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
        _renderer?.Dispose();
        Free(_sampler);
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
