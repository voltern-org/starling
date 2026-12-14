// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Text;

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
        _entries.AddRange(ParseForm(query, query.StartsWith('?') ? 1 : 0));
    }

    /// <summary>Read a query without its delimiter from the associated URL, without notifying it.</summary>
    public void ReplaceQuery(string query)
    {
        _entries.Clear();
        _entries.AddRange(ParseForm(query));
    }

    public static IEnumerable<KeyValuePair<string, string>> ParseForm(string query)
        => ParseForm(query, 0);

    private static IEnumerable<KeyValuePair<string, string>> ParseForm(string query, int start)
    {
        while (start < query.Length)
        {
            int end = query.IndexOf('&', start);
            if (end < 0)
            {
                end = query.Length;
            }

            var part = query.AsSpan(start, end - start);
            start = end + 1;
            if (part.IsEmpty)
            {
                continue;
            }

            int separator = part.IndexOf('=');
            string name = (separator < 0 ? part : part[..separator]).ToString();
            string value = separator < 0 ? "" : part[(separator + 1)..].ToString();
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

    public string Stringify()
    {
        if (_entries.Count == 0)
        {
            return "";
        }

        var builder = new StringBuilder();
        foreach (var entry in _entries)
        {
            if (builder.Length > 0)
            {
                builder.Append('&');
            }
            builder.Append(Encode(entry.Key)).Append('=').Append(Encode(entry.Value));
        }
        return builder.ToString();
    }

    private static string Encode(string value) => Uri.EscapeDataString(value)
        .Replace("%20", "+", StringComparison.Ordinal).Replace("%2A", "*", StringComparison.Ordinal).Replace("~", "%7E", StringComparison.Ordinal);

    private void Notify() => Changed?.Invoke(Stringify());
}
