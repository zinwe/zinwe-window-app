using System.Buffers.Binary;
using System.Text;

namespace Zinwe.Agent.Core.Audio;

// v1.7 · CHAT-04 · voice notes (DECISIONS L34: audio/webm with Opus, at most 2 minutes). Windows ships no Opus encoder and
// no WebM writer, so the tray writes the container itself (this file and WebmOpus.cs) and the Opus codec does the sound.
// Pure byte work, no Windows and no package here, so the Core tests cover it with generated files.

/// <summary>The EBML (Matroska / WebM) element ids and number rules the voice-note writer and reader use.</summary>
public static class Ebml
{
    public const uint Header = 0x1A45DFA3;
    public const uint EbmlVersion = 0x4286;
    public const uint EbmlReadVersion = 0x42F7;
    public const uint EbmlMaxIdLength = 0x42F2;
    public const uint EbmlMaxSizeLength = 0x42F3;
    public const uint DocType = 0x4282;
    public const uint DocTypeVersion = 0x4287;
    public const uint DocTypeReadVersion = 0x4285;
    public const uint Segment = 0x18538067;
    public const uint SeekHead = 0x114D9B74;
    public const uint Info = 0x1549A966;
    public const uint TimecodeScale = 0x2AD7B1;
    public const uint Duration = 0x4489;
    public const uint MuxingApp = 0x4D80;
    public const uint WritingApp = 0x5741;
    public const uint Tracks = 0x1654AE6B;
    public const uint TrackEntry = 0xAE;
    public const uint TrackNumber = 0xD7;
    public const uint TrackUid = 0x73C5;
    public const uint TrackType = 0x83;
    public const uint CodecId = 0x86;
    public const uint CodecPrivate = 0x63A2;
    public const uint CodecDelay = 0x56AA;
    public const uint SeekPreRoll = 0x56BB;
    public const uint Audio = 0xE1;
    public const uint SamplingFrequency = 0xB5;
    public const uint Channels = 0x9F;
    public const uint Cluster = 0x1F43B675;
    public const uint Timecode = 0xE7;
    public const uint SimpleBlock = 0xA3;
    public const uint BlockGroup = 0xA0;
    public const uint Block = 0xA1;
    public const uint Cues = 0x1C53BB6B;
    public const uint Tags = 0x1254C367;

    /// <summary>A size whose bits are all ones: "unknown" (a live recorder's Segment and Clusters, as Chrome writes them).</summary>
    public const long UnknownSize = -1;

    /// <summary>The id with its length marker, as written: 1 to 4 bytes.</summary>
    public static int IdLength(uint id) => id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;

    public static void WriteId(Stream s, uint id)
    {
        for (var i = IdLength(id) - 1; i >= 0; i--)
        {
            s.WriteByte((byte)(id >> (8 * i)));
        }
    }

    /// <summary>A size as an EBML variable-length number (1 to 8 bytes, the shortest that fits).</summary>
    public static void WriteSize(Stream s, long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        var length = 1;
        while (length < 8 && size >= (1L << (7 * length)) - 1)
        {
            length++;
        }
        var value = (ulong)size | (1UL << (7 * length));
        for (var i = length - 1; i >= 0; i--)
        {
            s.WriteByte((byte)(value >> (8 * i)));
        }
    }

    public static void WriteElement(Stream s, uint id, ReadOnlySpan<byte> payload)
    {
        WriteId(s, id);
        WriteSize(s, payload.Length);
        s.Write(payload);
    }

    public static void WriteUInt(Stream s, uint id, ulong value)
    {
        var length = 1;
        while (length < 8 && value >> (8 * length) != 0)
        {
            length++;
        }
        Span<byte> bytes = stackalloc byte[8];
        for (var i = 0; i < length; i++)
        {
            bytes[length - 1 - i] = (byte)(value >> (8 * i));
        }
        WriteElement(s, id, bytes[..length]);
    }

    public static void WriteFloat(Stream s, uint id, double value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        WriteElement(s, id, bytes);
    }

    public static void WriteString(Stream s, uint id, string value) => WriteElement(s, id, Encoding.ASCII.GetBytes(value));

    /// <summary>A master element: its children written into a buffer first, so the size is known.</summary>
    public static void WriteMaster(Stream s, uint id, Action<Stream> children)
    {
        using var inner = new MemoryStream();
        children(inner);
        WriteElement(s, id, inner.GetBuffer().AsSpan(0, (int)inner.Length));
    }

    /// <summary>An element id at <paramref name="at"/> (marker kept, as the constants above), or null when it isn't one.</summary>
    public static (uint Id, int Length)? ReadId(ReadOnlySpan<byte> data, int at)
    {
        if (at >= data.Length || data[at] == 0)
        {
            return null;
        }
        var first = data[at];
        var length = first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;
        if (length == 0 || at + length > data.Length)
        {
            return null;
        }
        uint id = 0;
        for (var i = 0; i < length; i++)
        {
            id = (id << 8) | data[at + i];
        }
        return (id, length);
    }

    /// <summary>
    /// A variable-length number at <paramref name="at"/>, marker removed: (value, bytes). All ones = <see cref="UnknownSize"/>.
    /// Null when the bytes run out or no marker is found.
    /// </summary>
    public static (long Value, int Length)? ReadVint(ReadOnlySpan<byte> data, int at)
    {
        if (at >= data.Length || data[at] == 0)
        {
            return null;
        }
        var first = data[at];
        var length = 1;
        while ((first & (0x80 >> (length - 1))) == 0)
        {
            length++;
        }
        if (at + length > data.Length)
        {
            return null;
        }
        var value = (ulong)(first & (0xFF >> length));
        var allOnes = value == (ulong)(0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | data[at + i];
            allOnes &= data[at + i] == 0xFF;
        }
        return (allOnes ? UnknownSize : (long)value, length);
    }

    /// <summary>An unsigned integer payload (0 to 8 bytes, big-endian).</summary>
    public static ulong ReadUInt(ReadOnlySpan<byte> payload)
    {
        ulong value = 0;
        foreach (var b in payload[..Math.Min(8, payload.Length)])
        {
            value = (value << 8) | b;
        }
        return value;
    }

    /// <summary>A float payload (4 or 8 bytes, big-endian); 0 for any other length.</summary>
    public static double ReadFloat(ReadOnlySpan<byte> payload) => payload.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(payload),
        8 => BinaryPrimitives.ReadDoubleBigEndian(payload),
        _ => 0,
    };
}
