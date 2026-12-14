using System.Text.Json;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: gen-entities <html-entities.json> <NamedCharacterReferences.cs>");
    return 2;
}

using var entities = JsonDocument.Parse(File.ReadAllText(args[0]));
var longest = entities.RootElement.EnumerateObject().MaxBy(static entity => entity.Name.Length).Name[1..];
using var output = new StreamWriter(args[1]);

output.WriteLine("using System.Collections.Frozen;");
output.WriteLine();
output.WriteLine("namespace Starling.Html.Tokenizer;");
output.WriteLine();
output.WriteLine("/// <summary>WHATWG HTML named character-reference table.</summary>");
output.WriteLine("public static class NamedCharacterReferences");
output.WriteLine("{");
output.WriteLine("    public readonly record struct Match(int Length, int CodePoint1, int? CodePoint2);");
output.WriteLine();
output.WriteLine($$"""
    // The longest name is "{{longest}}" including its semicolon.
    internal const int MaxNameLength = {{longest.Length}};

    public static Match? FindLongest(ReadOnlySpan<char> input)
    {
        for (int length = Math.Min(input.Length, MaxNameLength); length > 0; length--)
        {
            if (ByName.TryGetValue(input[..length], out var match))
            {
                return match;
            }
        }
        return null;
    }

    internal static ReadOnlySpan<(string Name, int Cp1, int? Cp2)> Entries => Table;

    private static readonly (string Name, int Cp1, int? Cp2)[] Table =
    [
""");

foreach (var entity in entities.RootElement.EnumerateObject()
             .OrderBy(e => e.Name[1..], StringComparer.Ordinal))
{
    var name = Escape(entity.Name[1..]);
    var codepoints = entity.Value.GetProperty("codepoints").EnumerateArray()
        .Select(v => v.GetInt32()).ToArray();
    var cp2 = codepoints.Length == 1 ? "null" : $"0x{codepoints[1]:X}";
    output.WriteLine($"        (\"{name}\", 0x{codepoints[0]:X}, {cp2}),");
}

output.WriteLine("""
    ];

    private static readonly FrozenDictionary<string, Match>.AlternateLookup<ReadOnlySpan<char>> ByName =
        Table.ToFrozenDictionary(static entry => entry.Name,
            static entry => new Match(entry.Name.Length, entry.Cp1, entry.Cp2), StringComparer.Ordinal)
            .GetAlternateLookup<ReadOnlySpan<char>>();
}
""");
return 0;

static string Escape(string value)
    => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);
