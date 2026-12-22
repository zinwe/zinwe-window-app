using System.IO;
using Concentus;
using Concentus.Enums;
using Zinwe.Agent.Core.Audio;

namespace Zinwe.Agent.Tray.Audio;

/// <summary>
/// v1.7 (CHAT-04) · Opus through Concentus (managed; the native opus.dll probe is off, so no DLL is ever loaded from the
/// PATH). Voice notes are 48 kHz mono, 20 ms frames, 32 kbit/s VBR "voip" (about 240 KB for two minutes), written as
/// WebM (L34). Playback decodes WebM or Ogg Opus (D8: what web and phones send) to PCM for a WAV the player can open.
/// </summary>
public static class OpusCodec
{
    public const int Rate = OpusStream.SampleRate;
    public const int FrameSamples = Rate / 50; // 20 ms
    public const int Bitrate = 32_000;
    private const int MaxPacket = 1275;
    private const int MaxFrame = Rate * 120 / 1000; // the longest Opus frame: 120 ms

    static OpusCodec()
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
    }

    /// <summary>A streaming encoder: feed 48 kHz mono samples as they come, then <see cref="Finish"/> for the WebM bytes.</summary>
    public sealed class Encoder
    {
        private readonly IOpusEncoder _opus;
        private readonly List<byte[]> _packets = [];
        private readonly short[] _frame = new short[FrameSamples];
        private readonly byte[] _out = new byte[MaxPacket];
        private int _filled;

        public Encoder()
        {
            _opus = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            _opus.Bitrate = Bitrate;
            _opus.UseVBR = true;
            _opus.Complexity = 5;
            _opus.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
            PreSkip = _opus.Lookahead;
        }

        /// <summary>The encoder's look-ahead in samples: the player skips this much (OpusHead pre-skip / CodecDelay).</summary>
        public int PreSkip { get; }

        /// <summary>Samples taken so far (the recording's length is this over 48000).</summary>
        public long Samples { get; private set; }

        public void Add(ReadOnlySpan<short> samples)
        {
            while (!samples.IsEmpty)
            {
                var n = Math.Min(samples.Length, FrameSamples - _filled);
                samples[..n].CopyTo(_frame.AsSpan(_filled));
                _filled += n;
                Samples += n;
                samples = samples[n..];
                if (_filled == FrameSamples)
                {
                    EncodeFrame();
                }
            }
        }

        private void EncodeFrame()
        {
            var length = _opus.Encode(_frame, FrameSamples, _out, MaxPacket);
            _packets.Add(_out.AsSpan(0, length).ToArray());
            _filled = 0;
        }

        /// <summary>The last partial frame padded with silence, plus the look-ahead flushed; the WebM file's bytes.</summary>
        public byte[] Finish()
        {
            var tail = PreSkip;
            if (_filled > 0)
            {
                Array.Clear(_frame, _filled, FrameSamples - _filled);
                EncodeFrame();
                tail -= FrameSamples - _filled;
            }
            while (tail > 0)
            {
                Array.Clear(_frame);
                EncodeFrame();
                tail -= FrameSamples;
            }
            return WebmOpus.Write(new OpusStream(1, PreSkip, _packets));
        }
    }

    /// <summary>All of <paramref name="pcm"/> (48 kHz mono) as a WebM Opus file.</summary>
    public static byte[] EncodeWebm(ReadOnlySpan<short> pcm)
    {
        var e = new Encoder();
        e.Add(pcm);
        return e.Finish();
    }

    /// <summary>Opus packets to interleaved 48 kHz PCM, the pre-skip dropped. A bad packet plays as silence.</summary>
    public static short[] Decode(OpusStream stream)
    {
        var channels = Math.Clamp(stream.Channels, 1, 2);
        var decoder = OpusCodecFactory.CreateDecoder(Rate, channels);
        var output = new List<short>(stream.Packets.Count * FrameSamples * channels);
        var buffer = new short[MaxFrame * channels];
        foreach (var packet in stream.Packets)
        {
            int got;
            try
            {
                got = decoder.Decode(packet, buffer, MaxFrame, false);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OpusException)
            {
                got = Math.Min(OpusStream.SamplesIn(packet), MaxFrame);
                Array.Clear(buffer);
            }
            output.AddRange(buffer.AsSpan(0, Math.Max(0, got) * channels));
        }
        var skip = Math.Min(output.Count, Math.Max(0, stream.PreSkip) * channels);
        return output.GetRange(skip, output.Count - skip).ToArray();
    }

    /// <summary>
    /// A voice note the player can open: WebM or Ogg Opus decoded to a WAV next to <paramref name="cacheDir"/> (made once per
    /// file), MP4 / M4A as it is (Media Foundation plays AAC). Null when the file can't be read as audio.
    /// </summary>
    public static (string Path, double Seconds)? Playable(string path, string cacheDir)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var kind = AudioFiles.Sniff(bytes);
        if (kind == AudioContainer.Mp4)
        {
            return (path, 0);
        }
        if (AudioFiles.ReadOpus(bytes) is not { Packets.Count: > 0 } opus)
        {
            return null;
        }
        try
        {
            Directory.CreateDirectory(cacheDir);
            var info = new FileInfo(path);
            var wav = System.IO.Path.Combine(cacheDir, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(info.FullName + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks)))[..24] + ".wav");
            if (!File.Exists(wav))
            {
                var pcm = Decode(opus);
                var tmp = wav + ".tmp";
                File.WriteAllBytes(tmp, WavFile.Write(pcm, Rate, Math.Clamp(opus.Channels, 1, 2)));
                File.Move(tmp, wav, overwrite: true);
            }
            return (wav, opus.Seconds);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
