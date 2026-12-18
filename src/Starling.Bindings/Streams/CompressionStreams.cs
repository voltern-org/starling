// SPDX-License-Identifier: Apache-2.0
using System.IO.Compression;
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

internal sealed class CompressionStream
{
    private readonly TransformStream _transform;

    public CompressionStream(JsRealm realm, string format)
    {
        var output = new MemoryStream();
        Stream encoder = format switch
        {
            "brotli" => new BrotliStream(output, CompressionLevel.Fastest),
            "deflate" => new ZLibStream(output, CompressionLevel.Optimal),
            "deflate-raw" => new DeflateStream(output, CompressionLevel.Optimal),
            "gzip" => new GZipStream(output, CompressionLevel.Optimal),
            _ => throw StreamSupport.TypeError(realm, "Unsupported compression format."),
        };

        _transform = TransformStreamOps.SetUpTransformStream(realm, (controller, chunk) =>
        {
            try
            {
                encoder.Write(IdlMarshal.ToBufferSource(realm, chunk).ReadBytes);
                encoder.Flush();
                ByteStreamSupport.Enqueue(controller, output.ToArray());
                output.SetLength(0);
            }
            catch (JsThrow)
            {
                encoder.Dispose();
                throw;
            }
        }, controller =>
        {
            encoder.Dispose();
            ByteStreamSupport.Enqueue(controller, output.ToArray());
        }, encoder.Dispose);
    }

    public ReadableStream Readable => _transform.Readable;

    public WritableStream Writable => _transform.Writable;
}

internal sealed class DecompressionStream
{
    private readonly TransformStream _transform;

    public DecompressionStream(JsRealm realm, string format)
    {
        var decoder = new Decoder(realm, format);
        _transform = TransformStreamOps.SetUpTransformStream(realm, decoder.Write, decoder.Finish, decoder.Dispose);
    }

    public ReadableStream Readable => _transform.Readable;

    public WritableStream Writable => _transform.Writable;

    // .NET 11 rewinds seekable input to the exact end of a compressed stream.
    // A read past this chunk instead means the decoder needs the next write.
    private sealed class ChunkInput : MemoryStream
    {
        public bool NeedsInput { get; private set; }

        public void Supply(ReadOnlySpan<byte> bytes)
        {
            SetLength(0);
            Write(bytes);
            Position = 0;
            NeedsInput = false;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            NeedsInput = read == 0;
            return read;
        }
    }

    private sealed class Decoder : IDisposable
    {
        private readonly ChunkInput _input = new();
        private readonly Stream _decoder;
        private readonly GzipMember? _gzip;
        private byte[] _output = new byte[16384];
        private int _zlibHeaderRemaining;
        private bool _finished;

        public Decoder(JsRealm realm, string format)
        {
            _decoder = format switch
            {
                "brotli" => new BrotliStream(_input, CompressionMode.Decompress),
                "deflate" => new ZLibStream(_input, CompressionMode.Decompress),
                "deflate-raw" or "gzip" => new DeflateStream(_input, CompressionMode.Decompress),
                _ => throw StreamSupport.TypeError(realm, "Unsupported compression format."),
            };
            if (format == "gzip")
            {
                _gzip = new GzipMember();
            }
            else if (format == "deflate")
            {
                _zlibHeaderRemaining = 2;
            }
        }

        public void Write(TransformStreamDefaultController controller, JsValue chunk)
        {
            try
            {
                var bytes = IdlMarshal.ToBufferSource(controller.Realm, chunk).ReadBytes;
                if (_gzip is not null)
                {
                    bytes = _gzip.ReadHeader(bytes);
                }

                if (bytes.IsEmpty)
                {
                    return;
                }

                // Reject a corrupt chunk before publishing its output. Extra bytes
                // after a valid stream are an error only after enqueue (§5).
                List<byte[]> output = [];
                if (!_finished)
                {
                    bytes = Decode(bytes, output);
                }

                if (_gzip is not null && _finished)
                {
                    bytes = _gzip.ReadTrailer(bytes);
                }

                foreach (var piece in output)
                {
                    ByteStreamSupport.Enqueue(controller, piece);
                }

                if (!bytes.IsEmpty)
                {
                    throw new InvalidDataException();
                }
            }
            catch (InvalidDataException)
            {
                Dispose();
                throw StreamSupport.TypeError(controller.Realm, "Invalid compressed data.");
            }
            catch (JsThrow)
            {
                Dispose();
                throw;
            }
        }

        private ReadOnlySpan<byte> Decode(ReadOnlySpan<byte> bytes, List<byte[]> output)
        {
            // RFC 1950 FLG.FDICT requests a preset dictionary, forbidden by §3.
            if (_zlibHeaderRemaining > 0)
            {
                if (bytes.Length >= _zlibHeaderRemaining && (bytes[_zlibHeaderRemaining - 1] & 0x20) != 0)
                {
                    throw new InvalidDataException();
                }

                _zlibHeaderRemaining = Math.Max(0, _zlibHeaderRemaining - bytes.Length);
            }

            _input.Supply(bytes);
            int count;
            while ((count = ReadOutput()) != 0)
            {
                _gzip?.Append(_output.AsSpan(0, count));
                if (count == _output.Length)
                {
                    output.Add(_output);
                    _output = new byte[count];
                }
                else
                {
                    output.Add(_output[..count]);
                }
            }

            _finished = !_input.NeedsInput;
            return _input.GetBuffer().AsSpan((int)_input.Position, (int)(_input.Length - _input.Position));
        }

        private int ReadOutput()
        {
            try
            {
                return _decoder.Read(_output);
            }
            catch (InvalidDataException) when (_input.NeedsInput)
            {
                // Strict .NET stream validation treats the chunk boundary as a truncated stream.
                return 0;
            }
            catch (InvalidOperationException ex) when (_decoder is BrotliStream)
            {
                // BrotliStream reports malformed input differently from DeflateStream.
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        public void Finish(TransformStreamDefaultController controller)
        {
            Dispose();
            if (!_finished || _gzip is { TrailerComplete: false })
            {
                throw StreamSupport.TypeError(controller.Realm, "Incomplete compressed data.");
            }
        }

        public void Dispose() => _decoder.Dispose();
    }
}
