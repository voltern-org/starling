// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net.Http;

/// <summary>The CORS check of the Fetch Standard, for a response to a
/// cross-origin request.</summary>
public static class CorsCheck
{
    /// <summary>True when the response lets <paramref name="requestOrigin"/>
    /// read it. <paramref name="requestOrigin"/> is the serialized request
    /// origin, which is <c>null</c> once tainted. With
    /// <paramref name="credentialsIncluded"/> the wildcard does not match and
    /// <c>Access-Control-Allow-Credentials</c> must be <c>true</c>.</summary>
    public static bool Passes(HttpHeaders responseHeaders, string requestOrigin, bool credentialsIncluded)
    {
        ArgumentNullException.ThrowIfNull(responseHeaders);
        ArgumentNullException.ThrowIfNull(requestOrigin);

        // A header that appears more than once fails, like a combined list would.
        if (responseHeaders.GetSingle("Access-Control-Allow-Origin") is not { } allowOrigin)
        {
            return false;
        }

        if (!credentialsIncluded && allowOrigin == "*")
        {
            return true;
        }

        if (!string.Equals(allowOrigin, requestOrigin, StringComparison.Ordinal))
        {
            return false;
        }

        if (!credentialsIncluded)
        {
            return true;
        }

        return responseHeaders.GetSingle("Access-Control-Allow-Credentials") == "true";
    }
}
