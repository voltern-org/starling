// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace Starling.Dom.Media;

// ISO BMFF unfragmented tracks with inline SampleEncryptionBox records.
internal sealed class CencFile(byte[] bytes)
{
    private static ReadOnlySpan<byte> CommonSystemId => [0x10, 0x77, 0xef, 0xec, 0xc0, 0xb2, 0x4d, 0x02, 0xac, 0xe3, 0x3c, 0x1e, 0x52, 0xe2, 0xfb, 0x4b];
    private readonly List<Track> _tracks = [];
    internal HashSet<string> KeyIds { get; } = new(StringComparer.Ordinal);
    internal byte[]? InitData { get; private set; }

    private sealed record Track(Box Table, Box Entry, Box Protection, int IvSize, string KeyId);

    private readonly record struct Box(byte[] Bytes, int Start, int End)
    {
        internal int Length => End - Start;
        internal ReadOnlySpan<byte> Field(int offset, int length)
        {
            Require(offset >= 0 && length >= 0 && offset <= Length - length);
            return Bytes.AsSpan(Start + offset, length);
        }

        internal int Int(int offset) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(Field(offset, 4)));
        internal bool Is(ReadOnlySpan<byte> name) => Field(4, 4).SequenceEqual(name);

        internal IEnumerable<Box> Children(int offset)
        {
            while (offset < Length)
            {
                int size = Int(offset);
                if (size == 0)
                {
                    size = Length - offset;
                }

                Require(size >= 8 && size <= Length - offset);
                yield return new Box(Bytes, Start + offset, Start + offset + size);
                offset += size;
            }
        }

        internal Box Find(ReadOnlySpan<byte> name)
        {
            foreach (var child in Children(8))
            {
                if (child.Is(name))
                {
                    return child;
                }
            }

            throw new InvalidDataException();
        }
    }

    private static void Require(bool valid)
    {
        if (!valid)
        {
            throw new InvalidDataException();
        }
    }

    internal static CencFile? Read(byte[] bytes, bool corsSameOrigin)
    {
        if (bytes.Length < 12 || !bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8))
        {
            return null;
        }

        var root = new Box(bytes, 0, bytes.Length);
        var movie = root.Children(0).FirstOrDefault(box => box.Is("moov"u8));
        var file = new CencFile(bytes);
        foreach (var track in movie.Children(8))
        {
            if (!track.Is("trak"u8))
            {
                continue;
            }

            var table = track.Find("mdia"u8).Find("minf"u8).Find("stbl"u8);
            var descriptions = table.Find("stsd"u8);
            foreach (var entry in descriptions.Children(16))
            {
                bool audio = entry.Is("enca"u8);
                if (!audio && !entry.Is("encv"u8))
                {
                    continue;
                }

                Require(descriptions.Int(12) == 1 && entry.Length == descriptions.Length - 16);
                var protection = entry.Children(audio ? 36 : 86).FirstOrDefault(box => box.Is("sinf"u8));
                Require(protection.Find("frma"u8).Field(8, 4).SequenceEqual(audio ? "mp4a"u8 : "avc1"u8));
                Require(protection.Find("schm"u8).Field(12, 4).SequenceEqual("cenc"u8));
                var encryption = protection.Find("schi"u8).Find("tenc"u8);
                int ivSize = encryption.Field(15, 1)[0];
                Require(encryption.Int(8) == 0 && encryption.Field(14, 1)[0] == 1 && ivSize is 8 or 16);
                string keyId = Base64Url.EncodeToString(encryption.Field(16, 16));
                var senc = table.Find("senc"u8);
                Require(senc.Int(8) is 0 or 2 && senc.Int(12) > 0 && senc.Int(12) <= (senc.Length - 16) / ivSize);
                Require(!table.Children(8).Any(box => box.Is("sbgp"u8) && box.Field(12, 4).SequenceEqual("seig"u8)));
                file._tracks.Add(new Track(table, entry, protection, ivSize, keyId));
                file.KeyIds.Add(keyId);
            }
        }

        if (file._tracks.Count == 0)
        {
            return null;
        }

        Require(!root.Children(0).Any(box => box.Is("moof"u8)));
        if (corsSameOrigin)
        {
            var headers = movie.Children(8).Concat(root.Children(0)).Where(box => box.Is("pssh"u8));
            using var data = new MemoryStream();
            foreach (var box in headers)
            {
                data.Write(box.Field(0, box.Length));
            }

            file.InitData = data.Length > 0 ? data.ToArray() : file.CommonHeader();
        }

        return file;
    }

    // Some muxers write only tenc. Present its default KIDs in Common SystemID format.
    private byte[] CommonHeader()
    {
        var result = new byte[36 + 16 * KeyIds.Count];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        "pssh"u8.CopyTo(result.AsSpan(4));
        result[8] = 1;
        CommonSystemId.CopyTo(result.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(28), KeyIds.Count);
        int offset = 32;
        foreach (var keyId in KeyIds)
        {
            Base64Url.DecodeFromChars(keyId, result.AsSpan(offset));
            offset += 16;
        }

        return result;
    }

    internal static List<string> CommonKeyIds(byte[] data)
    {
        List<string> ids = [];
        foreach (var box in new Box(data, 0, data.Length).Children(0))
        {
            Require(box.Is("pssh"u8));
            if (!box.Field(12, 16).SequenceEqual(CommonSystemId) || box.Int(8) != 0x01000000)
            {
                continue;
            }

            int count = box.Int(28);
            Require(count <= (box.Length - 36) / 16 && box.Int(32 + 16 * count) == box.Length - 36 - 16 * count);
            for (int i = 0; i < count; i++)
            {
                ids.Add(Base64Url.EncodeToString(box.Field(32 + i * 16, 16)));
            }
        }

        return ids;
    }

    internal byte[] Decrypt(Dictionary<string, byte[]> keys, CancellationToken ct)
    {
        var output = bytes.ToArray();
        var media = new Box(bytes, 0, bytes.Length).Children(0).First(box => box.Is("moov"u8));
        var payload = new Box(bytes, 0, bytes.Length).Children(0).FirstOrDefault(box => box.Is("mdat"u8));
        Require(payload.Length > 8);
        int remaining = payload.Length - 8;
        foreach (var track in _tracks)
        {
            ct.ThrowIfCancellationRequested();
            using var aes = Aes.Create();
            aes.Key = keys[track.KeyId];
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using var encrypt = aes.CreateEncryptor();
            var counter = new byte[16];
            var mask = new byte[16];
            var senc = track.Table.Find("senc"u8);
            bool subsamples = senc.Int(8) == 2;
            int cursor = 16;
            foreach (var (offset, length) in Samples(track.Table, senc.Int(12)))
            {
                ct.ThrowIfCancellationRequested();
                Require(offset >= payload.Start + 8 && length <= payload.End - offset && length <= remaining);
                remaining -= length;
                var sample = output.AsSpan(offset, length);
                counter.AsSpan().Clear();
                senc.Field(cursor, track.IvSize).CopyTo(counter);
                cursor += track.IvSize;
                int parts = 1;
                if (subsamples)
                {
                    parts = BinaryPrimitives.ReadUInt16BigEndian(senc.Field(cursor, 2));
                    cursor += 2;
                }

                int position = 16;
                for (int i = 0; i < parts; i++)
                {
                    int clear = 0;
                    int encrypted = sample.Length;
                    if (subsamples)
                    {
                        clear = BinaryPrimitives.ReadUInt16BigEndian(senc.Field(cursor, 2));
                        encrypted = senc.Int(cursor + 2);
                        cursor += 6;
                    }

                    Require(encrypted <= sample.Length - clear);
                    sample = sample[clear..];
                    // CENC CTR consumes no keystream for the clear portion of a subsample.
                    for (int j = 0; j < encrypted; j++)
                    {
                        if (position == 16)
                        {
                            encrypt.TransformBlock(counter, 0, 16, mask, 0);
                            var low = counter.AsSpan(8);
                            BinaryPrimitives.WriteUInt64BigEndian(low, unchecked(BinaryPrimitives.ReadUInt64BigEndian(low) + 1));
                            position = 0;
                        }

                        sample[j] ^= mask[position++];
                    }

                    sample = sample[encrypted..];
                }

                Require(sample.IsEmpty);
            }

            Require(cursor == senc.Length);
            track.Protection.Find("frma"u8).Field(8, 4).CopyTo(output.AsSpan(track.Entry.Start + 4));
            "free"u8.CopyTo(output.AsSpan(track.Protection.Start + 4));
            foreach (var box in track.Table.Children(8))
            {
                if (box.Is("senc"u8) || box.Is("saio"u8) || box.Is("saiz"u8))
                {
                    "free"u8.CopyTo(output.AsSpan(box.Start + 4));
                }
            }
        }

        foreach (var box in media.Children(8).Concat(new Box(bytes, 0, bytes.Length).Children(0)))
        {
            if (box.Is("pssh"u8))
            {
                "free"u8.CopyTo(output.AsSpan(box.Start + 4));
            }
        }

        return output;
    }

    private static IEnumerable<(int Offset, int Length)> Samples(Box table, int count)
    {
        var sizes = table.Find("stsz"u8);
        var runs = table.Find("stsc"u8);
        var chunks = table.Children(8).FirstOrDefault(box => box.Is("stco"u8) || box.Is("co64"u8));
        bool wide = chunks.Is("co64"u8);
        int run = 0;
        int index = 0;
        int fixedSize = sizes.Int(12);
        Require(sizes.Int(16) == count && runs.Int(12) > 0 && runs.Int(16) == 1);
        for (int chunk = 1; chunk <= chunks.Int(12); chunk++)
        {
            if (run + 1 < runs.Int(12) && runs.Int(28 + 12 * run) == chunk)
            {
                run++;
            }

            int samples = runs.Int(20 + 12 * run);
            Require(samples > 0 && samples <= count - index && runs.Int(24 + 12 * run) == 1);
            int offset = wide ? checked((int)BinaryPrimitives.ReadUInt64BigEndian(chunks.Field(16 + (chunk - 1) * 8, 8)))
                : chunks.Int(16 + (chunk - 1) * 4);
            for (int sample = 0; sample < samples; sample++)
            {
                int length = fixedSize == 0 ? sizes.Int(20 + index * 4) : fixedSize;
                yield return (offset, length);
                offset = checked(offset + length);
                index++;
            }
        }

        Require(index == count);
    }
}
