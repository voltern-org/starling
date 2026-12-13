// SPDX-License-Identifier: Apache-2.0
namespace Starling.Blazor;

/// <summary>A snapshot that remains valid after the page session closes.</summary>
/// <param name="Title">The document title, or null if the page has no title.</param>
/// <param name="PngDataUrl">A PNG data URL suitable for an image or download link.</param>
public sealed record StarlingFrame(string? Title, string PngDataUrl);
