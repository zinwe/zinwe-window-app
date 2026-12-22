using System.Buffers.Binary;

namespace Zinwe.Agent.Core.Audio;

/// <summary>
/// Ogg with Opus (RFC 7845): what Firefox and the phones may send as a voice note (.ogg, .oga, .opus). The reader joins
/// each page's segments into packets (a packet may run over several pages), takes the first logical stream that starts
/// with <c>OpusHead</c>, skips <c>OpusTags</c>, and returns the audio packets. <see cref="Write"/> exists for tests and makes
/// one stream with one packet per page.
/// </summary>
public static class OggOpus
{
    private const int HeaderLength = 27;

    /// <summary>The Opus packets of the first Opus stream; null when there is none (Vorbis, broken before the head).</summary>
    public static OpusStream? Read(ReadOnlySpan<byte> data)
    {
        uint? serial = null;
        (int Channels, int PreSkip)? head = null;
        var tagsSeen = false;
        var packets = new List<byte[]>();
        var partial = new List<byte>();
        var at = 0;
        while (at + HeaderLength <= data.Length)
        {
            if (!data.Slice(at, 4).SequenceEqual("OggS"u8) || data[at + 4] != 0)
            {
                break;
            }
            var type = data[at + 5];
            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 14)..]);
            var segments = data[at + 26];
            var tableAt = at + HeaderLength;
            if (tableAt + segments > data.Length)
            {
                break;
            }
            var bodyAt = tableAt + segments;
            var bodyLength = 0;
            for (var i = 0; i < segments; i++)
            {
                bodyLength += data[tableAt + i];
            }
            if (bodyAt + bodyLength > data.Length)
            {
                break;
            }
            if ((type & 0x02) != 0 && serial is null && segments > 0)
            {
                // (segments > 0: an empty BOS page has no first packet to peek at; reading data[tableAt] would run past
                // the end of the data, or into the next page's header.)
                // Beginning of a stream: the first one whose first packet is OpusHead is ours.
                var first = data[tableAt] < 255 ? data.Slice(bodyAt, data[tableAt]) : default;
                if (OpusStream.ReadHead(first) is { } h)
                {
                    serial = pageSerial;
                    head = h;
                    at = bodyAt + bodyLength;
                    continue;
                }
            }
            if (serial == pageSerial && head is not null)
            {
                if ((type & 0x01) == 0)
                {
                    partial.Clear(); // not a continuation: a packet cut off on the page before is dropped
                }
                var p = bodyAt;
                for (var i = 0; i < segments; i++)
                {
                    var n = data[tableAt + i];
                    partial.AddRange(data.Slice(p, n));
                    p += n;
                    if (n < 255)
                    {
                        var packet = partial.ToArray();
                        partial.Clear();
                        if (!tagsSeen)
                        {
                            tagsSeen = true; // the second packet is OpusTags (comments), never sound
                            continue;
                        }
                        if (packet.Length > 0)
                        {
                            packets.Add(packet);
                        }
                    }
                }
            }
            at = bodyAt + bodyLength;
        }
        return head is { } found ? new OpusStream(found.Channels, found.PreSkip, packets) : null;
    }

    /// <summary>Tests: an Ogg Opus file (OpusHead page, OpusTags page, then one audio packet per page, granule = samples).</summary>
    public static byte[] Write(OpusStream stream, uint serial = 0x5A494E57)
    {
        using var file = new MemoryStream();
        uint sequence = 0;
        WritePage(file, serial, sequence++, 0x02, 0, OpusStream.Head(stream.Channels, stream.PreSkip));
        var tags = new byte[16];
        "OpusTags"u8.CopyTo(tags);
        WritePage(file, serial, sequence++, 0, 0, tags); // vendor "" and no comments
        long granule = 0;
        for (var i = 0; i < stream.Packets.Count; i++)
        {
            granule += OpusStream.SamplesIn(stream.Packets[i]);
            WritePage(file, serial, sequence++, (byte)(i == stream.Packets.Count - 1 ? 0x04 : 0), granule, stream.Packets[i]);
        }
        return file.ToArray();
    }

    private static void WritePage(Stream s, uint serial, uint sequence, byte type, long granule, byte[] packet)
    {
        var lacing = new List<byte>();
        var left = packet.Length;
        while (left >= 255)
        {
            lacing.Add(255);
            left -= 255;
        }
        lacing.Add((byte)left);
        var page = new byte[HeaderLength + lacing.Count + packet.Length];
        "OggS"u8.CopyTo(page);
        page[5] = type;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = (byte)lacing.Count;
        lacing.CopyTo(page, HeaderLength);
        packet.CopyTo(page, HeaderLength + lacing.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Crc(page));
        s.Write(page);
    }

    /// <summary>The Ogg page checksum (CRC-32, polynomial 0x04C11DB7, no reflection, over the page with its CRC field zero).</summary>
    internal static uint Crc(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        foreach (var b in page)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }
        return crc;
    }
}
