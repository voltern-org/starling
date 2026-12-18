// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.Workers;

/// <summary>A worker's <c>navigator</c> (HTML §10.3.3). It reports the same
/// identity as its page's <see cref="WindowNavigator"/>, and holds no page state.</summary>
public sealed class WorkerNavigator
{
    public WorkerNavigator(WindowNavigator page, StorageShelf? shelf)
    {
        ArgumentNullException.ThrowIfNull(page);
        UserAgent = page.UserAgent;
        AppCodeName = page.AppCodeName;
        AppName = page.AppName;
        AppVersion = page.AppVersion;
        Platform = page.Platform;
        Product = page.Product;
        Language = page.Language;
        Languages = page.Languages;
        OnLine = page.OnLine;
        HardwareConcurrency = page.HardwareConcurrency;
        Storage = new StorageManager(shelf);
    }

    public WorkerNavigator(WorkerNavigator owner, StorageShelf? shelf)
    {
        ArgumentNullException.ThrowIfNull(owner);
        UserAgent = owner.UserAgent;
        AppCodeName = owner.AppCodeName;
        AppName = owner.AppName;
        AppVersion = owner.AppVersion;
        Platform = owner.Platform;
        Product = owner.Product;
        Language = owner.Language;
        Languages = owner.Languages;
        OnLine = owner.OnLine;
        HardwareConcurrency = owner.HardwareConcurrency;
        Storage = new StorageManager(shelf);
    }

    public string UserAgent { get; }
    public string AppCodeName { get; }
    public string AppName { get; }
    public string AppVersion { get; }
    public string Platform { get; }
    public string Product { get; }
    public string Language { get; }
    public IReadOnlyList<string> Languages { get; }
    public bool OnLine { get; }
    public int HardwareConcurrency { get; }
    public Gpu Gpu { get; } = new();

    public MediaCapabilities MediaCapabilities { get; } = new();

    public StorageManager Storage { get; }
}
