// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Js.Hosting;

/// <summary>The WebGPU <c>GPU</c> object of a <c>navigator</c>. Starling has no
/// adapter that meets the WebGPU adapter capability guarantees, so
/// <c>requestAdapter()</c> always resolves with null.</summary>
public sealed class Gpu
{
    public WgslLanguageFeatures WgslLanguageFeatures { get; } = new();
}

/// <summary>The WGSL language extensions that the adapters support. Starling
/// compiles no WGSL, so the set is empty.</summary>
public sealed class WgslLanguageFeatures;

/// <summary>The base of the WebGPU error types. The interface has no constructor.</summary>
public abstract class GpuError(string message)
{
    public string Message { get; } = message;
}

public sealed class GpuValidationError(string message) : GpuError(message);

public sealed class GpuOutOfMemoryError(string message) : GpuError(message);

public sealed class GpuInternalError(string message) : GpuError(message);

public sealed class GpuUncapturedErrorEvent(string type, EventInit init, GpuError error) : Event(type, init)
{
    public GpuError Error { get; } = error;
}
