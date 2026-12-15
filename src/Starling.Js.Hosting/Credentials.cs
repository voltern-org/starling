// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using Starling.Net.Http.Cookies;
using Starling.Url;
namespace Starling.Js.Hosting;

/// <summary>Credential Management "Credential": the base of every credential type.</summary>
public abstract class Credential(string id)
{
    public string Id { get; } = id;

    /// <summary>The credential type's [[type]] slot, such as <c>"public-key"</c>.</summary>
    public abstract string Type { get; }
}

/// <summary>Web Authentication "PublicKeyCredential". Only a WebAuthn ceremony
/// creates one.</summary>
public sealed class PublicKeyCredential(string id) : Credential(id)
{
    public override string Type => "public-key";
}

/// <summary>Credential Management "CredentialsContainer", the object behind
/// <c>navigator.credentials</c>, and the WebAuthn client capabilities it
/// reports. Starling has no authenticator, so every capability is known to be
/// unavailable.</summary>
public sealed class CredentialsContainer
{
    /// <summary>WebAuthn <c>PublicKeyCredential</c>'s [[type]].</summary>
    public const string PublicKeyType = "public-key";

    private readonly HashSet<string> _activeCredentialTypes = new(StringComparer.Ordinal);

    /// <summary>Credential Management: whether the window's active credential
    /// types contain <paramref name="type"/>, so an operation of that type is pending.</summary>
    public bool IsOperationActive(string type) => _activeCredentialTypes.Contains(type);

    /// <summary>Credential Management: appends <paramref name="type"/> to the
    /// window's active credential types.</summary>
    public void BeginOperation(string type) => _activeCredentialTypes.Add(type);

    /// <summary>Credential Management "react to p": removes <paramref name="type"/>
    /// from the active credential types once the operation's promise settles.</summary>
    public void EndOperation(string type) => _activeCredentialTypes.Remove(type);

    /// <summary>WebAuthn §15.1: the lifetime timer of a ceremony, in
    /// milliseconds. A requested timeout is corrected to the recommended range
    /// of 300000 to 600000; without one, the recommended default of 300000 applies.</summary>
    public static int CeremonyTimeoutMilliseconds(uint? requested) =>
        requested is { } milliseconds ? (int)Math.Clamp(milliseconds, 300_000u, 600_000u) : 300_000;

    /// <summary>WebAuthn §5.1 <c>isConditionalMediationAvailable()</c>.</summary>
    public bool ConditionalMediationAvailable => false;

    /// <summary>WebAuthn §5.1.6 <c>isUserVerifyingPlatformAuthenticatorAvailable()</c>.</summary>
    public bool UserVerifyingPlatformAuthenticatorAvailable => false;

    /// <summary>WebAuthn §5.1.7 <c>getClientCapabilities()</c>: each §5.8.7
    /// ClientCapability value, sorted in ascending lexicographical order. No
    /// extension is listed, because the client processes none.</summary>
    public IReadOnlyList<(string Name, bool Supported)> ClientCapabilities { get; } =
        [.. new[]
        {
            "conditionalCreate", "conditionalGet", "hybridTransport", "passkeyPlatformAuthenticator",
            "relatedOrigins", "signalAllAcceptedCredentials", "signalCurrentUserDetails",
            "signalUnknownCredential", "userVerifyingPlatformAuthenticator",
        }.Order(StringComparer.Ordinal).Select(name => (name, false))];
}

/// <summary>WebAuthn relying party identifiers (RP IDs).</summary>
public static class RelyingPartyIds
{
    private static readonly SearchValues<char> NotInHost = SearchValues.Create("/\\?#@:");

    /// <summary>WebAuthn §5.1.3 step 7: the effective domain of a tuple
    /// origin, when its host is a valid domain. Null for an opaque origin or an
    /// IP address host.</summary>
    public static string? EffectiveDomain(Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.IsOpaque || UrlParser.Parse(origin.Serialize()) is not { IsOk: true, Value.Host: { } host })
        {
            return null;
        }

        return IsDomain(host) ? host : null;
    }

    /// <summary>HTML "is a registrable domain suffix of or is equal to": whether
    /// <paramref name="hostSuffixString"/> names <paramref name="originalHost"/>
    /// or one of its parent domains below the public suffix.</summary>
    public static bool IsRegistrableDomainSuffixOfOrEqualTo(string hostSuffixString, string originalHost)
    {
        ArgumentNullException.ThrowIfNull(hostSuffixString);
        ArgumentNullException.ThrowIfNull(originalHost);
        if (ParseHost(hostSuffixString) is not { } hostSuffix)
        {
            return false;
        }

        if (hostSuffix == originalHost)
        {
            return true;
        }

        if (!IsDomain(hostSuffix) || !IsDomain(originalHost) || !EndsWithLabels(originalHost, hostSuffix))
        {
            return false;
        }

        var suffixes = PublicSuffixList.Default;
        return !suffixes.IsPublicSuffix(hostSuffix) && !EndsWithLabels(PublicSuffix(suffixes, originalHost), hostSuffix);
    }

    // URL host parser. The URL parser removes tabs and newlines and ends the
    // host at a delimiter, so input that the host parser alone rejects fails here.
    private static string? ParseHost(string input)
    {
        if (input.Length == 0 || input.AsSpan().ContainsAny(NotInHost) || input.AsSpan().ContainsAnyInRange('\0', ' '))
        {
            return null;
        }

        return UrlParser.Parse("https://" + input + "/") is { IsOk: true, Value.Host: { } host } ? host : null;
    }

    // A serialized IPv6 host starts with '['. The URL parser serializes every
    // IPv4 host in dotted decimal form.
    private static bool IsDomain(string host) =>
        host.Length > 0 && host[0] != '[' && !System.Net.IPAddress.TryParse(host, out _);

    private static bool EndsWithLabels(string host, string suffix) =>
        host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal) && host[^(suffix.Length + 1)] == '.';

    private static string PublicSuffix(PublicSuffixList suffixes, string host) =>
        suffixes.RegistrableDomain(host) is { } registrable ? registrable[(registrable.IndexOf('.') + 1)..] : host;
}
