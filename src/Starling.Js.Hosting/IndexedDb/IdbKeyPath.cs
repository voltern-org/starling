// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Dom;

namespace Starling.Js.Hosting.IndexedDb;

/// <summary>A valid key path (IndexedDB §2.5): one string, or a non-empty
/// list of strings. Each string is empty or identifiers joined by periods.</summary>
public abstract class IdbKeyPath
{
    private IdbKeyPath() { }

    public sealed class Single : IdbKeyPath
    {
        internal Single(string path) => Path = path;

        public string Path { get; }
    }

    public sealed class Sequence : IdbKeyPath
    {
        internal Sequence(IReadOnlyList<string> paths) => Paths = paths;

        public IReadOnlyList<string> Paths { get; }
    }

    /// <summary>Validates a string key path. Throws a <c>SyntaxError</c> when it is not valid.</summary>
    public static IdbKeyPath FromString(string path) =>
        IsValid(path) ? new Single(path) : throw InvalidPath();

    /// <summary>Validates a sequence key path. Throws a <c>SyntaxError</c> when it
    /// is empty or holds a string that is not valid.</summary>
    public static IdbKeyPath FromSequence(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            throw InvalidPath();
        }

        var copy = new string[paths.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            var path = paths[i];
            if (!IsValid(path))
            {
                throw InvalidPath();
            }

            copy[i] = path;
        }

        return new Sequence(copy);
    }

    private static DomException InvalidPath() => DomException.Create("SyntaxError", "The key path is not valid.");

    private static bool IsValid(string path)
    {
        if (path.Length == 0)
        {
            return true;
        }

        var text = path.AsSpan();
        foreach (var range in text.Split('.'))
        {
            if (!IsIdentifierName(text[range]))
            {
                return false;
            }
        }

        return true;
    }

    // ECMAScript IdentifierName with literal code points only.
    private static bool IsIdentifierName(ReadOnlySpan<char> identifier)
    {
        if (identifier.Length == 0)
        {
            return false;
        }

        var first = true;
        foreach (var rune in identifier.EnumerateRunes())
        {
            if (!(first ? IsIdentifierStart(rune) : IsIdentifierPart(rune)))
            {
                return false;
            }

            first = false;
        }

        return true;
    }

    private static bool IsIdentifierStart(Rune rune) =>
        rune.Value is '$' or '_'
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.LetterNumber;

    private static bool IsIdentifierPart(Rune rune) =>
        IsIdentifierStart(rune)
        || rune.Value is 0x200C or 0x200D
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;

    /// <summary>IndexedDB §7.1 "evaluate a key path on a value". Null means failure.</summary>
    public SerializedValue? Evaluate(SerializedValue value)
    {
        if (this is Single single)
        {
            return EvaluatePath(value, single.Path);
        }

        var paths = ((Sequence)this).Paths;
        var result = new SerializedValue.Array((uint)paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            if (EvaluatePath(value, paths[i]) is not { } item)
            {
                return null;
            }

            result.Properties.Add(i.ToString(CultureInfo.InvariantCulture), item);
        }

        return result;
    }

    private static SerializedValue? EvaluatePath(SerializedValue value, string path)
    {
        if (path.Length == 0)
        {
            return value;
        }

        var text = path.AsSpan();
        foreach (var range in text.Split('.'))
        {
            var identifier = text[range];
            SerializedValue? next = value switch
            {
                SerializedValue.Text t when identifier is "length" => new SerializedValue.Number(t.Value.Length),
                SerializedValue.Array array when identifier is "length" => new SerializedValue.Number(array.Length),
                SerializedValue.Blob blob when identifier is "size" => new SerializedValue.Number(blob.Bytes.Length),
                SerializedValue.Blob blob when identifier is "type" => new SerializedValue.Text(blob.Type),
                SerializedValue.File file when identifier is "size" => new SerializedValue.Number(file.Bytes.Length),
                SerializedValue.File file when identifier is "type" => new SerializedValue.Text(file.Type),
                SerializedValue.File file when identifier is "name" => new SerializedValue.Text(file.Name),
                SerializedValue.File file when identifier is "lastModified" => new SerializedValue.Number(file.LastModified),
                _ => OwnProperty(value, identifier),
            };
            if (next is null or SerializedValue.Undefined)
            {
                return null;
            }

            value = next;
        }

        return value;
    }

    private static SerializedValue? OwnProperty(SerializedValue value, ReadOnlySpan<char> identifier)
    {
        return value is SerializedValue.Object or SerializedValue.Array
            && Properties(value).GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(identifier, out var entry)
                ? entry : null;
    }

    /// <summary>IndexedDB §7.1 "extract a key from a value using a key path".</summary>
    public IdbExtraction Extract(SerializedValue value, bool multiEntry = false)
    {
        if (Evaluate(value) is not { } evaluated)
        {
            return IdbExtraction.Missing.Instance;
        }

        var key = multiEntry ? IdbValueKeys.ToMultiEntryKey(evaluated) : IdbValueKeys.ToKey(evaluated);
        return key is null ? IdbExtraction.Invalid.Instance : new IdbExtraction.Found(key);
    }

    /// <summary>IndexedDB §7.2 "check that a key could be injected into a value".
    /// Only a string key path can be used with a key generator.</summary>
    internal static bool CanInject(SerializedValue value, string path)
    {
        var rest = path.AsSpan();
        int dot;
        while ((dot = rest.IndexOf('.')) >= 0)
        {
            var identifier = rest[..dot];
            rest = rest[(dot + 1)..];
            if (value is not (SerializedValue.Object or SerializedValue.Array))
            {
                return false;
            }

            if (OwnProperty(value, identifier) is not { } next)
            {
                return true;
            }

            value = next;
        }

        return value is SerializedValue.Object or SerializedValue.Array;
    }

    /// <summary>IndexedDB §7.2 "inject a key into a value using a key path".
    /// <see cref="CanInject"/> returned true for the same arguments.</summary>
    internal static void Inject(SerializedValue value, IdbKey key, string path)
    {
        var rest = path.AsSpan();
        int dot;
        while ((dot = rest.IndexOf('.')) >= 0)
        {
            var identifier = rest[..dot];
            rest = rest[(dot + 1)..];
            var properties = Properties(value).GetAlternateLookup<ReadOnlySpan<char>>();
            if (!properties.TryGetValue(identifier, out var next))
            {
                next = new SerializedValue.Object();
                properties[identifier] = next;
            }

            value = next;
        }

        var target = Properties(value).GetAlternateLookup<ReadOnlySpan<char>>();
        target[rest] = IdbValueKeys.ToValue(key);
    }

    private static Dictionary<string, SerializedValue> Properties(SerializedValue value) => value switch
    {
        SerializedValue.Object o => o.Properties,
        SerializedValue.Array a => a.Properties,
        _ => throw new InvalidOperationException("The key path does not lead to an object."),
    };
}

/// <summary>The outcome of extracting a key with a key path.</summary>
public abstract class IdbExtraction
{
    private IdbExtraction() { }

    public sealed class Found(IdbKey key) : IdbExtraction
    {
        public IdbKey Key { get; } = key;
    }

    /// <summary>The key path led to a value that is not a valid key.</summary>
    public sealed class Invalid : IdbExtraction
    {
        private Invalid() { }

        public static Invalid Instance { get; } = new();
    }

    /// <summary>The key path did not lead to a value.</summary>
    public sealed class Missing : IdbExtraction
    {
        private Missing() { }

        public static Missing Instance { get; } = new();
    }
}
