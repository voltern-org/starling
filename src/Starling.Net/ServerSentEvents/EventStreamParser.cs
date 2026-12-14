// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Globalization;
using System.Text;

namespace Starling.Net.ServerSentEvents;

/// <summary>One result of interpreting an event stream.</summary>
public abstract record EventStreamItem
{
    private EventStreamItem()
    {
    }

    /// <summary>An event to dispatch. <paramref name="Type"/> is <c>message</c>
    /// when the stream named no type.</summary>
    public sealed record Message(string Type, string Data, string LastEventId) : EventStreamItem;

    /// <summary>A <c>retry</c> field set the reconnection time.</summary>
    public sealed record Retry(long Milliseconds) : EventStreamItem;
}

/// <summary>
/// The event stream parser and interpreter of the HTML Standard
/// (§9.2.5 "Parsing an event stream" and §9.2.6 "Interpreting an event
/// stream"). Feed it the body bytes in any chunking. One parser serves one
/// <c>EventSource</c> across reconnections, because the last event ID persists.
/// </summary>
public sealed class EventStreamParser
{
    private readonly ArrayBufferWriter<byte> _line = new();
    private readonly ArrayBufferWriter<byte> _data = new();
    private string _eventType = "";
    private string _lastEventIdBuffer = "";
    private bool _atStreamStart = true;
    private bool _afterCr;

    /// <summary>The event source's last event ID string, sent as <c>Last-Event-ID</c> on reconnection.</summary>
    public string LastEventId { get; private set; } = "";

    /// <summary>Decodes <paramref name="bytes"/> as UTF-8 and appends any
    /// events and retry changes they complete to <paramref name="output"/>.</summary>
    public void Feed(ReadOnlySpan<byte> bytes, List<EventStreamItem> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        // UTF-8 continuation bytes cannot contain an ASCII line or field separator.
        // Decode only values retained by the interpreter, after reassembling splits.
        while (!bytes.IsEmpty)
        {
            if (_afterCr)
            {
                _afterCr = false;
                if (bytes[0] == '\n')
                {
                    bytes = bytes[1..];
                    continue;
                }
            }

            var end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
            if (end < 0)
            {
                _line.Write(bytes);
                return;
            }

            _afterCr = bytes[end] == '\r';
            if (_line.WrittenCount == 0)
            {
                ProcessLine(bytes[..end], output);
            }
            else
            {
                _line.Write(bytes[..end]);
                ProcessLine(_line.WrittenSpan, output);
                _line.ResetWrittenCount();
            }

            bytes = bytes[(end + 1)..];
        }
    }

    /// <summary>Ends the current response. The standard discards an event that
    /// the stream ended before its blank line, so nothing is emitted, and an
    /// <c>id</c> of that event does not change <see cref="LastEventId"/>. The
    /// next <see cref="Feed"/> starts a new stream, which may begin with a BOM.</summary>
    public void EndOfStream()
    {
        _line.ResetWrittenCount();
        _data.ResetWrittenCount();
        _eventType = "";
        _lastEventIdBuffer = LastEventId;
        _atStreamStart = true;
        _afterCr = false;
    }

    private void ProcessLine(ReadOnlySpan<byte> line, List<EventStreamItem> output)
    {
        if (_atStreamStart)
        {
            _atStreamStart = false;
            if (line.StartsWith(Encoding.UTF8.Preamble))
            {
                line = line[Encoding.UTF8.Preamble.Length..];
            }
        }

        if (line.IsEmpty)
        {
            Dispatch(output);
            return;
        }

        var colon = line.IndexOf((byte)':');
        if (colon == 0)
        {
            return;
        }

        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? default : line[(colon + 1)..];
        if (!value.IsEmpty && value[0] == ' ')
        {
            value = value[1..];
        }

        if (field.SequenceEqual("data"u8))
        {
            var destination = _data.GetSpan(value.Length + 1);
            value.CopyTo(destination);
            destination[value.Length] = (byte)'\n';
            _data.Advance(value.Length + 1);
        }
        else if (field.SequenceEqual("event"u8))
        {
            _eventType = Encoding.UTF8.GetString(value);
        }
        else if (field.SequenceEqual("id"u8) && !value.Contains((byte)0))
        {
            _lastEventIdBuffer = Encoding.UTF8.GetString(value);
        }
        else if (field.SequenceEqual("retry"u8) && !value.ContainsAnyExceptInRange((byte)'0', (byte)'9')
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
        {
            output.Add(new EventStreamItem.Retry(ms));
        }
    }

    private void Dispatch(List<EventStreamItem> output)
    {
        LastEventId = _lastEventIdBuffer;
        if (_data.WrittenCount > 0)
        {
            var data = Encoding.UTF8.GetString(_data.WrittenSpan[..^1]);
            output.Add(new EventStreamItem.Message(_eventType.Length == 0 ? "message" : _eventType, data, LastEventId));
            _data.ResetWrittenCount();
        }

        _eventType = "";
    }
}
