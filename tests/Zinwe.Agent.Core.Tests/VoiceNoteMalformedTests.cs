using System.Buffers.Binary;
using Zinwe.Agent.Core.Audio;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// Review win-n4n6 (wave 10) · findings 5, 10, 18, 19: a voice note comes from someone else's PC, so the readers must
/// return null (never throw, never run past the data) on broken or crafted files: an empty BOS page, cut-off lacing,
/// zero-size pages, a huge CodecDelay, random damage. A "voice note" bigger than any 2-minute recording is a plain file.
/// </summary>
public sealed class VoiceNoteMalformedTests
{
    private const byte Celt20 = 31 << 3;

    private static List<byte[]> Packets(int count)
    {
        var list = new List<byte[]>();
        for (var i = 0; i < count; i++)
        {
            var p = new byte[3 + i % 40];
            p[0] = Celt20;
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(1), (ushort)i);
            list.Add(p);
        }
        return list;
    }

    private static byte[] Page(uint serial, byte type, byte[] lacing, byte[] body)
    {
        var page = new byte[27 + lacing.Length + body.Length];
        "OggS"u8.CopyTo(page);
        page[5] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        page[26] = (byte)lacing.Length;
        lacing.CopyTo(page, 27);
        body.CopyTo(page, 27 + lacing.Length);
        return page;
    }

    [Fact]
    public void An_empty_bos_page_at_the_end_or_in_the_middle_is_skipped_not_read_past()
    {
        // At the very end: segments = 0 and nothing after the header. Before the fix this read data[27] (out of range).
        var alone = Page(7, 0x02, [], []);
        Assert.Null(OggOpus.Read(alone));

        // In the middle: it must not peek at the next page's "OggS" as if it were its own first packet.
        var head = Page(7, 0x02, [19], OpusStream.Head(1, 312));
        var file = (byte[])[.. Page(5, 0x02, [], []), .. head, .. Page(7, 0, [16], [.. "OpusTags"u8, .. new byte[8]]), .. Page(7, 0, [3], [Celt20, 1, 2])];
        var back = OggOpus.Read(file);
        Assert.NotNull(back);
        Assert.Equal(312, back.PreSkip);
        Assert.Single(back.Packets);
    }

    [Fact]
    public void Cut_off_lacing_zero_size_pages_and_random_damage_never_throw()
    {
        var ogg = OggOpus.Write(new OpusStream(1, 312, Packets(80)));
        var webm = WebmOpus.Write(new OpusStream(1, 312, Packets(80)));

        // Cut anywhere (inside a lacing table, a body, a header): whatever was read before stays, nothing throws.
        for (var cut = 0; cut < ogg.Length; cut += 7)
        {
            _ = OggOpus.Read(ogg.AsSpan(0, cut));
        }
        for (var cut = 0; cut < webm.Length; cut += 7)
        {
            _ = WebmOpus.Read(webm.AsSpan(0, cut));
        }

        // Zero-size pages between the real ones (an encoder flushing) change nothing.
        var head = Page(3, 0x02, [19], OpusStream.Head(1, 0));
        var tags = Page(3, 0, [16], [.. "OpusTags"u8, .. new byte[8]]);
        var withEmpty = (byte[])[.. head, .. Page(3, 0, [], []), .. tags, .. Page(3, 0, [], []), .. Page(3, 0, [3], [Celt20, 9, 9]), .. Page(3, 0, [0], [])];
        var read = OggOpus.Read(withEmpty);
        Assert.NotNull(read);
        Assert.Single(read.Packets);

        // Random damage (fixed seed): flipped bytes in both containers never throw; at worst the file is no voice note.
        var random = new Random(4409);
        for (var round = 0; round < 400; round++)
        {
            var source = round % 2 == 0 ? ogg : webm;
            var damaged = (byte[])source.Clone();
            for (var n = 0; n < 1 + round % 12; n++)
            {
                damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            }
            var stream = AudioFiles.ReadOpus(damaged);
            if (stream is not null)
            {
                Assert.InRange(stream.PreSkip, 0, ushort.MaxValue);
                Assert.InRange(stream.Channels, 1, 2);
            }
        }
    }

    [Fact]
    public void A_huge_or_wrapped_codec_delay_stays_inside_what_an_opus_head_can_say()
    {
        static byte[] WithDelay(ulong ns)
        {
            using var s = new MemoryStream();
            Ebml.WriteMaster(s, Ebml.Header, h => Ebml.WriteString(h, Ebml.DocType, "webm"));
            Ebml.WriteMaster(s, Ebml.Segment, seg =>
            {
                Ebml.WriteMaster(seg, Ebml.Tracks, t => Ebml.WriteMaster(t, Ebml.TrackEntry, e =>
                {
                    Ebml.WriteUInt(e, Ebml.TrackNumber, 1);
                    Ebml.WriteUInt(e, Ebml.TrackType, 2);
                    Ebml.WriteString(e, Ebml.CodecId, "A_OPUS");
                    Ebml.WriteElement(e, Ebml.CodecPrivate, OpusStream.Head(1, 312));
                    Ebml.WriteUInt(e, Ebml.CodecDelay, ns);
                }));
                Ebml.WriteMaster(seg, Ebml.Cluster, c =>
                {
                    Ebml.WriteUInt(c, Ebml.Timecode, 0);
                    Ebml.WriteElement(c, Ebml.SimpleBlock, [0x81, 0, 0, 0x80, Celt20, 1, 2]);
                });
            });
            return s.ToArray();
        }

        Assert.Equal(312, WebmOpus.Read(WithDelay(6_500_000))!.PreSkip); // 6.5 ms, as the tray writes
        Assert.Equal(ushort.MaxValue, WebmOpus.Read(WithDelay(5_000_000_000_000))!.PreSkip); // 5000 s: no overflow, capped
        var wrapped = WebmOpus.Read(WithDelay(ulong.MaxValue)); // reads back as a negative long
        Assert.NotNull(wrapped);
        Assert.InRange(wrapped.PreSkip, 0, ushort.MaxValue);
    }

    [Fact]
    public void A_voice_note_bigger_than_any_two_minute_recording_is_a_plain_file()
    {
        ChatFile Note(long size) => new("v1", VoiceNotes.FileName, size, VoiceNotes.Mime, ChatFile.AudioKind, DurationS: 14);

        Assert.True(VoiceNotes.IsVoiceNote(Note(56_000)));
        Assert.True(VoiceNotes.IsVoiceNote(Note(VoiceNotes.MaxPlayBytes)));
        Assert.False(VoiceNotes.IsVoiceNote(Note(VoiceNotes.MaxPlayBytes + 1))); // a 1 GB "voice note" claiming 14 s
        Assert.DoesNotContain("Voice note ·", ChatFiles.Preview(Note(VoiceNotes.MaxPlayBytes + 1)), StringComparison.Ordinal);
        Assert.True(VoiceNotes.MaxStreamSeconds > VoiceNotes.MaxSeconds && VoiceNotes.MaxDecodeSeconds > VoiceNotes.MaxSeconds);
    }

    [Fact]
    public void The_bubble_and_its_play_button_read_as_the_board_says()
    {
        Assert.Equal("Voice note from Priya, 0:14", VoiceNotes.BubbleName("Priya", 14.6));
        Assert.Equal("Voice note from you, 2:00", VoiceNotes.BubbleName("you", 120));
        Assert.Equal("Voice note from someone, 0:00", VoiceNotes.BubbleName(null, null));
        Assert.Equal(("Play the voice note", "Pause the voice note"), (VoiceNotes.PlayName, VoiceNotes.PauseName));
    }
}
