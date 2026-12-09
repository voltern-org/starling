// SPDX-License-Identifier: Apache-2.0
using System.IO.Compression;
using System.Text.Json;

namespace Starling.Wasm.Tests.Core30;

internal static class Fixtures
{
    public static readonly string ArchivePath = Path.Combine(AppContext.BaseDirectory, "wasm", "core-3.0", "Core30.zip");
    public static readonly byte[] Spectest = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "wasm", "core-3.0", "spectest.wasm"));
    private static readonly Dictionary<string, byte[]> Files = Load();

    private static Dictionary<string, byte[]> Load()
    {
        using var archive = ZipFile.OpenRead(ArchivePath);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var input = entry.Open();
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            files.Add(entry.FullName, buffer.ToArray());
        }
        return files;
    }

    public static IEnumerable<string> Scripts => Files.Keys
        .Where(name => name.EndsWith(".json", StringComparison.Ordinal))
        .Select(name => Path.ChangeExtension(name, ".wast"))
        .Order(StringComparer.Ordinal);

    public static ReadOnlyMemory<byte> Read(string name) => Files[name];
    public static ReadOnlyMemory<byte> ReadModule(string script, string file)
    {
        // Zip entry paths use forward slashes on every operating system.
        string directory = script[..(script.LastIndexOf('/') + 1)];
        return Read(directory + file);
    }

    public static JsonDocument Open(string script) => JsonDocument.Parse(Read(Path.ChangeExtension(script, ".json")));
    public static bool IsText(JsonElement command) => command.TryGetProperty("module_type", out var type)
        && type.GetString() == "text" && !command.TryGetProperty("binary_filename", out _);
}
