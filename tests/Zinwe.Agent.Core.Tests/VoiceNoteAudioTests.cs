using System.Buffers.Binary;
using System.Text;
using Zinwe.Agent.Core.Audio;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.7 · CHAT-04 · voice notes: the WebM writer and reader, the Ogg reader (Firefox / phones), the WAV the player plays,
/// the file sniffing and the shared rules and words (DECISIONS L34/L35, core C46). Every file here is generated: no
/// microphone and no sample download.
/// </summary>
public sealed class VoiceNoteAudioTests
{
    // TOC bytes: CELT 20 ms mono one frame (960 samples), SILK 20 ms (960), SILK 60 ms (2880), CELT 10 ms two frames (960).
    private const byte Celt20 = 31 << 3;
    private const byte Silk20 = 1 << 3;
    private const byte Silk60 = 3 << 3;
    private const byte Celt10Two = (30 << 3) | 1;

    /// <summary><paramref name="count"/> fake 20 ms packets of varied sizes, each one's bytes telling its index.</summary>
    private static List<byte[]> Packets(int count, byte toc = Celt20)
    {
        var list = new List<byte[]>();
        for (var i = 0; i < count; i++)
        {
            var p = new byte[3 + i % 90];
            p[0] = toc;
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(1), (ushort)i);
            list.Add(p);
        }
        return list;
    }

    [Fact]
    public void A_two_minute_note_written_as_webm_reads_back_packet_for_packet()
    {
        var packets = Packets(6000); // 6000 × 20 ms = 2 minutes
        var stream = new OpusStream(1, OpusStream.DefaultPreSkip, packets);
        var file = WebmOpus.Write(stream);

        Assert.Equal(AudioContainer.WebM, AudioFiles.Sniff(file));
        var back = AudioFiles.ReadOpus(file);
        Assert.NotNull(back);
        Assert.Equal(1, back.Channels);
        Assert.Equal(OpusStream.DefaultPreSkip, back.PreSkip);
        Assert.Equal(packets.Count, back.Packets.Count);
        Assert.True(packets.Zip(back.Packets).All(p => p.First.AsSpan().SequenceEqual(p.Second)));
        Assert.InRange(back.Seconds, 119.9, 120.0);
        // 2 minutes need 24 clusters of 5 s (each block's time is a 16-bit offset from its cluster's).
        Assert.Equal(24, Count(file, Ebml.Cluster));
        Assert.True(file.AsSpan().IndexOf("A_OPUS"u8) > 0);
    }

    [Fact]
    public void The_webm_says_its_length_and_keeps_the_opus_head()
    {
        var file = WebmOpus.Write(new OpusStream(1, 312, Packets(150))); // 3 s
        var duration = FindPayload(file, Ebml.Duration);
        Assert.Equal(3000 - 6.5, Ebml.ReadFloat(duration), 1); // the sound less the encoder's 6.5 ms pre-skip
        var head = FindPayload(file, Ebml.CodecPrivate);
        Assert.Equal((1, 312), OpusStream.ReadHead(head)!.Value);
        Assert.Equal(6_500_000UL, Ebml.ReadUInt(FindPayload(file, Ebml.CodecDelay)));
    }

    [Fact]
    public void A_live_recording_with_unknown_sizes_from_a_browser_reads()
    {
        // Chrome's MediaRecorder: Segment and Clusters of unknown size, no CodecDelay (the OpusHead's pre-skip counts), a
        // Void, then a Cues element after the last Cluster.
        var packets = Packets(60, Silk20);
        using var s = new MemoryStream();
        Ebml.WriteMaster(s, Ebml.Header, h => Ebml.WriteString(h, Ebml.DocType, "webm"));
        Ebml.WriteId(s, Ebml.Segment);
        s.Write([0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]); // unknown size
        Ebml.WriteMaster(s, Ebml.Info, i => Ebml.WriteUInt(i, Ebml.TimecodeScale, 1_000_000));
        Ebml.WriteMaster(s, Ebml.Tracks, t => Ebml.WriteMaster(t, Ebml.TrackEntry, e =>
        {
            Ebml.WriteUInt(e, Ebml.TrackNumber, 1);
            Ebml.WriteUInt(e, Ebml.TrackType, 2);
            Ebml.WriteString(e, Ebml.CodecId, "A_OPUS");
            Ebml.WriteElement(e, Ebml.CodecPrivate, OpusStream.Head(1, 0));
        }));
        Ebml.WriteElement(s, 0xEC, new byte[7]); // Void
        for (var c = 0; c < 3; c++)
        {
            Ebml.WriteId(s, Ebml.Cluster);
            s.WriteByte(0xFF); // unknown size, 1 byte
            Ebml.WriteUInt(s, Ebml.Timecode, (ulong)(c * 400));
            for (var i = 0; i < 20; i++)
            {
                var p = packets[c * 20 + i];
                Ebml.WriteElement(s, Ebml.SimpleBlock, [0x81, 0, (byte)(i * 20), 0x80, .. p]);
            }
        }
        Ebml.WriteMaster(s, Ebml.Cues, q => Ebml.WriteUInt(q, 0xBB, 1));

        var back = WebmOpus.Read(s.ToArray());
        Assert.NotNull(back);
        Assert.Equal(0, back.PreSkip);
        Assert.Equal(60, back.Packets.Count);
        Assert.True(packets.Zip(back.Packets).All(p => p.First.AsSpan().SequenceEqual(p.Second)));
    }

    [Theory]
    [InlineData(1)] // Xiph
    [InlineData(2)] // fixed size
    [InlineData(3)] // EBML
    public void Laced_blocks_in_a_block_group_split_into_their_packets(int lacing)
    {
        var frames = lacing == 2
            ? new[] { Frame(40, 1), Frame(40, 2), Frame(40, 3) }
            : [Frame(300, 1), Frame(12, 2), Frame(260, 3), Frame(5, 4)];
        var block = new List<byte> { 0x81, 0, 0, (byte)(lacing << 1), (byte)(frames.Length - 1) };
        if (lacing == 1)
        {
            foreach (var f in frames[..^1])
            {
                var n = f.Length;
                while (n >= 255)
                {
                    block.Add(255);
                    n -= 255;
                }
                block.Add((byte)n);
            }
        }
        else if (lacing == 3)
        {
            using var sizes = new MemoryStream();
            Ebml.WriteSize(sizes, frames[0].Length);
            for (var i = 1; i < frames.Length - 1; i++)
            {
                // A signed difference: 2-byte vint with bias 8191.
                var diff = frames[i].Length - frames[i - 1].Length + 8191;
                sizes.Write([(byte)(0x40 | (diff >> 8)), (byte)diff]);
            }
            block.AddRange(sizes.ToArray());
        }
        foreach (var f in frames)
        {
            block.AddRange(f);
        }
        using var s = new MemoryStream();
        Ebml.WriteMaster(s, Ebml.Header, h => Ebml.WriteString(h, Ebml.DocType, "webm"));
        Ebml.WriteMaster(s, Ebml.Segment, seg =>
        {
            Ebml.WriteMaster(seg, Ebml.Tracks, t => Ebml.WriteMaster(t, Ebml.TrackEntry, e =>
            {
                Ebml.WriteUInt(e, Ebml.TrackNumber, 1);
                Ebml.WriteString(e, Ebml.CodecId, "A_OPUS");
                Ebml.WriteMaster(e, Ebml.Audio, a => Ebml.WriteUInt(a, Ebml.Channels, 2));
            }));
            Ebml.WriteMaster(seg, Ebml.Cluster, c =>
            {
                Ebml.WriteUInt(c, Ebml.Timecode, 0);
                Ebml.WriteMaster(c, Ebml.BlockGroup, g => Ebml.WriteElement(g, Ebml.Block, block.ToArray()));
            });
        });

        var back = WebmOpus.Read(s.ToArray());
        Assert.NotNull(back);
        Assert.Equal(2, back.Channels); // no OpusHead: the track's Channels
        Assert.Equal(OpusStream.DefaultPreSkip, back.PreSkip);
        Assert.Equal(frames.Length, back.Packets.Count);
        Assert.True(frames.Zip(back.Packets).All(p => p.First.AsSpan().SequenceEqual(p.Second)));
    }

    private static byte[] Frame(int length, byte mark)
    {
        var f = new byte[length];
        f[0] = Celt20;
        Array.Fill(f, mark, 1, length - 1);
        return f;
    }

    [Fact]
    public void A_webm_without_opus_or_cut_off_early_is_no_voice_note()
    {
        using var vorbis = new MemoryStream();
        Ebml.WriteMaster(vorbis, Ebml.Header, h => Ebml.WriteString(h, Ebml.DocType, "webm"));
        Ebml.WriteMaster(vorbis, Ebml.Segment, seg => Ebml.WriteMaster(seg, Ebml.Tracks, t => Ebml.WriteMaster(t, Ebml.TrackEntry, e =>
        {
            Ebml.WriteUInt(e, Ebml.TrackNumber, 1);
            Ebml.WriteString(e, Ebml.CodecId, "A_VORBIS");
        })));
        Assert.Null(AudioFiles.ReadOpus(vorbis.ToArray()));

        var good = WebmOpus.Write(new OpusStream(1, 312, Packets(100)));
        Assert.Null(AudioFiles.ReadOpus(good.AsSpan(0, 40))); // only the EBML header
        var half = AudioFiles.ReadOpus(good.AsSpan(0, good.Length / 2));
        Assert.NotNull(half); // a cut-off tail keeps what was read
        Assert.InRange(half.Packets.Count, 1, 99);
        Assert.Null(AudioFiles.ReadOpus([]));
        Assert.Null(AudioFiles.ReadOpus("hello world, not a sound"u8));
    }

    [Fact]
    public void An_ogg_opus_note_from_firefox_or_a_phone_reads_back()
    {
        var packets = Packets(250, Silk60).Select((p, i) => i % 50 == 0 ? p.Concat(new byte[600]).ToArray() : p).ToList(); // some > 255 bytes
        var file = OggOpus.Write(new OpusStream(2, 3840, packets));

        Assert.Equal(AudioContainer.Ogg, AudioFiles.Sniff(file));
        var back = AudioFiles.ReadOpus(file);
        Assert.NotNull(back);
        Assert.Equal(2, back.Channels);
        Assert.Equal(3840, back.PreSkip);
        Assert.Equal(packets.Count, back.Packets.Count);
        Assert.True(packets.Zip(back.Packets).All(p => p.First.AsSpan().SequenceEqual(p.Second)));
        Assert.Equal((250 * 2880 - 3840) / 48000.0, back.Seconds, 3);
    }

    [Fact]
    public void An_ogg_packet_running_over_two_pages_is_joined_and_other_streams_are_ignored()
    {
        // Page 1: OpusHead (BOS) of stream 7; page 2: a Vorbis-looking BOS of stream 9; page 3: OpusTags; page 4: a 300-byte
        // packet's first 255 bytes; page 5 (continued): its last 45 bytes, then one more packet; page 6: stream 9's data.
        var big = Frame(300, 7);
        var small = Frame(20, 8);
        using var s = new MemoryStream();
        Page(s, 7, 0x02, [19], OpusStream.Head(1, 120));
        Page(s, 9, 0x02, [7], "\x01vorbis"u8.ToArray());
        Page(s, 7, 0, [16], [.. "OpusTags"u8, .. new byte[8]]);
        Page(s, 7, 0, [255], big[..255]);
        Page(s, 7, 0x01, [45, 20], [.. big[255..], .. small]);
        Page(s, 9, 0, [3], [1, 2, 3]);

        var back = OggOpus.Read(s.ToArray());
        Assert.NotNull(back);
        Assert.Equal(120, back.PreSkip);
        Assert.Equal(2, back.Packets.Count);
        Assert.Equal(big, back.Packets[0]);
        Assert.Equal(small, back.Packets[1]);
    }

    private static void Page(Stream s, uint serial, byte type, byte[] lacing, byte[] body)
    {
        var page = new byte[27 + lacing.Length + body.Length];
        "OggS"u8.CopyTo(page);
        page[5] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        page[26] = (byte)lacing.Length;
        lacing.CopyTo(page, 27);
        body.CopyTo(page, 27 + lacing.Length);
        s.Write(page);
    }

    [Fact]
    public void The_ogg_checksum_is_the_ogg_crc()
    {
        // A known Ogg CRC: the 4 bytes "OggS" with polynomial 0x04C11DB7, init 0, no reflection.
        Assert.Equal(0x5FB0A94Fu, OggOpus.Crc("OggS"u8));
        var file = OggOpus.Write(new OpusStream(1, 312, Packets(2)));
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(22));
        var copy = file[..(27 + 1 + 19)];
        copy.AsSpan(22, 4).Clear();
        Assert.Equal(OggOpus.Crc(copy), crc);
    }

    [Fact]
    public void An_mp4_or_m4a_from_an_iphone_is_left_to_windows()
    {
        byte[] m4a = [0, 0, 0, 0x20, .. "ftypM4A "u8, 0, 0, 0, 0];
        Assert.Equal(AudioContainer.Mp4, AudioFiles.Sniff(m4a));
        Assert.Null(AudioFiles.ReadOpus(m4a));
        Assert.Equal(AudioContainer.Unknown, AudioFiles.Sniff("ID3\x03"u8));
    }

    [Fact]
    public void A_wav_written_for_the_player_reads_back()
    {
        var samples = Enumerable.Range(0, 4800).Select(i => (short)(Math.Sin(i * 2 * Math.PI * 440 / 48000) * 12000)).ToArray();
        var wav = WavFile.Write(samples, 48000, 1);
        Assert.Equal(44 + 9600, wav.Length);
        var back = WavFile.Read(wav);
        Assert.NotNull(back);
        Assert.Equal(48000, back.Value.SampleRate);
        Assert.Equal(1, back.Value.Channels);
        Assert.Equal(samples, back.Value.Samples);
        Assert.Null(WavFile.Read("RIFF\0\0\0\0AVI "u8));
    }

    [Theory]
    [InlineData(Celt20, 960)]
    [InlineData(Silk20, 960)]
    [InlineData(Silk60, 2880)]
    [InlineData(Celt10Two, 960)]
    public void Each_packet_says_how_long_it_is(byte toc, int samples)
    {
        Assert.Equal(samples, OpusStream.SamplesIn([toc, 0, 0]));
        Assert.Equal(0, OpusStream.SamplesIn([]));
        // Code 3: the frame count is in the second byte (here 3 frames of 20 ms CELT).
        Assert.Equal(2880, OpusStream.SamplesIn([Celt20 | 3, 3]));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(126, 1)]
    [InlineData(127, 2)] // all ones in one byte means "unknown size"
    [InlineData(16382, 2)]
    [InlineData(16383, 3)]
    [InlineData(5_000_000, 4)]
    public void Ebml_sizes_take_the_fewest_bytes_and_never_look_unknown(long size, int bytes)
    {
        using var s = new MemoryStream();
        Ebml.WriteSize(s, size);
        Assert.Equal(bytes, s.Length);
        Assert.Equal((size, bytes), Ebml.ReadVint(s.ToArray(), 0)!.Value);
    }

    [Fact]
    public void An_opus_head_with_more_than_two_channels_is_not_played()
    {
        var head = OpusStream.Head(1, 312);
        head[9] = 6;
        Assert.Null(OpusStream.ReadHead(head));
        Assert.Null(OpusStream.ReadHead("OpusTags"u8));
    }

    // ---- The shared rules and words (same as the web's voiceNote.ts) ----------------------------------------------------

    [Fact]
    public void Only_audio_with_a_length_and_a_voice_notes_name_plays_as_a_voice_note()
    {
        var note = new ChatFile("7f0c", "Voice note.webm", 1000, "audio/webm", ChatFile.AudioKind, DurationS: 14);
        Assert.True(VoiceNotes.IsVoiceNote(note));
        Assert.True(VoiceNotes.IsVoiceNote(note with { Name = "rec.OGA" }));
        Assert.True(VoiceNotes.IsVoiceNote(note with { Name = "Voice note.m4a" }));
        Assert.False(VoiceNotes.IsVoiceNote(note with { Name = "song.mp3" })); // music stays a file card
        Assert.False(VoiceNotes.IsVoiceNote(note with { DurationS = null }));
        Assert.False(VoiceNotes.IsVoiceNote(note with { Kind = ChatFile.VideoKind })); // an older backend: webm = video
        Assert.False(VoiceNotes.IsVoiceNote(null));
    }

    [Fact]
    public void The_player_reads_m_ss_and_steps_its_speed()
    {
        Assert.Equal("0:00", VoiceNotes.Clock(-3));
        Assert.Equal("0:07", VoiceNotes.Clock(7.9));
        Assert.Equal("2:00", VoiceNotes.Clock(120));
        Assert.Equal("0:18", VoiceNotes.PlayerTime(0, 18, started: false));
        Assert.Equal("0:07 / 0:18", VoiceNotes.PlayerTime(7.2, 18, started: true));
        Assert.Equal(1.5, VoiceNotes.NextSpeed(1));
        Assert.Equal(2, VoiceNotes.NextSpeed(1.5));
        Assert.Equal(1, VoiceNotes.NextSpeed(2));
        Assert.Equal(1, VoiceNotes.NextSpeed(3));
        Assert.Equal(new[] { "1×", "1.5×", "2×" }, VoiceNotes.Speeds.Select(VoiceNotes.SpeedLabel));
        Assert.Equal("Voice note · 0:14", VoiceNotes.PreviewText(14.6));
        Assert.Equal("Plays when Fatima’s PC is on", VoiceNotes.PlaysWhenText("Fatima"));
        Assert.Equal("Recording. Release the mic to send to Ananya.", VoiceNotes.HoldRecordingText("Ananya"));
    }

    [Theory]
    [InlineData(150, 0, 150, VoiceRelease.Keep)] // a click: record on, with Cancel and Send (L35)
    [InlineData(2000, 0, 2000, VoiceRelease.Send)] // held and let go
    [InlineData(2000, 96, 2000, VoiceRelease.Cancel)] // slid left far enough
    [InlineData(150, 120, 150, VoiceRelease.Cancel)]
    [InlineData(500, 10, 500, VoiceRelease.TooShort)] // held, but under 0.7 s of sound
    public void Letting_go_of_the_mic(double held, double slid, double recorded, VoiceRelease expected) =>
        Assert.Equal(expected, VoiceNotes.OnRelease(held, slid, recorded));

    [Fact]
    public void The_length_sent_is_rounded_capped_and_never_zero()
    {
        Assert.Equal(1, VoiceNotes.Seconds(200));
        Assert.Equal(2.8, VoiceNotes.Seconds(2830));
        Assert.Equal(120, VoiceNotes.Seconds(125_000));
    }

    [Fact]
    public void The_bars_of_a_note_look_the_same_as_on_the_web()
    {
        // Same seed through the web's waveBars (src/lib/voiceNote.ts), run under node: [0.3,0.2,0.21,0.3,0.21,0.52,0.22,0.43].
        Assert.Equal(new[] { 0.3, 0.2, 0.21, 0.3, 0.21, 0.52, 0.22, 0.43 }, VoiceNotes.WaveBars("7f0c2b1e-0000-4000-8000-000000000001", 8));
        Assert.Equal(36, VoiceNotes.WaveBars("x").Count);
        Assert.Equal(0, VoiceNotes.PlayedBars(0, 18, 36));
        Assert.Equal(14, VoiceNotes.PlayedBars(7, 18, 36));
        Assert.Equal(36, VoiceNotes.PlayedBars(30, 18, 36));
        var live = VoiceNotes.LiveBars([0.5, 2, double.NaN], 5);
        Assert.Equal(new[] { 0.08, 0.08, 0.5, 1, 0.08 }, live);
    }

    [Fact]
    public void The_level_of_silence_is_zero_and_of_a_loud_tone_near_one()
    {
        Assert.Equal(0, VoiceNotes.Level(new short[480]));
        var loud = Enumerable.Range(0, 480).Select(i => (short)(Math.Sin(i * 0.2) * 30000)).ToArray();
        Assert.InRange(VoiceNotes.Level(loud), 0.95, 1);
        Assert.Equal(0, VoiceNotes.Level([]));
    }

    private static int Count(byte[] file, uint id)
    {
        var needle = new byte[Ebml.IdLength(id)];
        for (var i = 0; i < needle.Length; i++)
        {
            needle[i] = (byte)(id >> (8 * (needle.Length - 1 - i)));
        }
        var count = 0;
        for (var i = 0; i + needle.Length <= file.Length; i++)
        {
            if (file.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                count++;
            }
        }
        return count;
    }


    private static byte[] FindPayload(byte[] file, uint id)
    {
        var length = Ebml.IdLength(id);
        for (var i = 0; i + length < file.Length; i++)
        {
            if (Ebml.ReadId(file, i) is { } found && found.Id == id && found.Length == length && Ebml.ReadVint(file, i + length) is { Value: >= 0 } size
                && i + length + size.Length + size.Value <= file.Length)
            {
                return file[(i + length + size.Length)..(i + length + size.Length + (int)size.Value)];
            }
        }
        throw new InvalidOperationException("not found: " + Encoding.ASCII.GetString(BitConverter.GetBytes(id)));
    }
}
