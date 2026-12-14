// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Godot;
using Starling.Engine;
using Starling.Paint;
using Vector4 = System.Numerics.Vector4;
using static Godot.RenderingDevice;

namespace Starling.Hosting.Godot;

internal sealed class GpuTarget : IBrowserGpuDevice<Rid>, IAsyncDisposable
{
    private const DataFormat Format = DataFormat.R8G8B8A8Unorm;
    private const TextureUsageBits TargetUsage = TextureUsageBits.SamplingBit | TextureUsageBits.ColorAttachmentBit;
    private const TextureUsageBits SourceUsage = TextureUsageBits.SamplingBit | TextureUsageBits.CanUpdateBit;
    private const int PushBytes = 128;

    private readonly RenderingDevice _device;
    private readonly BrowserGpuPlayback<Rid> _playback;
    private readonly Dictionary<Rid, (Rid Framebuffer, Rect2 Bounds)> _targets = [];
    private readonly Dictionary<(Rid Shader, Rid First, Rid Second), Rid> _sets = [];
    private readonly HashSet<(Rid Shader, Rid First, Rid Second)> _used = [];
    private Rect2 _bounds;
    private long _list = -1;
    private readonly Rid _attachment;
    private readonly (Rid Shader, Rid Pipeline)[] _pipelines;
    private Rid _boundPipeline;
    private readonly Rid _sampler;
    private volatile bool _lost;

    internal Texture2Drd Texture { get; } = new();
    internal bool IsLost => _lost || !GodotObject.IsInstanceValid(_device) || !GodotObject.IsInstanceValid(Texture) ||
        Texture.TextureRdRid != _attachment;
    public int MaxTextureSize { get; }

    private GpuTarget(RenderingDevice device, int width, int height)
    {
        _device = device;
        MaxTextureSize = checked((int)device.LimitGet(Limit.MaxTextureSize2D));
        _playback = new BrowserGpuPlayback<Rid>(this);
        var pipelines = Enum.GetValues<BrowserGpuPipeline>();
        _pipelines = new (Rid, Rid)[pipelines.Length];
        try
        {
            if (!device.TextureIsFormatSupportedForUsage(Format, TargetUsage) ||
                !device.TextureIsFormatSupportedForUsage(Format, SourceUsage) ||
                device.LimitGet(Limit.MaxPushConstantSize) < PushBytes)
            {
                throw new NotSupportedException("Browser playback requires RGBA8 uploads, render targets and 128-byte push constants.");
            }

            _attachment = CreateTarget(width, height);
            foreach (var pipeline in pipelines)
            {
                ref var resources = ref _pipelines[(int)pipeline];
                resources.Shader = Require(CreateShader(pipeline), "shader");
                resources.Pipeline = Require(CreatePipeline(resources.Shader), "pipeline");
            }

            using var sampler = new RDSamplerState
            {
                MinFilter = SamplerFilter.Linear,
                MagFilter = SamplerFilter.Linear,
                RepeatU = SamplerRepeatMode.ClampToEdge,
                RepeatV = SamplerRepeatMode.ClampToEdge,
            };
            _sampler = Require(device.SamplerCreate(sampler), "sampler");
            Texture.TextureRdRid = _attachment;
        }
        catch
        {
            Texture.Dispose();
            FreeResources();
            throw;
        }
    }

    internal static async Task<GpuTarget> CreateAsync(int width, int height)
    {
        GpuTarget target = null!;
        await OnRenderThreadAsync(() =>
        {
            var device = RenderingServer.GetRenderingDevice()
                ?? throw new NotSupportedException("GPU browser textures require Godot's Forward+ or Mobile renderer.");
            target = new GpuTarget(device, width, height);
        });
        return target;
    }

    private static ValueTask OnRenderThreadAsync(Action action)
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

    private Rid CreateTexture(int width, int height, TextureUsageBits usage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxTextureSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxTextureSize);

        using var description = new RDTextureFormat
        {
            Format = Format,
            Width = (uint)width,
            Height = (uint)height,
            UsageBits = usage,
        };
        if (!_attachment.IsValid)
        {
            // Texture2DRD also creates an sRGB sampling view of the output.
            description.AddShareableFormat(Format);
            description.AddShareableFormat(DataFormat.R8G8B8A8Srgb);
        }

        using var view = new RDTextureView();
        return Require(_device.TextureCreate(description, view), "texture");
    }

    public Rid CreateTarget(int width, int height)
    {
        var texture = CreateTexture(width, height, TargetUsage);
        try
        {
            var framebuffer = Require(_device.FramebufferCreate([texture]), "framebuffer");
            _targets.Add(texture, (framebuffer, new Rect2(0, 0, width, height)));
            return texture;
        }
        catch
        {
            _device.FreeRid(texture);
            throw;
        }
    }

    private static Rid Require(Rid rid, string resource) => rid.IsValid
        ? rid : throw new InvalidOperationException($"Godot could not create the browser {resource}.");

    public Rid Upload(BrowserSource source)
    {
        var texture = CreateTexture(source.Width, source.Height, SourceUsage);
        try
        {
            if (_device.TextureUpdate(texture, 0, source.Rgba.Span) != Error.Ok)
            {
                throw new InvalidOperationException("Godot could not upload the browser source.");
            }

            return texture;
        }
        catch
        {
            _device.FreeRid(texture);
            throw;
        }
    }

    public void Release(Rid resource)
    {
        if (!GodotObject.IsInstanceValid(_device))
        {
            return;
        }

        if (_targets.Remove(resource, out var target) && _device.FramebufferIsValid(target.Framebuffer))
        {
            _device.FreeRid(target.Framebuffer);
        }

        if (_device.TextureIsValid(resource))
        {
            _device.FreeRid(resource);
        }
    }

    private Rid CreateShader(BrowserGpuPipeline pipeline)
    {
        using var source = new RDShaderSource
        {
            SourceVertex = BrowserGpuShaders.Vertex,
            SourceFragment = BrowserGpuShaders.Fragment(pipeline),
        };
        using var code = _device.ShaderCompileSpirVFromSource(source);
        if (code.CompileErrorVertex.Length != 0 || code.CompileErrorFragment.Length != 0)
        {
            throw new InvalidOperationException($"Browser {pipeline} shader: {code.CompileErrorVertex}{code.CompileErrorFragment}");
        }

        return _device.ShaderCreateFromSpirV(code);
    }

    private Rid CreatePipeline(Rid shader)
    {
        using var rasterization = new RDPipelineRasterizationState();
        using var multisample = new RDPipelineMultisampleState();
        using var depth = new RDPipelineDepthStencilState();
        using var blend = new RDPipelineColorBlendStateAttachment
        {
            EnableBlend = true,
            SrcColorBlendFactor = BlendFactor.One,
            SrcAlphaBlendFactor = BlendFactor.One,
            DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
            DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
        };
        using var colors = new RDPipelineColorBlendState { Attachments = [blend] };
        return _device.RenderPipelineCreate(shader, _device.FramebufferGetFormat(_targets[_attachment].Framebuffer), -1,
            RenderPrimitive.Triangles, rasterization, multisample, depth, colors);
    }

    internal ValueTask SubmitAsync(BrowserGpuFrame frame) => OnRenderThreadAsync(() =>
    {
        if (IsLost || RenderingServer.GetRenderingDevice() != _device || !_device.TextureIsValid(_attachment))
        {
            _lost = true;
            throw new RenderDeviceLostException("Godot lost the browser rendering device or output.");
        }

        foreach (var resources in _pipelines)
        {
            if (!_device.RenderPipelineIsValid(resources.Pipeline))
            {
                _lost = true;
                throw new RenderDeviceLostException("Godot lost a browser render pipeline.");
            }
        }

        var size = _targets[_attachment].Bounds.Size;
        if (size.X != frame.Width || size.Y != frame.Height)
        {
            throw new InvalidOperationException("The browser frame does not match the Godot texture size.");
        }

        _used.Clear();
        try
        {
            _playback.Render(frame, _attachment);
        }
        finally
        {
            // The same live textures can form different pairs on each frame.
            foreach (var (key, set) in _sets)
            {
                if (!_used.Contains(key))
                {
                    _sets.Remove(key);
                    if (_device.UniformSetIsValid(set))
                    {
                        _device.FreeRid(set);
                    }
                }
            }
        }
    });

    public void Begin(Rid target, Vector4? clear)
    {
        var (framebuffer, bounds) = _targets[target];
        _bounds = bounds;
        ReadOnlySpan<Color> colors = clear is { } tint ? [new(tint.X, tint.Y, tint.Z, tint.W)] : [];
        var flags = clear.HasValue ? DrawFlags.ClearColor0 : DrawFlags.DefaultAll;
        _list = _device.DrawListBegin(framebuffer, flags, colors, 1, 0, null, 0);
        if (_list < 0)
        {
            throw new InvalidOperationException("Godot could not begin the browser draw list.");
        }

        _boundPipeline = default;
    }

    public void Draw(BrowserGpuPipeline pipeline, Rid first, Rid second, ReadOnlySpan<Vector4> parameters)
    {
        var bytes = MemoryMarshal.AsBytes(parameters);
        ArgumentOutOfRangeException.ThrowIfNotEqual(bytes.Length, PushBytes, nameof(parameters));
        var p = parameters[0];
        var rect = _bounds.Intersection(new Rect2(p.X, p.Y, p.Z, p.W));
        if (!rect.HasArea())
        {
            return;
        }

        var (shader, renderPipeline) = _pipelines[(int)pipeline];
        if (_boundPipeline != renderPipeline)
        {
            _device.DrawListBindRenderPipeline(_list, renderPipeline);
            _boundPipeline = renderPipeline;
        }

        var key = (shader, first, second);
        _used.Add(key);
        if (!_sets.TryGetValue(key, out var set))
        {
            using var a = Bind(first, 0);
            using var b = Bind(second, 1);
            set = Require(_device.UniformSetCreate([a, b], shader, 0), "uniform set");
            _sets.Add(key, set);
        }

        _device.DrawListEnableScissor(_list, rect);
        _device.DrawListBindUniformSet(_list, set, 0);
        _device.DrawListSetPushConstant(_list, bytes, PushBytes);
        _device.DrawListDraw(_list, false, 1, 3);
    }

    private RDUniform Bind(Rid texture, int binding)
    {
        var uniform = new RDUniform { UniformType = UniformType.SamplerWithTexture, Binding = binding };
        uniform.AddId(_sampler);
        uniform.AddId(texture);
        return uniform;
    }

    public void End()
    {
        if (_list >= 0)
        {
            _device.DrawListEnd();
            _list = -1;
        }
    }

    public ValueTask DisposeAsync()
    {
        // Changing the binding notifies canvas nodes on the caller's thread.
        if (GodotObject.IsInstanceValid(Texture))
        {
            Texture.TextureRdRid = default;
            Texture.Dispose();
        }

        return OnRenderThreadAsync(FreeResources);
    }

    private void FreeResources()
    {
        try
        {
            _playback.Dispose();
        }
        finally
        {
            if (GodotObject.IsInstanceValid(_device))
            {
                foreach (var set in _sets.Values)
                {
                    if (_device.UniformSetIsValid(set))
                    {
                        _device.FreeRid(set);
                    }
                }

                Free(_sampler);
                foreach (var (shader, pipeline) in _pipelines)
                {
                    Free(pipeline);
                    Free(shader);
                }

                if (_attachment.IsValid)
                {
                    Release(_attachment);
                }
            }
        }

        void Free(Rid rid)
        {
            if (rid.IsValid)
            {
                _device.FreeRid(rid);
            }
        }
    }
}
