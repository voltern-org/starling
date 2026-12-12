// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Starling.Paint.Vello;

namespace Starling.Paint;

internal static class InstalledFonts
{
    internal sealed record Entry(SfntFaces.Names Names, FontFaceHandle Handle);

    private static readonly Lazy<FrozenDictionary<string, FontFaceHandle[]>> s_embedded = new(() => Group(Embedded()));
    private static readonly Lazy<Entry[]> s_system = new(() => Discover(SystemFiles()));
    private static readonly Lazy<FrozenDictionary<string, FontFaceHandle[]>> s_families = new(() => Group(SystemFaces));

    public const string LastResortFamily = "Open Sans";
    public static Entry[] SystemFaces => s_system.Value;

    public static bool TryGetFaces(string name, out FontFaceHandle[] faces) =>
        s_embedded.Value.TryGetValue(name, out faces!) || s_families.Value.TryGetValue(name, out faces!);

    public static IEnumerable<FontFaceHandle> AnyFaces() => s_embedded.Value.Values.SelectMany(static faces => faces);

    internal static FrozenDictionary<string, FontFaceHandle[]> Group(IEnumerable<Entry> entries) =>
        entries.GroupBy(static entry => entry.Names.Family, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(static group => group.Key, static group => group.Select(static entry => entry.Handle).ToArray(), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<Entry> Embedded()
    {
        var assembly = typeof(InstalledFonts).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            FontSource source;
            try
            {
                source = FontSource.Decode(bytes);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            yield return new Entry(source.Description.Names, FontFaceHandle.FromSource(source.Description.Traits, null, source));
        }
    }

    private static IEnumerable<string> SystemFiles()
    {
        if (OperatingSystem.IsMacCatalyst())
        {
            return MacCatalystFonts.Files();
        }

        var pointer = VelloNative.FontFiles(out var length);
        return length == 0 ? [] : Marshal.PtrToStringUTF8(pointer, checked((int)length)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    internal static Entry[] Discover(IEnumerable<string> files)
    {
        var result = new List<Entry>();
        foreach (var path in files)
        {
            // Apple's last-resort font maps entire scripts to one placeholder.
            if (Path.GetFileName(path).Equals("LastResort.otf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var file = File.OpenRead(path);
                var collection = file.ReadByte() == 't' && file.ReadByte() == 't' && file.ReadByte() == 'c' && file.ReadByte() == 'f';
                var faces = SfntFaces.ReadFaces(file);
                for (var i = 0; i < faces.Length; i++)
                {
                    if (faces[i] is { } face)
                    {
                        result.Add(new Entry(face.Names, FontFaceHandle.FromFile(face, path, collection ? i : null)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file may disappear between discovery and first use.
            }
        }

        return [.. result];
    }
}
