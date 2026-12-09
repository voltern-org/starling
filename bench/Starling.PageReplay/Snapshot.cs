// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Starling.PageReplay;

/// <summary>What a snapshot folder holds: how the page was captured and every response it got.</summary>
internal sealed record SnapshotManifest
{
    public const int CurrentFormatVersion = 1;

    public required int FormatVersion { get; init; }

    public required string Url { get; init; }

    public required DateTimeOffset CapturedAt { get; init; }

    /// <summary>The page time the recording ran for, in seconds.</summary>
    public required double RecordSeconds { get; init; }

    public required CaptureSettings Settings { get; init; }

    public required List<RecordedResponse> Responses { get; init; }

    /// <summary>The requests that the recorder answered itself and did not send.</summary>
    public required List<LocalAnswer> LocalAnswers { get; init; }

    /// <summary>The requests that got no response during the recording.</summary>
    public required List<FailedRequest> FailedRequests { get; init; }
}

/// <summary>The settings that decide which resources a page requests.</summary>
internal sealed record CaptureSettings
{
    public required int ViewportWidth { get; init; }

    public required int ViewportHeight { get; init; }

    public required double DeviceScaleFactor { get; init; }

    public required string UserAgent { get; init; }

    public required IReadOnlyList<string> Languages { get; init; }

    public required string ColorScheme { get; init; }
}

internal enum ResponseSource
{
    Unknown = 0,

    /// <summary>The page requested it during the recorded load.</summary>
    Record,

    /// <summary>A replay requested it, and <c>fill</c> fetched it later.</summary>
    Fill,
}

internal sealed record RecordedResponse
{
    public required int Sequence { get; init; }

    public required ResponseSource Source { get; init; }

    /// <summary>The page time, in milliseconds, of the frame that ran when the response body ended. Zero
    /// before the first frame. Null for a response that <c>fill</c> fetched.</summary>
    public required long? PageTimeMs { get; init; }

    public required string Method { get; init; }

    public required string Url { get; init; }

    /// <summary>The request's <c>Origin</c> header, or null when it sent none. A server can answer a CORS
    /// request and a no-CORS request for one URL with different headers.</summary>
    public required string? RequestOrigin { get; init; }

    public required int Status { get; init; }

    public required string ReasonPhrase { get; init; }

    public required string HttpVersion { get; init; }

    public required string? ContentType { get; init; }

    /// <summary>The length of the body after content decoding.</summary>
    public required long ByteLength { get; init; }

    /// <summary>The lowercase hexadecimal SHA-256 of the body after content decoding. The body is the file
    /// of this name in <c>bodies</c>.</summary>
    public required string Sha256 { get; init; }

    public required List<HeaderLine> Headers { get; init; }

    public required List<HeaderLine> ContentHeaders { get; init; }
}

internal sealed record HeaderLine(string Name, string Value);

internal sealed record LocalAnswer(string Method, string Url, long PageTimeMs, long RequestBytes);

internal sealed record FailedRequest(string Method, string Url, long PageTimeMs, string Error);

/// <summary>A request that a replay could not answer, with the headers <c>fill</c> needs to fetch it.</summary>
internal sealed record UnrecordedRequest(string Method, string Url)
{
    public string? Origin { get; init; }

    public string? Accept { get; init; }

    public string? Referer { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SnapshotManifest))]
[JsonSerializable(typeof(RunSummary))]
[JsonSerializable(typeof(List<UnrecordedRequest>))]
internal sealed partial class ReplayJson : JsonSerializerContext;

/// <summary>A snapshot folder: <c>manifest.json</c> and one file per distinct body in <c>bodies</c>.</summary>
internal sealed class Snapshot
{
    private const string ManifestName = "manifest.json";
    private const string BodiesName = "bodies";

    private readonly Dictionary<string, byte[]> _bodies;

    private Snapshot(SnapshotManifest manifest, Dictionary<string, byte[]> bodies)
    {
        Manifest = manifest;
        _bodies = bodies;
    }

    public SnapshotManifest Manifest { get; }

    public byte[] Body(RecordedResponse response) => _bodies[response.Sha256];

    public static bool Exists(string directory) => File.Exists(Path.Combine(directory, ManifestName));

    public static SnapshotManifest ReadManifest(string directory)
    {
        var path = Path.Combine(directory, ManifestName);
        using var stream = File.OpenRead(path);
        var manifest = JsonSerializer.Deserialize(stream, ReplayJson.Default.SnapshotManifest)
            ?? throw new InvalidDataException($"{path} holds no manifest.");
        if (manifest.FormatVersion != SnapshotManifest.CurrentFormatVersion)
        {
            throw new InvalidDataException($"{path} has format {manifest.FormatVersion}; this tool reads format {SnapshotManifest.CurrentFormatVersion}.");
        }

        return manifest;
    }

    public static void WriteManifest(string directory, SnapshotManifest manifest)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ManifestName);
        var temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, manifest, ReplayJson.Default.SnapshotManifest);
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Stores <paramref name="body"/> under its hash and returns the hash.</summary>
    public static string WriteBody(string directory, byte[] body)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(body));
        var bodies = Path.Combine(directory, BodiesName);
        Directory.CreateDirectory(bodies);
        var path = Path.Combine(bodies, hash);
        if (!File.Exists(path))
        {
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temporary, body);
            File.Move(temporary, path, overwrite: true);
        }

        return hash;
    }

    /// <summary>Reads the manifest and every body, and checks each body against its recorded length and
    /// hash.</summary>
    /// <exception cref="InvalidDataException">A body is missing or differs from the manifest.</exception>
    public static Snapshot Load(string directory)
    {
        var manifest = ReadManifest(directory);
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var problems = Verify(directory, manifest, bodies);
        if (problems.Count > 0)
        {
            throw new InvalidDataException($"{directory} does not match its manifest: {problems[0]} ({problems.Count} problems).");
        }

        return new Snapshot(manifest, bodies);
    }

    /// <summary>Checks each response's body file against its recorded length and hash, and returns one line
    /// per difference.</summary>
    public static List<string> Verify(string directory, SnapshotManifest manifest, Dictionary<string, byte[]> bodies)
    {
        var problems = new List<string>();
        foreach (var response in manifest.Responses)
        {
            if (bodies.ContainsKey(response.Sha256))
            {
                continue;
            }

            var path = Path.Combine(directory, BodiesName, response.Sha256);
            if (!File.Exists(path))
            {
                problems.Add($"missing body {response.Sha256} for {response.Method} {response.Url}");
                continue;
            }

            var body = File.ReadAllBytes(path);
            var hash = Convert.ToHexStringLower(SHA256.HashData(body));
            if (hash != response.Sha256)
            {
                problems.Add($"body {response.Sha256} for {response.Method} {response.Url} hashes to {hash}");
                continue;
            }

            if (body.LongLength != response.ByteLength)
            {
                problems.Add($"body {response.Sha256} for {response.Method} {response.Url} is {body.LongLength} bytes, not {response.ByteLength}");
                continue;
            }

            bodies[response.Sha256] = body;
        }

        return problems;
    }
}
