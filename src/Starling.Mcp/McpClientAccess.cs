// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Starling.Mcp;

/// <summary>The clients a <see cref="StarlingMcpServer"/> serves, beyond its loopback, Host and Origin checks.</summary>
public abstract class McpClientAccess
{
    private McpClientAccess()
    {
    }

    /// <summary>Only requests whose <c>Authorization</c> header carries the token, as RFC 6750 §2.1 specifies:
    /// <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
    /// <remarks>A class, not a record, so that printing it never shows the token.</remarks>
    public sealed class Bearer : McpClientAccess
    {
        private const string Scheme = "Bearer";

        private readonly byte[] _token;

        /// <summary>Serves only requests that carry <paramref name="token"/>. The host chooses it and gives it to
        /// the agent; <see cref="Generate"/> makes a strong one.</summary>
        /// <exception cref="ArgumentException"><paramref name="token"/> is not an RFC 6750 <c>b64token</c>.</exception>
        public Bearer(string token)
        {
            ArgumentNullException.ThrowIfNull(token);
            if (!IsB64Token(token))
            {
                throw new ArgumentException(
                    "The token must be an RFC 6750 b64token: letters, digits, '-', '.', '_', '~', '+' and '/', then any '='.",
                    nameof(token));
            }

            Token = token;
            _token = Encoding.ASCII.GetBytes(token);
        }

        public string Token { get; }

        /// <summary>A token of 32 random bytes, as unpadded base64url text.</summary>
        public static Bearer Generate() => new(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));

        /// <summary>True when <paramref name="authorization"/>, the value of one <c>Authorization</c> header, carries
        /// the token. The comparison takes the same time for any token of the same length.</summary>
        // RFC 6750 §2.1: credentials = "Bearer" 1*SP b64token. The scheme is case-insensitive (RFC 9110 §11.1).
        public bool Matches(string authorization)
        {
            if (authorization.Length <= Scheme.Length
                || !authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
                || authorization[Scheme.Length] != ' ')
            {
                return false;
            }

            var presented = authorization.AsSpan(Scheme.Length).TrimStart(' ');
            if (presented.Length != _token.Length)
            {
                return false;
            }

            // ASCII encoding turns any other character into '?', which no b64token holds.
            var bytes = new byte[presented.Length];
            Encoding.ASCII.GetBytes(presented, bytes);
            return CryptographicOperations.FixedTimeEquals(bytes, _token);
        }

        private static bool IsB64Token(string token)
        {
            var end = token.Length;
            while (end > 0 && token[end - 1] == '=')
            {
                end--;
            }

            if (end == 0)
            {
                return false;
            }

            foreach (var c in token.AsSpan(0, end))
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/'))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Every request that passes the loopback, Host and Origin checks, from any process on the machine.</summary>
    public sealed class Anonymous : McpClientAccess
    {
        private Anonymous()
        {
        }

        public static Anonymous Instance { get; } = new();
    }
}
