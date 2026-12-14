// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

/// <summary><see href="https://encoding.spec.whatwg.org/#interface-textencoderstream"/>.</summary>
internal sealed class TextEncoderStream
{
    private readonly TransformStream _transform;

    public TextEncoderStream(JsRealm realm)
    {
        var encoder = new Utf8StreamEncoder();
        _transform = TransformStreamOps.SetUpTransformStream(realm,
            (controller, chunk) => Enqueue(realm, controller, encoder.Encode(IdlMarshal.ToDomString(realm, chunk))),
            controller => Enqueue(realm, controller, encoder.Flush()));
    }

    public string Encoding => "utf-8";

    public ReadableStream Readable => _transform.Readable;

    public WritableStream Writable => _transform.Writable;

    /// <summary>Enqueues a Uint8Array of the bytes, unless there are none.</summary>
    internal static void Enqueue(JsRealm realm, TransformStreamDefaultController controller, byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return;
        }

        var buffer = ArrayBufferCtor.FromOwnedBytes(realm, bytes);
        var chunk = ByteStreamSupport.CreateUint8Array(realm, buffer, 0, bytes.Length);
        TransformStreamOps.TransformStreamDefaultControllerEnqueue(controller, JsValue.Object(chunk));
    }
}

/// <summary><see href="https://encoding.spec.whatwg.org/#interface-textdecoderstream"/>.</summary>
internal sealed class TextDecoderStream
{
    private readonly TextDecoder _decoder;
    private readonly TransformStream _transform;

    public TextDecoderStream(JsRealm realm, TextDecoder decoder)
    {
        _decoder = decoder;
        _transform = TransformStreamOps.SetUpTransformStream(realm,
            (controller, chunk) =>
            {
                var bytes = IdlMarshal.ToSharedBufferSource(realm, chunk).ReadBytes;
                Enqueue(realm, controller, Decode(realm, bytes, stream: true));
            },
            controller => Enqueue(realm, controller, Decode(realm, [], stream: false)));
    }

    public string Encoding => _decoder.Encoding;

    public bool Fatal => _decoder.Fatal;

    public bool IgnoreBOM => _decoder.IgnoreBOM;

    public ReadableStream Readable => _transform.Readable;

    public WritableStream Writable => _transform.Writable;

    private string Decode(JsRealm realm, ReadOnlySpan<byte> bytes, bool stream)
    {
        try
        {
            return _decoder.Decode(bytes, new TextDecodeOptions(stream));
        }
        catch (System.Text.DecoderFallbackException ex)
        {
            throw StreamSupport.TypeError(realm, ex.Message);
        }
    }

    private static void Enqueue(JsRealm realm, TransformStreamDefaultController controller, string output)
    {
        if (output.Length > 0)
        {
            TransformStreamOps.TransformStreamDefaultControllerEnqueue(controller, JsValue.String(output));
        }
    }
}
