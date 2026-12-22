using System.Buffers.Binary;

namespace Zinwe.Agent.Core.Audio;

/// <summary>
/// A plain 16-bit PCM WAV: what a decoded voice note is played from (Windows plays WAV everywhere, also where no Opus or
/// WebM support is installed), and the test files the audio tests generate. Little-endian RIFF, one <c>fmt </c> and one
/// <c>data</c> chunk.
/// </summary>
public static class WavFile
{
    public const int HeaderLength = 44;

    public static byte[] Write(ReadOnlySpan<short> samples, int sampleRate, int channels)
    {
        var dataBytes = samples.Length * 2;
        var file = new byte[HeaderLength + dataBytes];
        var s = file.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], 36 + dataBytes);
        "WAVE"u8.CopyTo(s[8..]);
        "fmt "u8.CopyTo(s[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(s[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(s[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[40..], dataBytes);
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(s[(HeaderLength + i * 2)..], samples[i]);
        }
        return file;
    }

    /// <summary>(samples, rate, channels) of a 16-bit PCM WAV (chunks other than fmt / data skipped); null for anything else.</summary>
    public static (short[] Samples, int SampleRate, int Channels)? Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WAVE"u8))
        {
            return null;
        }
        int rate = 0, channels = 0, bits = 0;
        var at = 12;
        while (at + 8 <= file.Length)
        {
            var id = file.Slice(at, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(file[(at + 4)..]);
            if (size < 0 || at + 8 + size > file.Length)
            {
                return null;
            }
            var body = file.Slice(at + 8, size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                if (BinaryPrimitives.ReadInt16LittleEndian(body) != 1)
                {
                    return null;
                }
                channels = BinaryPrimitives.ReadInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(body[14..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (bits != 16 || channels < 1 || rate <= 0)
                {
                    return null;
                }
                var samples = new short[size / 2];
                for (var i = 0; i < samples.Length; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(i * 2)..]);
                }
                return (samples, rate, channels);
            }
            at += 8 + size + (size & 1);
        }
        return null;
    }
}
