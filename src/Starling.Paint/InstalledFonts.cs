// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Starling.Paint;

internal static class InstalledFonts
{
    public const string LastResortFamily = "Open Sans";

    private static readonly Lazy<Catalog> s_embedded = new(LoadEmbedded);
    private static readonly Lazy<Catalog> s_system = new(LoadSystem);

    public static bool TryGetFaces(string name, [NotNullWhen(true)] out FontFaceHandle[]? faces) =>
        s_embedded.Value.Families.TryGetValue(name, out faces) || s_system.Value.Families.TryGetValue(name, out faces);

    public static FontFaceHandle? Local(string name) => s_system.Value.LocalNames.GetValueOrDefault(name);

    public static IEnumerable<FontFaceHandle> AnyFaces() => s_embedded.Value.Families.Values.SelectMany(static faces => faces);

    public static FontFaceHandle[][] FallbackFamilies => s_system.Value.FallbackFamilies;

    private sealed class Catalog
    {
        public FrozenDictionary<string, FontFaceHandle[]> Families { get; }
        public FrozenDictionary<string, FontFaceHandle> LocalNames { get; }
        public FontFaceHandle[][] FallbackFamilies { get; }

        public Catalog(Dictionary<string, List<FontFaceHandle>> families, Dictionary<string, FontFaceHandle> localNames)
        {
            Families = families.ToFrozenDictionary(
                static pair => pair.Key, static pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            LocalNames = localNames.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

            // Sorting localized family names can change the collection's default Han glyphs.
            FallbackFamilies = families.Keys.OrderBy(static name => name switch
                {
                    ".SF Arabic" or "Hiragino Sans GB" or "Segoe UI" or "Roboto" or "Noto Sans" => 0,
                    "Geeza Pro" or "Arial" or "DejaVu Sans" or "Helvetica Neue" => 1,
                    _ => 2,
                })
                .Select(name => Families[name]).ToArray();
        }
    }

    private static void Add(Dictionary<string, List<FontFaceHandle>> families, SfntFaces.Entry entry, FontFaceHandle face)
    {
        foreach (var name in entry.Families)
        {
            if (!families.TryGetValue(name, out var faces))
            {
                faces = [];
                families.Add(name, faces);
            }

            faces.Add(face);
        }
    }

    private static Catalog LoadEmbedded()
    {
        var families = new Dictionary<string, List<FontFaceHandle>>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(InstalledFonts).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var resource = assembly.GetManifestResourceStream(name);
            if (resource is null)
            {
                continue;
            }

            var bytes = new byte[resource.Length];
            resource.ReadExactly(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            foreach (var entry in SfntFaces.Discover(stream))
            {
                Add(families, entry, new FontFaceHandle(entry.Face, new(() => BloodFonts.Valid(bytes) ? bytes : null), entry.Cmap));
            }
        }

        return new Catalog(families, []);
    }

    private static Catalog LoadSystem()
    {
        var families = new Dictionary<string, List<FontFaceHandle>>(StringComparer.OrdinalIgnoreCase);
        var localNames = new Dictionary<string, FontFaceHandle>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var directory in Directories())
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*", options).Order(StringComparer.Ordinal))
                {
                    var extension = Path.GetExtension(path);
                    if (Path.GetFileName(path).Equals("LastResort.otf", StringComparison.OrdinalIgnoreCase)
                        || !(extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase)
                            || extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otc", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    try
                    {
                        using var file = File.OpenRead(path);
                        foreach (var entry in SfntFaces.Discover(file))
                        {
                            var index = entry.CollectionIndex;
                            var face = new FontFaceHandle(entry.Face, new(() => LoadFile(path, index)), entry.Cmap);
                            Add(families, entry, face);
                            foreach (var name in entry.LocalNames)
                            {
                                localNames.TryAdd(name, face);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Other files in the same directory can still supply the face.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sandboxed hosts may only have access to bundled fonts.
            }
        }

        return new Catalog(families, localNames);
    }

    private static byte[]? LoadFile(string path, int? index)
    {
        try
        {
            byte[]? bytes;
            if (index is { } face)
            {
                using var file = File.OpenRead(path);
                bytes = SfntFaces.ExtractCollectionFace(file, face);
            }
            else
            {
                bytes = File.ReadAllBytes(path);
            }

            return bytes is not null && BloodFonts.Valid(bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Directories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            yield return "/System/Library/Fonts";
            yield return "/Library/Fonts";
            yield return Path.Combine(home, "Library", "Fonts");
        }
        else if (OperatingSystem.IsAndroid())
        {
            yield return "/system/fonts";
            yield return "/product/fonts";
        }
        else
        {
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Combine(home, ".fonts");
            yield return Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), "fonts");
        }
    }
}
