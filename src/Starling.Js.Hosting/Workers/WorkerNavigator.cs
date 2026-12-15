// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.Workers;

/// <summary>A worker's <c>navigator</c> (HTML §10.3.3). It reports the same
/// identity as its page's <see cref="WindowNavigator"/>, and holds no page state.
/// <paramref name="shelf"/> is the worker's storage shelf; null when it has no storage key.</summary>
public sealed class WorkerNavigator(WindowNavigator page, StorageShelf? shelf)
{
    public string UserAgent { get; } = page.UserAgent;
    public string AppCodeName { get; } = page.AppCodeName;
    public string AppName { get; } = page.AppName;
    public string AppVersion { get; } = page.AppVersion;
    public string Platform { get; } = page.Platform;
    public string Product { get; } = page.Product;
    public string Language { get; } = page.Language;
    public IReadOnlyList<string> Languages { get; } = page.Languages;
    public bool OnLine { get; } = page.OnLine;
    public int HardwareConcurrency { get; } = page.HardwareConcurrency;
    public Gpu Gpu { get; } = new();

    public MediaCapabilities MediaCapabilities { get; } = new();

    public StorageManager Storage { get; } = new(shelf);
}
