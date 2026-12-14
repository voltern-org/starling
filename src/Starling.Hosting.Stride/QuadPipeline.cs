// SPDX-License-Identifier: Apache-2.0
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Shaders;

namespace Starling.Hosting.Stride;

internal sealed class QuadPipeline : IDisposable
{
    private readonly Effect _effect;
    private readonly EffectInstance _quad;
    private readonly MutablePipelineState _pipeline;
    private readonly ObjectParameterKey<Texture>? _first;
    private readonly ObjectParameterKey<Texture>? _second;
    private readonly ValueParameterKey<Vector4>?[] _parameters = new ValueParameterKey<Vector4>?[8];

    public QuadPipeline(GraphicsDevice device, string name, BlendStateDescription blendState)
    {
        using var stream = typeof(QuadPipeline).Assembly.GetManifestResourceStream(name)!;
        _effect = new Effect(device, EffectBytecode.FromStream(stream));
        try
        {
            _quad = new EffectInstance(_effect);
            _first = TextureSlot("Group");
            _second = TextureSlot("Mask");
            for (var i = 0; i < _parameters.Length; i++)
            {
                var key = ParameterKeys.NewValue<Vector4>(name: $"CompositeQuad.P{i}");
                if (_effect.HasParameter(key))
                {
                    _parameters[i] = key;
                }
            }

            _quad.UpdateEffect(device);
            // GraphicsContext.DrawQuad replaces the blend state with Stride's default.
            _pipeline = new MutablePipelineState(device);
            _pipeline.State.SetDefaults();
            _pipeline.State.InputElements = PrimitiveQuad.VertexDeclaration.CreateInputElements();
            _pipeline.State.PrimitiveType = PrimitiveQuad.PrimitiveType;
            _pipeline.State.RootSignature = _quad.RootSignature;
            _pipeline.State.EffectBytecode = _effect.Bytecode;
            _pipeline.State.BlendState = blendState;
            _pipeline.State.DepthStencilState = DepthStencilStates.None;
            _pipeline.State.RasterizerState.ScissorTestEnable = true;
        }
        catch
        {
            _quad?.Dispose();
            _effect.Dispose();
            throw;
        }

        ObjectParameterKey<Texture>? TextureSlot(string slot)
        {
            var sampler = ParameterKeys.NewObject<SamplerState>(name: $"CompositeQuad.{slot}Sampler");
            if (_effect.HasParameter(sampler))
            {
                _quad.Parameters.Set(sampler, device.SamplerStates.LinearClamp);
            }

            var texture = ParameterKeys.NewObject<Texture>(name: $"CompositeQuad.{slot}Texture");
            return _effect.HasParameter(texture) ? texture : null;
        }
    }

    public void Bind(CommandList commands)
    {
        _pipeline.State.Output.CaptureState(commands);
        _pipeline.Update();
        commands.SetPipelineState(_pipeline.CurrentState);
    }

    public void Draw(GraphicsContext context, Texture first, Texture second, ReadOnlySpan<System.Numerics.Vector4> parameters)
    {
        var rect = parameters[0];
        context.CommandList.SetViewport(new Viewport(rect.X, rect.Y, rect.Z, rect.W));
        if (_first is not null)
        {
            _quad.Parameters.Set(_first, first);
        }

        if (_second is not null)
        {
            _quad.Parameters.Set(_second, second);
        }

        for (var i = 0; i < _parameters.Length; i++)
        {
            if (_parameters[i] is { } key)
            {
                var value = parameters[i];
                _quad.Parameters.Set(key, new Vector4(value.X, value.Y, value.Z, value.W));
            }
        }

        _quad.Apply(context);
        context.CommandList.DrawQuad();
    }

    public void ConvertOutput(GraphicsContext context, Texture source)
    {
        _quad.Parameters.Set(_first!, source);
        _quad.Apply(context);
        context.CommandList.DrawQuad();
    }

    public void Dispose()
    {
        _quad.Dispose();
        _effect.Dispose();
    }
}
