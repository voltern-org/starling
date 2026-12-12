using System.Collections.Concurrent;
using Starling.Layout.Text;

namespace Starling.Paint.Backend;

internal enum PaintBackendKind
{
    VelloCpu,
    NeutralStub,
}

/// <summary>
/// Reads <c>STARLING_PAINT_BACKEND</c> once and dispenses the matching paint
/// backend and text measurer so layout and raster never disagree within a
/// single render.
/// <para>
/// Any other non-empty value is rejected loudly rather than silently falling
/// back, so a typo in an Aspire manifest or CI matrix surfaces immediately.
/// </para>
/// </summary>
internal static class PaintBackendSelector
{
    private const string EnvVar = "STARLING_PAINT_BACKEND";

    private static readonly Lazy<PaintBackendKind> _selected = new(ReadEnv);

    internal static PaintBackendKind Selected => _selected.Value;

    private static PaintBackendKind ReadEnv() => Parse(Environment.GetEnvironmentVariable(EnvVar));

    internal static PaintBackendKind Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PaintBackendKind.VelloCpu;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "vello-cpu" => PaintBackendKind.VelloCpu,
            "neutral-stub" => PaintBackendKind.NeutralStub,
            _ => throw new InvalidOperationException(
                $"{EnvVar}='{raw}' is not a recognised paint backend. Allowed values: 'vello-cpu'."),
        };
    }

    /// <summary>The factory for the currently-selected backend kind.</summary>
    internal static IPaintBackendFactory Factory => FactoryFor(Selected);

    /// <summary>Single registration point: map each backend kind to its factory.
    /// A non-VelloCpu backend adds an arm here.</summary>
    private static readonly ConcurrentDictionary<PaintBackendKind, IPaintBackendFactory> Registered = new();

    /// <summary>Register an externally-provided backend factory (a non-VelloCpu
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
            PaintBackendKind.VelloCpu => new VelloPaintBackendFactory(),
            _ => throw new InvalidOperationException(
                $"No paint backend registered for {kind}. A non-VelloCpu backend must call RegisterFactory."),
        };
    }

    internal static IPaintBackend Create(FontResolver fonts, FontFaceRegistry? webFonts, PaintCaches caches)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        return Factory.CreateBackend(fonts, webFonts, caches);
    }

    internal static ITextMeasurer CreateMeasurer(FontResolver fonts, FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        return Factory.CreateMeasurer(fonts, webFonts);
    }
}
