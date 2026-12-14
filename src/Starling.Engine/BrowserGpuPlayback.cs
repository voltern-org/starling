// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.ExceptionServices;
using Starling.Common.Image;

namespace Starling.Engine;

/// <summary>Immutable after compilation. Borrowed until the host finishes submission.</summary>
public sealed class BrowserGpuFrame
{
    /// <summary>Check the shared allocation limit before creating the host output.</summary>
    public static void ValidateSize(int width, int height) => BrowserGpuCompiler.CheckSize(width, height);

    internal BrowserGpuFrame(ImageExtent extent)
    {
        Width = extent.Width;
        Height = extent.Height;
    }

    public int Width { get; }
    public int Height { get; }
    internal List<ImageExtent> Targets { get; } = [];
    internal List<BrowserSource> Sources { get; } = [];
    internal List<Pass> Passes { get; } = [];

    internal sealed record Pass(int Target, Vector4? Clear)
    {
        internal List<Draw> Draws { get; } = [];
    }

    // Slot zero is the output. Positive slots are scratch targets, negative slots immutable sources.
    internal readonly record struct Draw(BrowserGpuPipeline Pipeline, int First, int Second, Vector4[] Parameters);
}

/// <summary>One per browser and device generation. Call only on the ordered device queue.</summary>
public sealed class BrowserGpuPlayback<T>(IBrowserGpuDevice<T> device) : IDisposable
{
    private readonly Dictionary<BrowserSource, T> _sources = [];
    private readonly List<(ImageExtent Size, T Texture)> _targets = [];
    private bool _failed;
    private bool _disposed;

    public void Render(BrowserGpuFrame frame, T output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        int limit = device.MaxTextureSize;
        if (frame.Width > limit || frame.Height > limit ||
            frame.Targets.Exists(size => size.Width > limit || size.Height > limit) ||
            frame.Sources.Exists(source => source.Width > limit || source.Height > limit))
        {
            throw new NotSupportedException($"The graphics device supports at most {limit} pixels per axis.");
        }

        // A failed command list may have discarded uploads as well as draws.
        bool invalidate = _failed;
        _failed = true;
        if (invalidate)
        {
            Clear();
        }

        Prepare(frame);
        foreach (var pass in frame.Passes)
        {
            try
            {
                device.Begin(pass.Target == 0 ? output : _targets[pass.Target - 1].Texture, pass.Clear);
                foreach (var draw in pass.Draws)
                {
                    device.Draw(draw.Pipeline, Resolve(draw.First), Resolve(draw.Second), draw.Parameters);
                }
            }
            finally
            {
                device.End();
            }
        }

        _failed = false;

        T Resolve(int slot) => slot < 0 ? _sources[frame.Sources[~slot]] : slot == 0 ? output : _targets[slot - 1].Texture;
    }

    private void Prepare(BrowserGpuFrame frame)
    {
        var visible = new HashSet<BrowserSource>(frame.Sources);
        foreach (var (source, texture) in _sources)
        {
            if (!visible.Contains(source))
            {
                _sources.Remove(source);
                device.Release(texture);
            }
        }

        // Retire mismatches before allocation, so even a complete change stays within the frame budget.
        int keep = 0;
        while (keep < _targets.Count && keep < frame.Targets.Count && _targets[keep].Size == frame.Targets[keep])
        {
            keep++;
        }

        while (_targets.Count > keep)
        {
            var texture = _targets[^1].Texture;
            _targets.RemoveAt(_targets.Count - 1);
            device.Release(texture);
        }

        foreach (var source in frame.Sources)
        {
            if (!_sources.ContainsKey(source))
            {
                _sources.Add(source, device.Upload(source.ForSampling()));
            }
        }

        while (_targets.Count < frame.Targets.Count)
        {
            var size = frame.Targets[_targets.Count];
            _targets.Add((size, device.CreateTarget(size.Width, size.Height)));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
    }

    private void Clear()
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var texture in _sources.Values)
        {
            Release(texture);
        }

        _sources.Clear();
        foreach (var target in _targets)
        {
            Release(target.Texture);
        }

        _targets.Clear();
        failure?.Throw();

        void Release(T texture)
        {
            try
            {
                device.Release(texture);
            }
            catch (Exception error)
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }
    }
}
