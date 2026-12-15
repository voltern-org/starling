// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Text;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Workers;

/// <summary>The file that holds the activated service workers of one registry: each
/// registration with its navigation preload state, its last update check time and its active worker's script
/// resource, imported scripts and module scripts. A write
/// replaces the whole file through a temporary file, so a crash leaves the old or the new content.</summary>
internal sealed class ServiceWorkerRegistryFile(string path)
{
    private const int Magic = 0x53575247;
    private const int Version = 4;

    private const int CheckTimeVersion = 3;
    private const int PreloadVersion = 2;
    private const int FirstVersion = 1;

    /// <summary>The registrations with an activated worker. A missing, unreadable or
    /// unknown file has none, and an entry whose key does not match its scope is skipped.</summary>
    public List<ServiceWorkerRegistrationRecord> Read()
    {
        var registrations = new List<ServiceWorkerRegistrationRecord>();
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (reader.ReadInt32() != Magic)
            {
                return registrations;
            }

            var version = reader.ReadInt32();
            if (version is < FirstVersion or > Version)
            {
                return registrations;
            }

            for (var count = reader.ReadInt32(); count > 0; count--)
            {
                var key = reader.ReadString();
                var scope = ParseUrl(reader.ReadString());
                var updateViaCache = ReadEnum<ServiceWorkerUpdateViaCache>(reader);
                var preloadEnabled = version >= PreloadVersion && reader.ReadBoolean();
                var preloadHeaderValue = version >= PreloadVersion ? reader.ReadString() : "true";
                DateTimeOffset? lastUpdateCheck = version >= CheckTimeVersion && reader.ReadBoolean()
                    ? new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero)
                    : null;
                var scriptUrl = ParseUrl(reader.ReadString());
                var isModule = reader.ReadBoolean();
                var source = reader.ReadString();
                var policies = ImmutableArray.CreateBuilder<ContentSecurityPolicy>();
                for (var policyCount = reader.ReadInt32(); policyCount > 0; policyCount--)
                {
                    var serialized = reader.ReadString();
                    policies.Add(ContentSecurityPolicy.Parse(serialized, ReadEnum<CspDisposition>(reader), ReadEnum<CspSource>(reader)));
                }

                var worker = new ServiceWorkerRecord(scriptUrl, isModule, source, policies.ToImmutable()) { State = ServiceWorkerState.Activated };
                for (var importCount = reader.ReadInt32(); importCount > 0; importCount--)
                {
                    worker.ImportedScripts[reader.ReadString()] = reader.ReadString();
                }

                for (var moduleCount = version >= PreloadVersion ? reader.ReadInt32() : 0; moduleCount > 0; moduleCount--)
                {
                    worker.ModuleScripts[reader.ReadString()] = reader.ReadString();
                }

                if (version >= Version)
                {
                    worker.HandlesFetch = reader.ReadBoolean();
                    worker.Routes = ReadRoutes(reader, scriptUrl);
                }

                // A key is rebuilt from the scope, so a file never grants another key's registration.
                if (StorageKey.For(Url.Origin.Of(scope), scope) is { } storageKey && storageKey.Serialize() == key)
                {
                    registrations.Add(new ServiceWorkerRegistrationRecord(storageKey, scope, updateViaCache)
                    {
                        Active = worker,
                        NavigationPreloadEnabled = preloadEnabled,
                        NavigationPreloadHeaderValue = preloadHeaderValue,
                        LastUpdateCheckTime = lastUpdateCheck,
                    });
                }
            }

            return registrations;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Replaces the file with the registrations whose active worker is <paramref name="workers"/>' entry.</summary>
    /// <exception cref="IOException">The write failed; the file keeps its old content.</exception>
    public void Write(IReadOnlyList<(ServiceWorkerRegistrationRecord Registration, ServiceWorkerRecord Active)> workers)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(workers.Count);
            foreach (var (registration, active) in workers)
            {
                writer.Write(registration.StorageKey.Serialize());
                writer.Write(registration.ScopeUrl.ToString());
                writer.Write((int)registration.UpdateViaCache);
                writer.Write(registration.NavigationPreloadEnabled);
                writer.Write(registration.NavigationPreloadHeaderValue);
                writer.Write(registration.LastUpdateCheckTime.HasValue);
                if (registration.LastUpdateCheckTime is { } lastUpdateCheck)
                {
                    writer.Write(lastUpdateCheck.UtcTicks);
                }

                writer.Write(active.ScriptUrl.ToString());
                writer.Write(active.IsModule);
                writer.Write(active.Source);
                writer.Write(active.Policies.Length);
                foreach (var policy in active.Policies)
                {
                    writer.Write(policy.Serialized);
                    writer.Write((int)policy.Disposition);
                    writer.Write((int)policy.Source);
                }

                var imports = active.ImportedScripts.ToArray();
                writer.Write(imports.Length);
                foreach (var (url, script) in imports)
                {
                    writer.Write(url);
                    writer.Write(script);
                }

                var modules = active.ModuleScripts.ToArray();
                writer.Write(modules.Length);
                foreach (var (url, script) in modules)
                {
                    writer.Write(url);
                    writer.Write(script);
                }

                writer.Write(active.HandlesFetch);
                writer.Write(active.Routes.Length);
                foreach (var route in active.Routes)
                {
                    WriteCondition(writer, route.Condition);
                    writer.Write(route.Source switch
                    {
                        RouteSource.Network => "network",
                        RouteSource.FetchEvent => "fetch-event",
                        RouteSource.Race => "race-network-and-fetch-handler",
                        RouteSource.Cache { Name: null } => "cache",
                        RouteSource.Cache => "named-cache",
                        _ => throw new InvalidDataException(),
                    });
                    if (route.Source is RouteSource.Cache { Name: { } name })
                    {
                        writer.Write(name);
                    }
                }
            }
        }

        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temporary, buffer.ToArray());
            File.Move(temporary, path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static void WriteCondition(BinaryWriter writer, RouteCondition condition)
    {
        switch (condition)
        {
            case RouteCondition.Not not:
                writer.Write("not");
                WriteCondition(writer, not.Inner);
                break;
            case RouteCondition.Or or:
                writer.Write("or");
                writer.Write(or.Alternatives.Length);
                foreach (var inner in or.Alternatives)
                {
                    WriteCondition(writer, inner);
                }

                break;
            case RouteCondition.Request request:
                writer.Write("request");
                writer.Write(request.UrlPattern is not null);
                if (request.UrlPattern is { Pattern: var pattern })
                {
                    WriteString(pattern.BaseUrl);
                    WriteString(pattern.Protocol);
                    WriteString(pattern.Username);
                    WriteString(pattern.Password);
                    WriteString(pattern.Hostname);
                    WriteString(pattern.Port);
                    WriteString(pattern.Pathname);
                    WriteString(pattern.Search);
                    WriteString(pattern.Hash);
                }

                writer.Write(request.Method ?? "");
                writer.Write(request.Mode is { } mode ? FetchKeywords.Of(mode) : "");
                WriteString(request.Destination);
                writer.Write(request.Running.HasValue);
                if (request.Running is { } running)
                {
                    writer.Write(running);
                }

                break;
        }

        void WriteString(string? value)
        {
            writer.Write(value is not null);
            if (value is not null)
            {
                writer.Write(value);
            }
        }
    }

    private static ImmutableArray<ServiceWorkerRoute> ReadRoutes(BinaryReader reader, StarlingUrl scriptUrl)
    {
        string? ReadString() => reader.ReadBoolean() ? reader.ReadString() : null;

        var remaining = RouteCondition.CountLimit;
        RouteCondition ReadCondition(int depth)
        {
            if (depth == 0 || --remaining == 0)
            {
                throw new InvalidDataException();
            }

            switch (reader.ReadString())
            {
                case "not":
                    return new RouteCondition.Not(ReadCondition(depth - 1));
                case "or":
                    var choices = ImmutableArray.CreateBuilder<RouteCondition>();
                    for (int i = reader.ReadInt32(); i > 0; i--)
                    {
                        choices.Add(ReadCondition(depth - 1));
                    }

                    return new RouteCondition.Or(choices.ToImmutable());
                case "request":
                    var pattern = reader.ReadBoolean() ? Url.RouteUrlPattern.Parse(new Url.UrlPatternInit
                    {
                        BaseUrl = ReadString(),
                        Protocol = ReadString(),
                        Username = ReadString(),
                        Password = ReadString(),
                        Hostname = ReadString(),
                        Port = ReadString(),
                        Pathname = ReadString(),
                        Search = ReadString(),
                        Hash = ReadString(),
                    }, scriptUrl) ?? throw new InvalidDataException() : null;
                    var method = reader.ReadString();
                    var mode = reader.ReadString();
                    return new RouteCondition.Request
                    {
                        UrlPattern = pattern,
                        Method = method.Length == 0 ? null : method,
                        Mode = mode.Length == 0 ? null : FetchKeywords.TryParse(mode, out RequestMode parsed)
                            ? parsed : throw new InvalidDataException(),
                        Destination = ReadString(),
                        Running = reader.ReadBoolean() ? reader.ReadBoolean() : null,
                    };
                default:
                    throw new InvalidDataException();
            }
        }

        var routes = ImmutableArray.CreateBuilder<ServiceWorkerRoute>();
        for (int count = reader.ReadInt32(); count > 0; count--)
        {
            var condition = ReadCondition(RouteCondition.MaxDepth);
            RouteSource source = reader.ReadString() switch
            {
                "network" => new RouteSource.Network(),
                "fetch-event" => new RouteSource.FetchEvent(),
                "race-network-and-fetch-handler" => new RouteSource.Race(),
                "cache" => new RouteSource.Cache(null),
                "named-cache" => new RouteSource.Cache(reader.ReadString()),
                _ => throw new InvalidDataException(),
            };
            routes.Add(new ServiceWorkerRoute(condition, source));
        }

        return routes.ToImmutable();
    }

    private static T ReadEnum<T>(BinaryReader reader)
        where T : struct, Enum
    {
        var value = (T)(object)reader.ReadInt32();
        return Enum.IsDefined(value) ? value : throw new InvalidDataException($"The registry file holds an unknown {typeof(T).Name}.");
    }

    private static StarlingUrl ParseUrl(string text)
    {
        var parsed = global::Starling.Url.UrlParser.Parse(text);
        return parsed.IsOk ? parsed.Value : throw new InvalidDataException($"The registry file holds an invalid URL: {text}");
    }
}
