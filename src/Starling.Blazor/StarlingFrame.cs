// SPDX-License-Identifier: Apache-2.0
namespace Starling.Blazor;

/// <summary>A snapshot that remains valid after the page session closes.</summary>
public sealed record StarlingFrame(string? Title, string PngDataUrl)
{
    private readonly Lazy<string> png = new(() => PngDataUrl);

    internal StarlingFrame(string? title, Func<string> encode) : this(title, string.Empty)
    {
        png = new(encode);
    }

    /// <summary>Encodes the snapshot on first access.</summary>
    public string PngDataUrl
    {
        get => png.Value;
        init => png = new(() => value);
    }

    public bool Equals(StarlingFrame? other) => ReferenceEquals(this, other) ||
        (other is not null && Title == other.Title && PngDataUrl == other.PngDataUrl);

    public override int GetHashCode() => HashCode.Combine(Title, PngDataUrl);
}
