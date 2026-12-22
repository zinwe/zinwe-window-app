using System.Windows.Media;
using System.Windows.Threading;

namespace Zinwe.Agent.Tray.Audio;

/// <summary>What the player needs of Windows' media player (tests use a fake that "plays" by the clock).</summary>
public interface IAudioOut
{
    void Open(string path);
    void Play();
    void Pause();
    void Stop();
    double SpeedRatio { set; }
    TimeSpan Position { get; set; }
    TimeSpan? Duration { get; }
    event Action? Ended;
    event Action? Failed;
}

/// <summary>WPF's <see cref="MediaPlayer"/> (Media Foundation: WAV, MP3, AAC in MP4/M4A), sound only.</summary>
public sealed class MediaAudioOut : IAudioOut
{
    private readonly MediaPlayer _player = new();

    public MediaAudioOut()
    {
        _player.MediaEnded += (_, _) => Ended?.Invoke();
        _player.MediaFailed += (_, _) => Failed?.Invoke();
    }

    public void Open(string path) => _player.Open(new Uri(path, UriKind.Absolute));
    public void Play() => _player.Play();
    public void Pause() => _player.Pause();
    public void Stop() => _player.Stop();
    public double SpeedRatio { set => _player.SpeedRatio = value; }
    public TimeSpan Position { get => _player.Position; set => _player.Position = value; }
    public TimeSpan? Duration => _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan : null;
    public event Action? Ended;
    public event Action? Failed;
}

/// <summary>
/// v1.7 (CHAT-04) · the one voice note playing in the tray: play / pause, the speed (1×, 1.5×, 2×, kept for the next
/// note as on the web), and a tick ten times a second while it plays so the bubble moves its bars and time without
/// drawing the whole chat again. Starting another note stops this one.
/// </summary>
public sealed class VoicePlayer
{
    private readonly IAudioOut _out;
    private readonly DispatcherTimer _timer;
    private double _knownDuration;

    public VoicePlayer(IAudioOut? output = null)
    {
        _out = output ?? new MediaAudioOut();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Tick?.Invoke();
        _out.Ended += () =>
        {
            _out.Stop();
            IsPlaying = false;
            Position0 = true;
            _timer.Stop();
            Changed?.Invoke();
        };
        _out.Failed += () =>
        {
            var id = PlayingId;
            IsPlaying = false;
            PlayingId = null;
            _timer.Stop();
            FailedId = id;
            Changed?.Invoke();
        };
    }

    /// <summary>The note in the player (playing or paused), by file id.</summary>
    public string? PlayingId { get; private set; }

    /// <summary>The last note Windows couldn't play.</summary>
    public string? FailedId { get; private set; }

    public bool IsPlaying { get; private set; }

    public double Speed { get; private set; } = 1;

    private bool Position0 { get; set; }

    /// <summary>Seconds into the note in the player.</summary>
    public double Position => PlayingId is null || Position0 ? 0 : _out.Position.TotalSeconds;

    /// <summary>The length Windows reads from the file, else the one the line said.</summary>
    public double Duration => _out.Duration?.TotalSeconds is > 0 and var d ? d : _knownDuration;

    /// <summary>Ten times a second while playing.</summary>
    public event Action? Tick;

    /// <summary>Play, pause, end, a failure or a new speed.</summary>
    public event Action? Changed;

    /// <summary>Start <paramref name="path"/> as note <paramref name="id"/> (stopping any other).</summary>
    public void Play(string id, string path, double duration)
    {
        if (PlayingId != id)
        {
            _out.Stop();
            _out.Open(path);
            PlayingId = id;
            _knownDuration = duration;
        }
        FailedId = null;
        Position0 = false;
        _out.SpeedRatio = Speed;
        _out.Play();
        IsPlaying = true;
        _timer.Start();
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!IsPlaying)
        {
            return;
        }
        _out.Pause();
        IsPlaying = false;
        _timer.Stop();
        Changed?.Invoke();
    }

    /// <summary>1× → 1.5× → 2× → 1×, for this note and the next.</summary>
    public void NextSpeed()
    {
        Speed = Core.Chat.VoiceNotes.NextSpeed(Speed);
        _out.SpeedRatio = Speed;
        Changed?.Invoke();
    }

    /// <summary>Stop and forget the note (the chat closed, the member signed out).</summary>
    public void Stop()
    {
        _out.Stop();
        IsPlaying = false;
        PlayingId = null;
        _timer.Stop();
        Changed?.Invoke();
    }
}
