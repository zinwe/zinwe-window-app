using System.Buffers.Binary;
using System.Text;

namespace Zinwe.Agent.Core.Audio;

/// <summary>
/// The Opus packets of one voice note, whatever box they came in (WebM from the tray, Chrome or Edge; Ogg from Firefox or
/// a phone): the channel count, the samples to drop at the start (<see cref="PreSkip"/>, 48 kHz) and the packets in order.
/// </summary>
public sealed record OpusStream(int Channels, int PreSkip, IReadOnlyList<byte[]> Packets)
{
    /// <summary>Opus always runs at 48 kHz inside; the pre-skip and every duration are in 48 kHz samples.</summary>
    public const int SampleRate = 48_000;

    /// <summary>The usual pre-skip of an encoder (3.25 ms lookahead + the decoder's delay), when a file doesn't say.</summary>
    public const int DefaultPreSkip = 312;

    /// <summary>
    /// The 19-byte <c>OpusHead</c> (RFC 7845 §5.1) a WebM track keeps as its CodecPrivate: version 1, the channels, the
    /// pre-skip, 48 kHz, no gain, mapping family 0 (mono or stereo).
    /// </summary>
    public static byte[] Head(int channels, int preSkip)
    {
        var head = new byte[19];
        Encoding.ASCII.GetBytes("OpusHead").CopyTo(head, 0);
        head[8] = 1;
        head[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)preSkip);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), SampleRate);
        return head;
    }

    /// <summary>(channels, pre-skip) from an <c>OpusHead</c>; null when it isn't one or names a mapping we can't play.</summary>
    public static (int Channels, int PreSkip)? ReadHead(ReadOnlySpan<byte> head)
    {
        if (head.Length < 19 || !head[..8].SequenceEqual("OpusHead"u8) || (head[8] & 0xF0) != 0)
        {
            return null;
        }
        var channels = head[9];
        if (channels is < 1 or > 2 || head[18] != 0)
        {
            return null; // more than two channels (mapping family 1+): not a voice note
        }
        return (channels, BinaryPrimitives.ReadUInt16LittleEndian(head[10..]));
    }

    /// <summary>
    /// How many 48 kHz samples (per channel) one Opus packet holds, from its TOC byte and frame count (RFC 6716 §3.1);
    /// 0 for an empty or broken packet.
    /// </summary>
    public static int SamplesIn(ReadOnlySpan<byte> packet)
    {
        if (packet.Length == 0)
        {
            return 0;
        }
        var toc = packet[0];
        var config = toc >> 3;
        int perFrame;
        if (config < 12)
        {
            perFrame = (config & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 }; // SILK: 10, 20, 40, 60 ms
        }
        else if (config < 16)
        {
            perFrame = (config & 1) == 0 ? 480 : 960; // hybrid: 10, 20 ms
        }
        else
        {
            perFrame = (config & 3) switch { 0 => 120, 1 => 240, 2 => 480, _ => 960 }; // CELT: 2.5, 5, 10, 20 ms
        }
        var frames = (toc & 3) switch
        {
            0 => 1,
            1 or 2 => 2,
            _ => packet.Length > 1 ? packet[1] & 0x3F : 0,
        };
        return perFrame * frames;
    }

    /// <summary>The sound's length in seconds: every packet's samples less the pre-skip.</summary>
    public double Seconds => Math.Max(0, Packets.Sum(p => (long)SamplesIn(p)) - PreSkip) / (double)SampleRate;
}

/// <summary>Which box a sound file is in, from its first bytes (never from its name: a name can say anything).</summary>
public enum AudioContainer
{
    Unknown,
    WebM,
    Ogg,
    Mp4,
}

public static class AudioFiles
{
    /// <summary>The box a file's first bytes say: WebM / Matroska (EBML), Ogg ("OggS"), MP4 / M4A ("ftyp" at byte 4).</summary>
    public static AudioContainer Sniff(ReadOnlySpan<byte> start)
    {
        if (start.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(start) == Ebml.Header)
        {
            return AudioContainer.WebM;
        }
        if (start.Length >= 4 && start[..4].SequenceEqual("OggS"u8))
        {
            return AudioContainer.Ogg;
        }
        if (start.Length >= 8 && start[4..8].SequenceEqual("ftyp"u8))
        {
            return AudioContainer.Mp4;
        }
        return AudioContainer.Unknown;
    }

    /// <summary>The Opus packets of a WebM or Ogg file; null for MP4 (Windows plays that itself), other codecs and broken files.</summary>
    public static OpusStream? ReadOpus(ReadOnlySpan<byte> file) => Sniff(file) switch
    {
        AudioContainer.WebM => WebmOpus.Read(file),
        AudioContainer.Ogg => OggOpus.Read(file),
        _ => null,
    };
}
