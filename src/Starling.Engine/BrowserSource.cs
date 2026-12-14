// SPDX-License-Identifier: Apache-2.0
using System.Runtime.ExceptionServices;
using Starling.Common.Image;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>Immutable RGBA8 source. Upload bytes unchanged. The shader determines the alpha representation.</summary>
public sealed class BrowserSource
{
    internal static BrowserSource White { get; } = new();

    private BrowserSource()
    {
        Width = Height = 1;
        Rgba = new byte[] { 255, 255, 255, 255 };
    }

    internal BrowserSource(DecodedImage image)
    {
        Version = image.Version;
        Width = image.Width;
        Height = image.Height;
        // A decoded image can return its storage to a pool as soon as the plan retires.
        Rgba = image.Pixels.ToArray();
    }

    internal BrowserSource(int width, int height, byte[] rgba)
    {
        Width = width;
        Height = height;
        Rgba = rgba;
    }

    // Premultiply before bilinear filtering. Glyph masks instead carry coverage in alpha alone.
    internal BrowserSource ForSampling()
    {
        if (Version == null)
        {
            return this;
        }

        var bytes = Rgba.Span;
        byte[]? copy = null;
        for (int i = 3; i < bytes.Length; i += 4)
        {
            int alpha = bytes[i];
            if (alpha == 255)
            {
                continue;
            }

            copy ??= bytes.ToArray();
            for (int j = i - 3; j < i; j++)
            {
                copy[j] = (byte)((bytes[j] * alpha + 127) / 255);
            }
        }

        return copy == null ? this : new BrowserSource(Width, Height, copy);
    }

    internal BrowserSource(PositionedMask mask)
    {
        Coverage = mask.Coverage;
        Width = mask.Width;
        Height = mask.Height;
        var pixels = new byte[checked(Coverage.Length * 4)];
        pixels.AsSpan().Fill(255);
        var values = Coverage.Span;
        for (var i = 0; i < values.Length; i++)
        {
            pixels[4 * i + 3] = (byte)Math.Clamp((int)(values[i] * 255 + 0.5f), 0, 255);
        }

        Rgba = pixels;
    }

    internal ImageVersion? Version { get; }
    internal ReadOnlyMemory<float> Coverage { get; }
    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<byte> Rgba { get; }
}

/// <summary>Graphics-thread cache for one browser. Release must respect the framework's in-flight draws.</summary>
public sealed class BrowserSourceCache<T>(Action<T> release) : IDisposable
{
    private readonly Dictionary<BrowserSource, T> _textures = [];
    private readonly HashSet<BrowserSource> _visible = [];

    public T this[BrowserSource source] => _textures[source];

    /// <summary>Retire unused sources and upload new ones before binding the destination.</summary>
    public void Prepare(ReadOnlySpan<BrowserFill> fills, Func<BrowserSource, T> create)
    {
        _visible.Clear();
        foreach (ref readonly var fill in fills)
        {
            if (fill.Source is { } source)
            {
                _visible.Add(source);
            }
        }

        foreach (var (source, texture) in _textures)
        {
            if (!_visible.Contains(source))
            {
                _textures.Remove(source);
                release(texture);
            }
        }

        foreach (var source in _visible)
        {
            if (!_textures.ContainsKey(source))
            {
                _textures.Add(source, create(source));
            }
        }
    }

    public void Dispose()
    {
        _visible.Clear();
        ExceptionDispatchInfo? failure = null;
        foreach (var (source, texture) in _textures)
        {
            // A device can report an error after it has already freed the handle.
            _textures.Remove(source);
            try
            {
                release(texture);
            }
            catch (Exception error)
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }

        failure?.Throw();
    }
}
