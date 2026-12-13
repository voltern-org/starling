using System.Collections.Concurrent;
using Starling.Common.Image;
using Starling.Layout.Text;

namespace Starling.Paint.Backend;

internal enum PaintBackendKind
{
    ImageSharp,
    ImageSharpWebGpu,
    NeutralStub,
}

/// <summary>
/// Reads <c>STARLING_PAINT_BACKEND</c> once and dispenses the matching paint
/// backend and text measurer so layout and raster never disagree within a
/// single render.
/// <para>
/// The default is the ImageSharp.Drawing CPU rasterizer (equivalent to
/// <c>STARLING_PAINT_BACKEND=imagesharp</c>). The WebGPU target
/// (<c>STARLING_PAINT_BACKEND=imagesharp-webgpu</c>) is opt-in.
/// Any other non-empty value is rejected loudly rather than silently falling
/// back, so a typo in an Aspire manifest or CI matrix surfaces immediately.
/// </para>
/// </summary>
internal static class PaintBackendSelector
{
    private const string EnvVar = "STARLING_PAINT_BACKEND";

    private static readonly Lazy<PaintBackendKind> _selected = new(ReadEnv);

    internal static PaintBackendKind Selected => _selected.Value;

#if STARLING_CPU_ONLY
    private static PaintBackendKind ReadEnv() => PaintBackendKind.ImageSharp;
#else
    private static PaintBackendKind ReadEnv() => Parse(Environment.GetEnvironmentVariable(EnvVar));
#endif

    internal static PaintBackendKind Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PaintBackendKind.ImageSharp;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "imagesharp" => PaintBackendKind.ImageSharp,
            "imagesharp-webgpu" or "imagesharp-gpu" => PaintBackendKind.ImageSharpWebGpu,
            "neutral-stub" => PaintBackendKind.NeutralStub,
            _ => throw new InvalidOperationException(
                $"{EnvVar}='{raw}' is not a recognised paint backend. Allowed values: 'imagesharp', 'imagesharp-webgpu'."),
        };
    }

    /// <summary>The factory for the currently-selected backend kind.</summary>
    internal static IPaintBackendFactory Factory => FactoryFor(Selected);

    /// <summary>Single registration point: map each backend kind to its factory.
    /// A non-ImageSharp backend adds an arm here.</summary>
    private static readonly ConcurrentDictionary<PaintBackendKind, IPaintBackendFactory> Registered = new();

    /// <summary>Register an externally-provided backend factory (a non-ImageSharp
    /// backend living in its own assembly). This is the plug-in point a second
    /// renderer uses; the registered factory takes precedence for its kind.</summary>
    internal static void RegisterFactory(IPaintBackendFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Registered[factory.Kind] = factory;
    }

    /// <summary>Single registration point: map each backend kind to its factory.</summary>
    internal static IPaintBackendFactory FactoryFor(PaintBackendKind kind)
    {
        if (Registered.TryGetValue(kind, out var registered))
        {
            return registered;
        }

        return kind switch
        {
            PaintBackendKind.ImageSharp => new ImageSharpPaintBackendFactory(useWebGpu: false),
            PaintBackendKind.ImageSharpWebGpu => new ImageSharpPaintBackendFactory(useWebGpu: true),
            _ => throw new InvalidOperationException(
                $"No paint backend registered for {kind}. A non-ImageSharp backend must call RegisterFactory."),
        };
    }

    internal static IRenderDevice<BitmapView> CreateStandaloneDevice(RenderServices services, FontResolver fonts,
        Func<FontFaceRegistry?, PaintCaches> cachesFor)
        => Selected == PaintBackendKind.ImageSharp
            ? services.CreateBitmapDevice()
            : Factory.CreateBitmapDevice(fonts, cachesFor);

    internal static ITextMeasurer CreateMeasurer(FontResolver fonts, FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        return Factory.CreateMeasurer(fonts, webFonts);
    }
}
