// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Net.WebRtc;

/// <summary>The DTLS role an SDP <c>setup</c> attribute asks for (RFC 4145, RFC 8842).</summary>
internal enum DtlsSetup
{
    Unknown = 0,
    ActPass = 1,
    Active = 2,
    Passive = 3,
}

/// <summary>One m-section of a parsed session description.</summary>
internal sealed record MediaSection
{
    public required string Media { get; init; }

    public required int Port { get; init; }

    public required string Protocol { get; init; }

    public required string Formats { get; init; }

    public string? Mid { get; init; }

    public string? IceUfrag { get; init; }

    public string? IcePassword { get; init; }

    public DtlsFingerprint? Fingerprint { get; init; }

    public DtlsSetup Setup { get; init; }

    public ushort? SctpPort { get; init; }

    public long? MaxMessageSize { get; init; }

    public required List<IceCandidateLine> Candidates { get; init; }

    public bool EndOfCandidates { get; init; }

    /// <summary>Whether this is an SCTP data channel section that a data-only peer can accept (RFC 8841).</summary>
    public bool IsDataChannel =>
        string.Equals(Media, "application", StringComparison.Ordinal)
        && Protocol.EndsWith("DTLS/SCTP", StringComparison.Ordinal)
        && string.Equals(Formats, "webrtc-datachannel", StringComparison.Ordinal);
}

/// <summary>A parsed SDP session description (RFC 8866) as JSEP (RFC 8829) uses it.</summary>
internal sealed record SessionDescription
{
    public required List<MediaSection> Sections { get; init; }

    public bool IceLite { get; init; }

    /// <summary>Parses <paramref name="sdp"/>. Returns null when a line is not
    /// <c>type=value</c>, when the version line is missing, or when an m-line is malformed.</summary>
    public static SessionDescription? Parse(string sdp)
    {
        ArgumentNullException.ThrowIfNull(sdp);
        var lines = sdp.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sections = new List<MediaSection>();
        var session = new SectionBuilder();
        SectionBuilder? current = null;
        var sawVersion = false;
        var iceLite = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Length < 2 || line[1] != '=')
            {
                return null;
            }

            var value = line[2..];
            switch (line[0])
            {
                case 'v':
                    sawVersion = string.Equals(value, "0", StringComparison.Ordinal);
                    break;
                case 'm':
                    if (current is not null)
                    {
                        sections.Add(current.Build(session));
                    }

                    var parts = value.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 4 || !int.TryParse(parts[1].Split('/')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                    {
                        return null;
                    }

                    current = new SectionBuilder { Media = parts[0], Port = port, Protocol = parts[2], Formats = parts[3] };
                    break;
                case 'a':
                    var target = current ?? session;
                    if (!target.ReadAttribute(value))
                    {
                        return null;
                    }

                    if (current is null && string.Equals(value, "ice-lite", StringComparison.Ordinal))
                    {
                        iceLite = true;
                    }

                    break;
            }
        }

        if (!sawVersion)
        {
            return null;
        }

        if (current is not null)
        {
            sections.Add(current.Build(session));
        }

        return new SessionDescription { Sections = sections, IceLite = iceLite };
    }

    private sealed class SectionBuilder
    {
        public string Media { get; init; } = "";

        public int Port { get; init; }

        public string Protocol { get; init; } = "";

        public string Formats { get; init; } = "";

        private string? _mid;
        private string? _ufrag;
        private string? _password;
        private DtlsFingerprint? _fingerprint;
        private DtlsSetup _setup;
        private ushort? _sctpPort;
        private long? _maxMessageSize;
        private bool _endOfCandidates;
        private readonly List<IceCandidateLine> _candidates = [];

        public bool ReadAttribute(string attribute)
        {
            var colon = attribute.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? attribute : attribute[..colon];
            var value = colon < 0 ? "" : attribute[(colon + 1)..];
            switch (name)
            {
                case "mid":
                    _mid = value;
                    break;
                case "ice-ufrag":
                    _ufrag = value;
                    break;
                case "ice-pwd":
                    _password = value;
                    break;
                case "fingerprint":
                    _fingerprint = DtlsFingerprint.Parse(value);
                    return _fingerprint is not null;
                case "setup":
                    _setup = value switch
                    {
                        "actpass" => DtlsSetup.ActPass,
                        "active" => DtlsSetup.Active,
                        "passive" => DtlsSetup.Passive,
                        _ => DtlsSetup.Unknown,
                    };
                    break;
                case "sctp-port":
                    if (_sctpPort is not null || value is ['0', _, ..] || !ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sctpPort))
                    {
                        return false;
                    }

                    _sctpPort = sctpPort;
                    break;
                case "max-message-size" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size):
                    _maxMessageSize = size;
                    break;
                case "candidate":
                    if (IceCandidateLine.Parse(attribute) is not { } candidate)
                    {
                        return false;
                    }

                    _candidates.Add(candidate);
                    break;
                case "end-of-candidates":
                    _endOfCandidates = true;
                    break;
            }

            return true;
        }

        public MediaSection Build(SectionBuilder session) => new()
        {
            Media = Media,
            Port = Port,
            Protocol = Protocol,
            Formats = Formats,
            Mid = _mid,
            IceUfrag = _ufrag ?? session._ufrag,
            IcePassword = _password ?? session._password,
            Fingerprint = _fingerprint ?? session._fingerprint,
            Setup = _setup != DtlsSetup.Unknown ? _setup : session._setup,
            SctpPort = _sctpPort,
            MaxMessageSize = _maxMessageSize,
            Candidates = _candidates,
            EndOfCandidates = _endOfCandidates,
        };
    }
}

/// <summary>Writes the SDP this side offers or answers.</summary>
internal static class SessionDescriptionWriter
{
    public const int MaxMessageSize = 262144;

    /// <summary>One m-section to write: a data channel section, or a rejected section copied from an offer.</summary>
    public sealed record Section(string Mid, MediaSection? Rejected);

    public static string Write(ulong sessionId, ulong version, IReadOnlyList<Section> sections, string ufrag, string password, string fingerprint, string setup, ushort sctpPort,
        IReadOnlyList<IceCandidateLine> candidates, bool gatheringComplete)
    {
        var sdp = new StringBuilder();
        sdp.Append(CultureInfo.InvariantCulture, $"v=0\r\no=- {sessionId} {version} IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n");
        var bundled = new List<string>();
        foreach (var section in sections)
        {
            if (section.Rejected is null)
            {
                bundled.Add(section.Mid);
            }
        }

        if (bundled.Count > 0)
        {
            sdp.Append("a=group:BUNDLE ").AppendJoin(' ', bundled).Append("\r\n");
        }

        var first = true;
        foreach (var section in sections)
        {
            if (section.Rejected is { } rejected)
            {
                sdp.Append(CultureInfo.InvariantCulture, $"m={rejected.Media} 0 {rejected.Protocol} {rejected.Formats}\r\nc=IN IP4 0.0.0.0\r\na=mid:{section.Mid}\r\na=inactive\r\n");
                continue;
            }

            sdp.Append("m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP4 0.0.0.0\r\n");
            if (first)
            {
                foreach (var candidate in candidates)
                {
                    sdp.Append("a=").Append(candidate.ToString()).Append("\r\n");
                }

                if (gatheringComplete)
                {
                    sdp.Append("a=end-of-candidates\r\n");
                }
            }

            sdp.Append(CultureInfo.InvariantCulture, $"a=ice-ufrag:{ufrag}\r\na=ice-pwd:{password}\r\na=ice-options:trickle\r\n");
            sdp.Append(CultureInfo.InvariantCulture, $"a=fingerprint:sha-256 {fingerprint}\r\na=setup:{setup}\r\na=mid:{section.Mid}\r\n");
            sdp.Append(CultureInfo.InvariantCulture, $"a=sctp-port:{sctpPort}\r\na=max-message-size:{MaxMessageSize}\r\n");
            first = false;
        }

        return sdp.ToString();
    }
}
