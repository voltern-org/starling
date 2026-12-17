// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;

namespace Starling.Common.Encoding;

internal static class EncodingIndexes
{
    private static readonly JsonDocument Data = Load();

    private static JsonDocument Load()
    {
        using var stream = typeof(EncodingIndexes).Assembly.GetManifestResourceStream("Starling.Encoding.Indexes")!;
        return JsonDocument.Parse(stream);
    }

    internal static JsonElement Get(string key) => Data.RootElement.GetProperty(key);
}
