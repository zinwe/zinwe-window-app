using System.IO;
using System.Runtime.InteropServices;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Audio;

/// <summary>The microphone, as the recorder sees it (tests use a fake that feeds a sine wave).</summary>
public interface IVoiceCapture : IDisposable
{
    /// <summary>Start; <paramref name="samples"/> gets 48 kHz mono blocks on a capture thread. Throws <see cref="VoiceCaptureException"/>.</summary>
    void Start(Action<short[]> samples);

    /// <summary>Stop and let go of the device (blocks already taken have been delivered).</summary>
    void Stop();
}

/// <summary>The mic can't be used; <see cref="Exception.Message"/> is the sentence to show.</summary>
public sealed class VoiceCaptureException(string message) : Exception(message);

/// <summary>
/// v1.7 (CHAT-04) · the default microphone through winmm's waveIn (in every Windows, no package): 48 kHz, 16-bit mono
/// through the wave mapper, ten 100 ms buffers (a second of slack for a late capture thread), an event and one capture
/// thread. Buffers come back in the order they were queued, so they are drained in that ring order (<see cref="CaptureRing"/>),
/// never by array index. When Windows' microphone privacy switch blocks desktop apps the open is refused before it is
/// tried (<see cref="MicConsent"/>); a PC that still opens and delivers silence gets a hint from the model. Windows shows
/// its own "microphone in use" icon while this runs.
/// </summary>
public sealed partial class WaveInCapture : IVoiceCapture
{
    internal const int Buffers = 10;
    private const int BufferSamples = OpusCodec.Rate / 10;
    private const uint WaveMapper = unchecked((uint)-1);
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;
    private const int MmNoError = 0, MmAllocated = 4, MmBadDeviceId = 2, MmNoDriver = 6;

    private IntPtr _handle;
    private IntPtr[] _headers = [];
    private IntPtr[] _data = [];
    private AutoResetEvent? _signal;
    private Thread? _thread;
    private volatile bool _running;
    private Action<short[]>? _sink;
    private readonly CaptureRing _ring = new(Buffers);
    private readonly Lock _drain = new();

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
    private static readonly int FlagsAt = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));
    private static readonly int RecordedAt = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.BytesRecorded));

    [LibraryImport("winmm.dll")]
    private static partial int waveInGetNumDevs();

    [LibraryImport("winmm.dll")]
    private static partial int waveInOpen(out IntPtr handle, uint device, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);

    [LibraryImport("winmm.dll")]
    private static partial int waveInPrepareHeader(IntPtr handle, IntPtr header, int size);

    [LibraryImport("winmm.dll")]
    private static partial int waveInUnprepareHeader(IntPtr handle, IntPtr header, int size);

    [LibraryImport("winmm.dll")]
    private static partial int waveInAddBuffer(IntPtr handle, IntPtr header, int size);

    [LibraryImport("winmm.dll")]
    private static partial int waveInStart(IntPtr handle);

    [LibraryImport("winmm.dll")]
    private static partial int waveInReset(IntPtr handle);

    [LibraryImport("winmm.dll")]
    private static partial int waveInClose(IntPtr handle);

    public void Start(Action<short[]> samples)
    {
        if (_running)
        {
            return;
        }
        if (MicConsent.Denied(MicConsent.ReadRegistry))
        {
            throw new VoiceCaptureException(VoiceNotes.NoMicText); // Settings › Privacy › Microphone is off for desktop apps
        }
        if (waveInGetNumDevs() == 0)
        {
            throw new VoiceCaptureException(VoiceNotes.NoDeviceText);
        }
        _sink = samples;
        _signal = new AutoResetEvent(false);
        var format = new WaveFormat
        {
            FormatTag = 1, Channels = 1, SamplesPerSec = OpusCodec.Rate, AvgBytesPerSec = OpusCodec.Rate * 2, BlockAlign = 2, BitsPerSample = 16,
        };
        var opened = waveInOpen(out _handle, WaveMapper, ref format, _signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
        if (opened != MmNoError)
        {
            _signal.Dispose();
            _signal = null;
            _handle = IntPtr.Zero;
            throw new VoiceCaptureException(opened switch
            {
                MmAllocated => VoiceNotes.MicBusyText,
                MmBadDeviceId or MmNoDriver => VoiceNotes.NoDeviceText,
                _ => VoiceNotes.NoMicText,
            });
        }
        _ring.Reset();
        _headers = new IntPtr[Buffers];
        _data = new IntPtr[Buffers];
        for (var i = 0; i < Buffers; i++)
        {
            _data[i] = Marshal.AllocHGlobal(BufferSamples * 2);
            _headers[i] = Marshal.AllocHGlobal(HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = _data[i], BufferLength = BufferSamples * 2 }, _headers[i], false);
            waveInPrepareHeader(_handle, _headers[i], HeaderSize);
            waveInAddBuffer(_handle, _headers[i], HeaderSize);
        }
        _running = true;
        _thread = new Thread(Pump) { IsBackground = true, Name = "Zinwe voice capture" };
        _thread.Start();
        if (waveInStart(_handle) != MmNoError)
        {
            Stop();
            throw new VoiceCaptureException(VoiceNotes.NoMicText);
        }
    }

    private void Pump()
    {
        while (_running)
        {
            _signal?.WaitOne(200);
            Drain(requeue: true);
        }
    }

    private void Drain(bool requeue)
    {
        lock (_drain)
        {
            var headers = _headers;
            if (headers.Length == 0)
            {
                return;
            }
            _ring.Drain(i => (Marshal.ReadInt32(headers[i], FlagsAt) & WhdrDone) != 0, i =>
            {
                var header = headers[i];
                var bytes = Marshal.ReadInt32(header, RecordedAt);
                if (bytes > 0)
                {
                    var block = new short[bytes / 2];
                    Marshal.Copy(Marshal.ReadIntPtr(header), block, 0, block.Length);
                    _sink?.Invoke(block);
                }
                Marshal.WriteInt32(header, FlagsAt, Marshal.ReadInt32(header, FlagsAt) & ~(int)WhdrDone);
                Marshal.WriteInt32(header, RecordedAt, 0);
                if (requeue && _running)
                {
                    waveInAddBuffer(_handle, header, HeaderSize); // back to the end of the queue: the ring's last slot again
                }
            });
        }
    }

    public void Stop()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }
        _running = false;
        _signal?.Set();
        _thread?.Join(1000);
        waveInReset(_handle); // returns the buffers still queued, marked done
        Drain(requeue: false);
        lock (_drain)
        {
            foreach (var header in _headers)
            {
                waveInUnprepareHeader(_handle, header, HeaderSize);
            }
            waveInClose(_handle);
            _handle = IntPtr.Zero;
            foreach (var p in _headers.Concat(_data))
            {
                Marshal.FreeHGlobal(p);
            }
            _headers = [];
            _data = [];
        }
        _signal?.Dispose();
        _signal = null;
        _sink = null;
    }

    public void Dispose() => Stop();
}

/// <summary>
/// The order winmm gives buffers back in: the order they were queued. All are queued 0…n-1 at the start and each goes back
/// to the end of the queue once read, so the next one due is always the one after the last read, round the ring. Draining
/// by array index instead would read buffer 0 (newer) before buffer n-1 (older) when both are done after a late wake-up.
/// </summary>
internal sealed class CaptureRing(int count)
{
    private int _next;

    /// <summary>The buffer that comes back next.</summary>
    public int Next => _next;

    public void Reset() => _next = 0;

    /// <summary>From the next one due, take every finished buffer in queue order; stop at the first that isn't done.</summary>
    public int Drain(Func<int, bool> done, Action<int> take)
    {
        var taken = 0;
        while (taken < count && done(_next))
        {
            take(_next);
            _next = (_next + 1) % count;
            taken++;
        }
        return taken;
    }
}

/// <summary>
/// Windows' microphone privacy switches (Settings › Privacy › Microphone): "Microphone access" for the PC, and for this
/// user "Let apps access your microphone" and "Let desktop apps access your microphone". Any of them off ("Deny") and a
/// desktop app's waveIn either fails as "in use" or records silence, so the tray says where to turn it on before trying.
/// </summary>
public static class MicConsent
{
    private const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>(hive, key) pairs read, in order: the PC's switch, the user's, the user's desktop-apps switch.</summary>
    public static readonly IReadOnlyList<(bool Machine, string Key)> Keys =
        [(true, Store), (false, Store), (false, Store + @"\NonPackaged")];

    /// <summary>True when any switch says Deny. <paramref name="read"/> gives a key's "Value" (null when it isn't there).</summary>
    public static bool Denied(Func<bool, string, string?> read)
    {
        foreach (var (machine, key) in Keys)
        {
            if (string.Equals(read(machine, key)?.Trim(), "Deny", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The real registry; unreadable = not denied (the open then says what it can).</summary>
    public static string? ReadRegistry(bool machine, string key)
    {
        try
        {
            using var k = (machine ? Microsoft.Win32.Registry.LocalMachine : Microsoft.Win32.Registry.CurrentUser).OpenSubKey(key);
            return k?.GetValue("Value") as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
