using System.Globalization;
using System.IO;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Audio;

/// <summary>
/// v1.7 (CHAT-04) · one voice note being recorded: the mic's samples go straight into the Opus encoder (nothing raw is
/// kept), the level of each block feeds the live bars, and at 2 minutes (L34) it stops taking sound and says so
/// (<see cref="Capped"/>). <see cref="Finish"/> writes <c>voice-….webm</c> into the member's own voice-notes folder.
/// </summary>
public sealed class VoiceRecorder : IDisposable
{
    private const int MaxSamples = VoiceNotes.MaxSeconds * OpusCodec.Rate;

    private readonly IVoiceCapture _capture;
    private readonly string _folder;
    private readonly Lock _lock = new();
    private readonly List<double> _levels = [];
    private OpusCodec.Encoder? _encoder = new();
    private bool _started;

    public VoiceRecorder(IVoiceCapture capture, string folder)
    {
        _capture = capture;
        _folder = folder;
    }

    /// <summary>Some sound came in, or the cap was reached (raised on the capture thread).</summary>
    public event Action? Changed;

    /// <summary>The recording reached 2 minutes: nothing more is taken.</summary>
    public bool Capped { get; private set; }

    /// <summary>How much sound is in, in milliseconds.</summary>
    public double ElapsedMs
    {
        get
        {
            lock (_lock)
            {
                return (_encoder?.Samples ?? 0) * 1000.0 / OpusCodec.Rate;
            }
        }
    }

    /// <summary>The loudest 50 ms so far (0…1): still 0 after a second or two = the mic gives nothing (muted, or blocked).</summary>
    public double PeakLevel
    {
        get
        {
            lock (_lock)
            {
                return _peak;
            }
        }
    }

    private double _peak;

    /// <summary>The level of each block so far (0…1), newest last.</summary>
    public IReadOnlyList<double> Levels
    {
        get
        {
            lock (_lock)
            {
                return [.. _levels.Skip(Math.Max(0, _levels.Count - 48))];
            }
        }
    }

    /// <summary>Open the mic. Throws <see cref="VoiceCaptureException"/> with the sentence to show.</summary>
    public void Start()
    {
        _capture.Start(OnSamples);
        _started = true;
    }

    private void OnSamples(short[] block)
    {
        lock (_lock)
        {
            if (_encoder is null || Capped)
            {
                return;
            }
            var room = (int)Math.Min(block.Length, MaxSamples - _encoder.Samples);
            _encoder.Add(block.AsSpan(0, room));
            for (var at = 0; at < room; at += OpusCodec.Rate / 20)
            {
                var level = VoiceNotes.Level(block.AsSpan(at, Math.Min(OpusCodec.Rate / 20, room - at)));
                _levels.Add(level);
                _peak = Math.Max(_peak, level);
            }
            Capped = _encoder.Samples >= MaxSamples;
        }
        Changed?.Invoke();
    }

    /// <summary>Stop and write the note: (its path, its length in seconds). Null when nothing came in or it can't be written.</summary>
    public (string Path, double Seconds)? Finish()
    {
        StopCapture();
        OpusCodec.Encoder? encoder;
        lock (_lock)
        {
            encoder = _encoder;
            _encoder = null;
        }
        if (encoder is not { Samples: > 0 })
        {
            return null;
        }
        try
        {
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, "voice-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-"
                + Guid.NewGuid().ToString("N")[..6] + ".webm");
            File.WriteAllBytes(path, encoder.Finish());
            return (path, VoiceNotes.Seconds(encoder.Samples * 1000.0 / OpusCodec.Rate));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Stop and throw the sound away: nothing is written.</summary>
    public void Cancel()
    {
        StopCapture();
        lock (_lock)
        {
            _encoder = null;
        }
    }

    /// <summary>
    /// Let go of the microphone now and keep what was recorded (at the 2-minute cap: nothing more is taken, so the mic and
    /// Windows' "in use" icon go at once, while the bar still offers Send and Cancel). Call on the window's thread.
    /// </summary>
    public void ReleaseMic() => StopCapture();

    /// <summary>The mic is still open.</summary>
    public bool Listening => _started;

    private void StopCapture()
    {
        if (_started)
        {
            _started = false;
            _capture.Stop();
        }
    }

    public void Dispose()
    {
        Cancel();
        _capture.Dispose();
    }

    /// <summary>Old recordings go after this long (a voice note is shared for 30 days, like any file).</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(31);

    /// <summary>Delete recordings and decoded copies older than <paramref name="age"/> in <paramref name="folder"/>.</summary>
    public static void Sweep(string folder, TimeSpan age)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > age)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // next time
        }
    }
}
