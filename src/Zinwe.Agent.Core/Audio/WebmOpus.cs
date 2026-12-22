using System.Buffers.Binary;
using System.Text;

namespace Zinwe.Agent.Core.Audio;

/// <summary>
/// WebM with one Opus track: what the tray records (<see cref="Write"/>, the shape Chrome's recorder makes, but with known
/// sizes and a Duration) and what it plays (<see cref="Read"/>: also Chrome / Edge / Firefox files, whose Segment and
/// Clusters have an unknown size, SimpleBlocks or BlockGroups, and any lacing).
/// </summary>
public static class WebmOpus
{
    /// <summary>A new cluster this often (a block's time is a signed 16-bit offset in ms from its cluster's).</summary>
    public const int ClusterMs = 5000;

    /// <summary>SeekPreRoll for Opus (80 ms, as the WebM spec asks).</summary>
    private const long SeekPreRollNs = 80_000_000;

    /// <summary>
    /// The WebM file of <paramref name="stream"/>: EBML header, a Segment with Info (1 ms timecodes, the length, our app
    /// name), one audio track (A_OPUS, OpusHead, CodecDelay = the pre-skip, 48 kHz) and Clusters of SimpleBlocks.
    /// </summary>
    public static byte[] Write(OpusStream stream)
    {
        using var file = new MemoryStream();
        Ebml.WriteMaster(file, Ebml.Header, s =>
        {
            Ebml.WriteUInt(s, Ebml.EbmlVersion, 1);
            Ebml.WriteUInt(s, Ebml.EbmlReadVersion, 1);
            Ebml.WriteUInt(s, Ebml.EbmlMaxIdLength, 4);
            Ebml.WriteUInt(s, Ebml.EbmlMaxSizeLength, 8);
            Ebml.WriteString(s, Ebml.DocType, "webm");
            Ebml.WriteUInt(s, Ebml.DocTypeVersion, 4);
            Ebml.WriteUInt(s, Ebml.DocTypeReadVersion, 2);
        });
        var preSkipNs = stream.PreSkip * 1_000_000_000L / OpusStream.SampleRate;
        Ebml.WriteMaster(file, Ebml.Segment, segment =>
        {
            Ebml.WriteMaster(segment, Ebml.Info, s =>
            {
                Ebml.WriteUInt(s, Ebml.TimecodeScale, 1_000_000);
                Ebml.WriteString(s, Ebml.MuxingApp, "Zinwe");
                Ebml.WriteString(s, Ebml.WritingApp, "Zinwe");
                Ebml.WriteFloat(s, Ebml.Duration, Math.Round(stream.Seconds * 1000, 3));
            });
            Ebml.WriteMaster(segment, Ebml.Tracks, tracks => Ebml.WriteMaster(tracks, Ebml.TrackEntry, s =>
            {
                Ebml.WriteUInt(s, Ebml.TrackNumber, 1);
                Ebml.WriteUInt(s, Ebml.TrackUid, 1);
                Ebml.WriteUInt(s, Ebml.TrackType, 2);
                Ebml.WriteString(s, Ebml.CodecId, "A_OPUS");
                Ebml.WriteElement(s, Ebml.CodecPrivate, OpusStream.Head(stream.Channels, stream.PreSkip));
                Ebml.WriteUInt(s, Ebml.CodecDelay, (ulong)preSkipNs);
                Ebml.WriteUInt(s, Ebml.SeekPreRoll, SeekPreRollNs);
                Ebml.WriteMaster(s, Ebml.Audio, a =>
                {
                    Ebml.WriteFloat(a, Ebml.SamplingFrequency, OpusStream.SampleRate);
                    Ebml.WriteUInt(a, Ebml.Channels, (ulong)stream.Channels);
                });
            }));
            long samples = 0;
            var i = 0;
            while (i < stream.Packets.Count)
            {
                var clusterMs = samples * 1000 / OpusStream.SampleRate;
                Ebml.WriteMaster(segment, Ebml.Cluster, cluster =>
                {
                    Ebml.WriteUInt(cluster, Ebml.Timecode, (ulong)clusterMs);
                    while (i < stream.Packets.Count)
                    {
                        var ms = samples * 1000 / OpusStream.SampleRate;
                        if (ms - clusterMs >= ClusterMs)
                        {
                            break;
                        }
                        var packet = stream.Packets[i];
                        var block = new byte[4 + packet.Length];
                        block[0] = 0x81; // track 1
                        BinaryPrimitives.WriteInt16BigEndian(block.AsSpan(1), (short)(ms - clusterMs));
                        block[3] = 0x80; // keyframe: every Opus packet stands alone
                        packet.CopyTo(block, 4);
                        Ebml.WriteElement(cluster, Ebml.SimpleBlock, block);
                        samples += OpusStream.SamplesIn(packet);
                        i++;
                    }
                });
            }
        });
        return file.ToArray();
    }

    private sealed class Track
    {
        public long Number;
        public string Codec = "";
        public byte[]? Private;
        public long CodecDelayNs = -1;
        public int Channels;
        public long Type;
    }

    /// <summary>The containers the reader walks into; every other element is skipped by its size.</summary>
    private static bool Descends(uint id) => id is Ebml.Segment or Ebml.Tracks or Ebml.TrackEntry or Ebml.Audio or Ebml.Cluster or Ebml.BlockGroup;

    /// <summary>
    /// The Opus packets of the first Opus audio track; null when the file has none (another codec, a video only, or
    /// broken before any track). Reads linearly, so an unknown-size Segment or Cluster (a live recording) is fine.
    /// </summary>
    public static OpusStream? Read(ReadOnlySpan<byte> data)
    {
        var tracks = new List<Track>();
        var blocks = new List<(long Track, byte[] Packet)>();
        Track? current = null;
        var at = 0;
        // Where each open TrackEntry ends, so the fields that follow it belong to the next one.
        var trackEnd = long.MaxValue;
        while (at < data.Length)
        {
            if (current is not null && at >= trackEnd)
            {
                current = null;
                trackEnd = long.MaxValue;
            }
            if (Ebml.ReadId(data, at) is not { } id || Ebml.ReadVint(data, at + id.Length) is not { } size)
            {
                break; // a broken or cut-off tail: keep what was read
            }
            var payloadAt = at + id.Length + size.Length;
            var known = size.Value != Ebml.UnknownSize;
            if (Descends(id.Id))
            {
                if (id.Id == Ebml.TrackEntry)
                {
                    current = new Track();
                    tracks.Add(current);
                    trackEnd = known ? payloadAt + size.Value : long.MaxValue;
                }
                at = payloadAt;
                continue;
            }
            if (!known || payloadAt + size.Value > data.Length)
            {
                break;
            }
            var payload = data.Slice(payloadAt, (int)size.Value);
            switch (id.Id)
            {
                case Ebml.TrackNumber when current is not null:
                    current.Number = (long)Ebml.ReadUInt(payload);
                    break;
                case Ebml.TrackType when current is not null:
                    current.Type = (long)Ebml.ReadUInt(payload);
                    break;
                case Ebml.CodecId when current is not null:
                    current.Codec = Encoding.ASCII.GetString(payload).TrimEnd('\0');
                    break;
                case Ebml.CodecPrivate when current is not null:
                    current.Private = payload.ToArray();
                    break;
                case Ebml.CodecDelay when current is not null:
                    current.CodecDelayNs = (long)Ebml.ReadUInt(payload);
                    break;
                case Ebml.Channels when current is not null:
                    current.Channels = (int)Ebml.ReadUInt(payload);
                    break;
                case Ebml.SimpleBlock or Ebml.Block:
                    ReadBlock(payload, blocks);
                    break;
            }
            at = payloadAt + (int)size.Value;
        }
        var opus = tracks.FirstOrDefault(t => t.Codec == "A_OPUS" && t.Type is 0 or 2);
        if (opus is null)
        {
            return null;
        }
        var head = opus.Private is { } p ? OpusStream.ReadHead(p) : null;
        var channels = head?.Channels ?? opus.Channels;
        if (channels is < 1 or > 2)
        {
            return null;
        }
        // A CodecDelay from a broken or crafted file can be anything (ReadUInt of 8 bytes may even come back negative as a
        // long): the pre-skip stays inside what an OpusHead can say (16 bits), so the multiply never overflows either.
        var preSkip = opus.CodecDelayNs >= 0
            ? (int)Math.Min(ushort.MaxValue, Math.Min(opus.CodecDelayNs, 10_000_000_000L) * OpusStream.SampleRate / 1_000_000_000L)
            : head?.PreSkip ?? OpusStream.DefaultPreSkip;
        var number = opus.Number == 0 ? 1 : opus.Number;
        return new OpusStream(channels, preSkip, [.. blocks.Where(b => b.Track == number).Select(b => b.Packet)]);
    }

    /// <summary>A (Simple)Block: track, 16-bit time, flags, then one frame or several (Xiph, fixed-size or EBML lacing).</summary>
    private static void ReadBlock(ReadOnlySpan<byte> block, List<(long, byte[])> into)
    {
        if (Ebml.ReadVint(block, 0) is not { Value: > 0 } track || block.Length < track.Length + 3)
        {
            return;
        }
        var flags = block[track.Length + 2];
        var at = track.Length + 3;
        var lacing = (flags >> 1) & 3;
        if (lacing == 0)
        {
            into.Add((track.Value, block[at..].ToArray()));
            return;
        }
        if (at >= block.Length)
        {
            return;
        }
        var count = block[at++] + 1;
        var sizes = new long[count];
        switch (lacing)
        {
            case 1: // Xiph
                for (var f = 0; f < count - 1; f++)
                {
                    long n = 0;
                    byte b;
                    do
                    {
                        if (at >= block.Length)
                        {
                            return;
                        }
                        b = block[at++];
                        n += b;
                    } while (b == 255);
                    sizes[f] = n;
                }
                break;
            case 3: // EBML: the first size, then signed differences
                if (Ebml.ReadVint(block, at) is not { } first || first.Value < 0)
                {
                    return;
                }
                sizes[0] = first.Value;
                at += first.Length;
                for (var f = 1; f < count - 1; f++)
                {
                    if (Ebml.ReadVint(block, at) is not { } diff || diff.Value < 0)
                    {
                        return;
                    }
                    var bias = (1L << (7 * diff.Length - 1)) - 1;
                    sizes[f] = sizes[f - 1] + (diff.Value - bias);
                    at += diff.Length;
                }
                break;
            case 2: // fixed: the rest split evenly
                var each = (block.Length - at) / count;
                for (var f = 0; f < count - 1; f++)
                {
                    sizes[f] = each;
                }
                break;
        }
        var used = sizes.Take(count - 1).Sum();
        sizes[count - 1] = block.Length - at - used;
        foreach (var n in sizes)
        {
            if (n < 0 || at + n > block.Length)
            {
                return;
            }
            into.Add((track.Value, block.Slice(at, (int)n).ToArray()));
            at += (int)n;
        }
    }
}
