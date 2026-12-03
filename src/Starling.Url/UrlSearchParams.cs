// SPDX-License-Identifier: Apache-2.0
using System.Net;

namespace Starling.Url;

public sealed class UrlSearchParams
{
    private readonly List<KeyValuePair<string, string>> _entries = [];

    public int Size => _entries.Count;
    public IReadOnlyList<KeyValuePair<string, string>> Entries { get; }

    /// <summary>The associated URL receives the serialized query after each mutation.</summary>
    public event Action<string>? Changed;

    public UrlSearchParams(string query)
    {
        Entries = _entries.AsReadOnly();
        ReplaceQuery(query.StartsWith('?') ? query[1..] : query);
    }

    /// <summary>Read a query without its delimiter from the associated URL, without notifying it.</summary>
    public void ReplaceQuery(string query)
    {
        _entries.Clear();
        _entries.AddRange(ParseForm(query));
    }

    public static IEnumerable<KeyValuePair<string, string>> ParseForm(string query)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = part.IndexOf('=');
            string name = separator < 0 ? part : part[..separator];
            string value = separator < 0 ? "" : part[(separator + 1)..];
            yield return new(WebUtility.UrlDecode(name), WebUtility.UrlDecode(value));
        }
    }

    public void Append(string name, string value)
    {
        _entries.Add(new(name, value));
        Notify();
    }

    public void Delete(string name, string? value)
    {
        _entries.RemoveAll(entry => entry.Key == name && (value is null || entry.Value == value));
        Notify();
    }

    public string? Get(string name) => _entries.Find(entry => entry.Key == name).Value;

    public IEnumerable<string> GetAll(string name) => _entries.Where(entry => entry.Key == name).Select(entry => entry.Value);

    public bool Has(string name, string? value) => _entries.Exists(entry => entry.Key == name && (value is null || entry.Value == value));

    public void Set(string name, string value)
    {
        int index = _entries.FindIndex(entry => entry.Key == name);
        if (index < 0)
        {
            _entries.Add(new(name, value));
        }
        else
        {
            _entries[index] = new(name, value);
            for (int i = _entries.Count - 1; i > index; i--)
            {
                if (_entries[i].Key == name)
                {
                    _entries.RemoveAt(i);
                }
            }
        }

        Notify();
    }

    public void Sort()
    {
        // Equal names retain their original order.
        var sorted = _entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray();
        _entries.Clear();
        _entries.AddRange(sorted);
        Notify();
    }

    public string Stringify() => string.Join('&', _entries.Select(entry => $"{Encode(entry.Key)}={Encode(entry.Value)}"));

    private static string Encode(string value) => Uri.EscapeDataString(value)
        .Replace("%20", "+", StringComparison.Ordinal).Replace("%2A", "*", StringComparison.Ordinal).Replace("~", "%7E", StringComparison.Ordinal);

    private void Notify() => Changed?.Invoke(Stringify());
}
