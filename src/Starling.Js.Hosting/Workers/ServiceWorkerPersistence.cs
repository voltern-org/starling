// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting.Workers;

/// <summary>Where an engine keeps its service worker registrations.</summary>
public abstract record ServiceWorkerPersistence
{
    private ServiceWorkerPersistence()
    {
    }

    /// <summary>Registrations live in memory and end with the engine.</summary>
    public sealed record InMemory : ServiceWorkerPersistence;

    /// <summary>Each registration with an activated worker, and that worker's scripts, is also
    /// written under <paramref name="Path"/>. A later engine with the same path starts with
    /// those registrations. One engine at a time may use a directory.</summary>
    public sealed record Directory(string Path) : ServiceWorkerPersistence;
}
