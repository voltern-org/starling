// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http;

namespace Starling.Net.Fetch;

public static class OriginAgentClusters
{
    /// <summary>HTML §7.1.2: whether the <c>Origin-Agent-Cluster</c> header is the structured field boolean true. The
    /// caller supplies the response headers of a secure context.</summary>
    public static bool Requested(HttpHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (headers.GetSingle("Origin-Agent-Cluster") is not { } value || !value.StartsWith("?1", StringComparison.Ordinal))
        {
            return false;
        }

        var parameters = value.AsSpan(2);
        return parameters.IsEmpty || EmbedderPolicies.Parameters().IsMatch(parameters);
    }
}
