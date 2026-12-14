// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Engine;

/// <summary>One ordered graphics queue. Complete or order all prior reads before reuse or retirement.</summary>
public interface IBrowserGpuHost<TTexture> : IAsyncDisposable where TTexture : class
{
    TTexture Texture { get; }
    bool IsLost { get; }
    /// <summary>Reject calls from the wrong thread before touching any resources.</summary>
    void VerifyAccess() { }
    ValueTask SubmitAsync(BrowserGpuFrame frame);
    /// <summary>Replace the texture and playback resources after draining previous work.</summary>
    ValueTask ResetAsync(int width, int height);
}

/// <summary>Bind Starling's generated pipelines with linear clamp sampling and premultiplied source-over.</summary>
public interface IBrowserGpuDevice<T>
{
    int MaxTextureSize { get; }
    T Upload(BrowserSource source);
    T CreateTarget(int width, int height);
    /// <summary>Retire only after the last queued use.</summary>
    void Release(T resource);
    /// <summary>Null loads existing pixels. Otherwise clear to the given premultiplied value.</summary>
    void Begin(T target, Vector4? clear);
    /// <summary>Bind the selected pipeline for this draw. Only the first vector (pixel rectangle) is host-visible.</summary>
    void Draw(BrowserGpuPipeline pipeline, T first, T second, ReadOnlySpan<Vector4> parameters);
    /// <summary>Close even a partially started pass and transition to sampling.</summary>
    void End();
}
