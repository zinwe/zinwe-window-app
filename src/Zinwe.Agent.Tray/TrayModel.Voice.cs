using System.IO;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Tray.Audio;

namespace Zinwe.Agent.Tray;

/// <summary>What a voice bubble shows (see <see cref="TrayModel.VoiceView"/>).</summary>
public sealed record VoiceView(bool Playing, bool Started, double Position, double Duration, double Speed, bool Busy, string? Note,
    bool CanPlay);

/// <summary>
/// v1.7 · CHAT-04 · voice notes in the tray (DECISIONS L34, L35; boards WinChat <c>chatVoice</c>). Record: hold the mic
/// (release sends, slide left or Esc cancels) or click it (then Cancel or Send). The note is WebM Opus, at most 2 minutes,
/// kept in the member's own folder and sent like any file (it plays while this PC is on). Play: a note from someone else
/// is fetched into the voice cache the first time, from the sender's PC ("Plays when {name}'s PC is on" while it is off).
/// </summary>
public sealed partial class TrayModel
{
    private Func<IVoiceCapture> _captureFactory = () => new WaveInCapture();
    private VoicePlayer? _player;
    private IAudioOut? _audioOut;
    private string? _playWhenHere;
    private DateTimeOffset _playAskedAt;

    /// <summary>A note fetched from the sender's PC plays by itself only this soon after the press.</summary>
    public static readonly TimeSpan AutoPlayWithin = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, string> _failedVoice = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The note being recorded (null = none).</summary>
    internal VoiceRecorder? Recorder { get; private set; }

    /// <summary>The thread the note is for.</summary>
    public string? VoiceKey { get; private set; }

    /// <summary>Clicked rather than held: the bar shows Cancel and Send (L35).</summary>
    public bool VoiceClickMode { get; private set; }

    /// <summary>How far the held mic has been slid to the left (px), for the fading hint.</summary>
    public double VoiceSlid { get; private set; }

    /// <summary>Sound came in or the slide moved: the recording bar redraws itself (no whole-chat render).</summary>
    public event Action? VoiceMoved;

    public string VoiceFolder => Path.Combine(_widgetDir, "voice-notes");
    public string VoiceCache => Path.Combine(_widgetDir, "voice-cache");

    internal VoicePlayer Player
    {
        get
        {
            if (_player is null)
            {
                _player = new VoicePlayer(_audioOut);
                _player.Changed += Raise;
                VoiceRecorder.Sweep(VoiceFolder, VoiceRecorder.KeepFor);
                VoiceRecorder.Sweep(VoiceCache, TimeSpan.FromDays(7));
            }
            return _player;
        }
    }

    /// <summary>The mic shows where Send would be while the box is empty (and files can be sent).</summary>
    public bool CanRecordVoice(string? key) => key is not null && FilesOn && Recorder is null || VoiceKey == key && key is not null;

    public bool IsRecording(string? key) => Recorder is not null && key is not null && VoiceKey == key;

    /// <summary>Part of the chat views' signatures: a new state draws the composer again.</summary>
    public string VoiceSignature => $"{VoiceKey}|{Recorder is not null}|{VoiceClickMode}|{Recorder?.Capped}";

    /// <summary>The mic went down: start recording (as a hold until it comes up). False when the mic can't be used.</summary>
    public bool VoiceDown(string key)
    {
        if (Recorder is not null)
        {
            return VoiceKey == key;
        }
        if (Status?.FilesVersion is null)
        {
            ShowSnack("Zinwe isn’t running, so this can’t be sent yet. Try again in a moment.", [("OK", CloseSnack)]);
            return false;
        }
        if (!FilesOn)
        {
            ShowSnack(ChatFiles.SharingOffText, [("OK", CloseSnack)]);
            return false;
        }
        var recorder = new VoiceRecorder(_captureFactory(), VoiceFolder);
        try
        {
            recorder.Start();
        }
        catch (VoiceCaptureException e)
        {
            recorder.Dispose();
            ShowSnack(e.Message, [("OK", CloseSnack)]);
            return false;
        }
        _player?.Pause();
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        recorder.Changed += () => dispatcher.BeginInvoke(OnVoiceSound);
        Recorder = recorder;
        VoiceKey = key;
        VoiceClickMode = false;
        VoiceSlid = 0;
        Raise();
        return true;
    }

    private bool _cappedShown;

    private void OnVoiceSound()
    {
        if (Recorder is { Capped: true } && !_cappedShown)
        {
            _cappedShown = true;
            if (VoiceClickMode)
            {
                Raise(); // the bar says so, with Send and Cancel
            }
        }
        VoiceMoved?.Invoke();
    }

    /// <summary>The held mic moved left by <paramref name="px"/>.</summary>
    public void VoiceSlide(double px)
    {
        VoiceSlid = Math.Max(0, px);
        VoiceMoved?.Invoke();
    }

    /// <summary>The mic came up after <paramref name="heldMs"/>, slid <paramref name="slidPx"/> left.</summary>
    public VoiceRelease VoiceUp(double heldMs, double slidPx)
    {
        if (Recorder is null || VoiceClickMode)
        {
            return VoiceRelease.Keep;
        }
        var what = VoiceNotes.OnRelease(heldMs, slidPx, Recorder.ElapsedMs);
        switch (what)
        {
            case VoiceRelease.Keep:
                VoiceClickMode = true; // L35: a click starts it; Cancel or Send end it
                VoiceSlid = 0;
                Raise();
                break;
            case VoiceRelease.Send:
                SendVoice();
                break;
            case VoiceRelease.TooShort:
                CancelVoice();
                ShowSnack(VoiceNotes.TooShortText, [("OK", CloseSnack)]);
                break;
            default:
                CancelVoice();
                break;
        }
        return what;
    }

    /// <summary>The mic pressed from the keyboard (Space / Enter): start in click mode, or send a clicked recording.</summary>
    public void VoiceClick(string key)
    {
        if (Recorder is null)
        {
            if (VoiceDown(key))
            {
                VoiceClickMode = true;
                Raise();
            }
        }
        else if (VoiceKey == key && VoiceClickMode)
        {
            SendVoice();
        }
    }

    /// <summary>Bin, Cancel, Esc or a slide: nothing is sent and nothing is kept.</summary>
    public void CancelVoice()
    {
        var recorder = Recorder;
        Recorder = null;
        VoiceKey = null;
        VoiceClickMode = false;
        VoiceSlid = 0;
        _cappedShown = false;
        recorder?.Dispose();
        Raise();
    }

    /// <summary>Stop and send the note to its thread (the service registers it with <c>voice_note: true</c>).</summary>
    public bool SendVoice()
    {
        if (Recorder is not { } recorder || VoiceKey is not { } key)
        {
            return false;
        }
        var note = recorder.Finish();
        recorder.Dispose();
        Recorder = null;
        VoiceKey = null;
        VoiceClickMode = false;
        VoiceSlid = 0;
        _cappedShown = false;
        if (note is not { } n)
        {
            ShowSnack(ChatFiles.FailedText, [("OK", CloseSnack)]);
            Raise();
            return false;
        }
        var item = new OutboxReply("", "", DateTimeOffset.UtcNow, OutboxReply.ChatFileKind, ChatKey: key, FilePath: n.Path,
            FileName: VoiceNotes.FileName, FileSize: new FileInfo(n.Path).Length, Mime: VoiceNotes.Mime, DurationS: n.Seconds, VoiceNote: true);
        if (_outbox.AppendChatFiles([item]) is null)
        {
            ShowSnack(ChatFiles.FailedText, [("OK", CloseSnack)]);
        }
        if (key == OutboxReply.AdminKey)
        {
            ReplyTo = null;
        }
        else
        {
            TeamReplyTo = null;
        }
        Raise();
        return true;
    }

    // ---- Playing ------------------------------------------------------------------------------------------------------

    /// <summary>The sound of a note, when it is on this PC: our own recording, or the copy fetched into the voice cache.</summary>
    internal string? VoicePath(ChatFile f, bool mine)
    {
        if (mine)
        {
            var own = SharedFiles.FirstOrDefault(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase))?.LocalPath;
            if (own is not null && Inside(own, VoiceFolder) && File.Exists(own))
            {
                return own;
            }
        }
        return DownloadedPath(f) is { } fetched && Inside(fetched, VoiceCache) ? fetched : null;
    }

    private static bool Inside(string path, string folder)
    {
        try
        {
            return string.Equals(Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>What a voice bubble shows now.</summary>
    public VoiceView VoiceViewOf(ChatFile f, string? senderFirst, bool mine)
    {
        var player = Player;
        var here = player.PlayingId is { } id && string.Equals(id, f.Id, StringComparison.OrdinalIgnoreCase);
        var duration = here && player.Duration > 0 ? player.Duration : f.DurationS ?? 0;
        var state = DownloadOf(f);
        string? note = null;
        var busy = false;
        var canPlay = true;
        if (_failedVoice.TryGetValue(f.Id, out var failed) || player.FailedId is { } bad && string.Equals(bad, f.Id, StringComparison.OrdinalIgnoreCase))
        {
            note = failed ?? VoiceNotes.CantPlayText;
        }
        else if (!mine && VoicePath(f, mine) is null)
        {
            if (state is { State: FileState.Waiting } || f.Available == false)
            {
                // L34 / WinChat chatGroup: the sender's PC is off: the line says when it plays, the play button rests.
                note = VoiceNotes.PlaysWhenText(f.FirstName(senderFirst));
                canPlay = false;
            }
            busy = state is { State: FileState.Working } && _downloadTargets.ContainsKey(f.Id);
        }
        busy |= _decoding is { } decoding && string.Equals(decoding, f.Id, StringComparison.OrdinalIgnoreCase);
        return new VoiceView(here && player.IsPlaying, here, here ? player.Position : 0, duration, player.Speed, busy, note, canPlay);
    }

    /// <summary>Play or pause a note; the first play of someone else's note fetches it from their PC.</summary>
    public void ToggleVoice(ChatFile f, string? senderFirst, bool mine)
    {
        var player = Player;
        if (player.PlayingId is { } id && string.Equals(id, f.Id, StringComparison.OrdinalIgnoreCase) && player.IsPlaying)
        {
            player.Pause();
            return;
        }
        _failedVoice.Remove(f.Id);
        if (VoicePath(f, mine) is { } path)
        {
            StartPlaying(f, path);
            return;
        }
        if (mine)
        {
            _failedVoice[f.Id] = VoiceNotes.CantPlayText; // our own copy is gone from this PC
            Raise();
            return;
        }
        if (Status?.FilesVersion is null)
        {
            ShowSnack("Zinwe isn’t running, so this can’t play now. Try again in a moment.", [("OK", CloseSnack)]);
            return;
        }
        Directory.CreateDirectory(VoiceCache);
        var ask = new FileAsk(FileAsk.Download, f.Id, f.Name, f.Size, Folder: VoiceCache, Legacy: f.IsLegacy, Sha256: f.Sha256,
            SenderFirst: f.FirstName(senderFirst));
        _downloadAsked.Add(f.Id);
        _downloadTargets[f.Id] = ask;
        _playWhenHere = f.Id;
        _playAskedAt = Now;
        _ = RefreshFilesAsync(ask);
        Raise();
    }

    private string? _decoding;

    /// <summary>The last decode started (tests wait on it).</summary>
    internal Task? LastVoiceDecode { get; private set; }

    /// <summary>
    /// Decode the note (WebM / Ogg Opus → a WAV in the voice cache, once per file) off the window's thread, then play it.
    /// The play button shows "…" meanwhile.
    /// </summary>
    private void StartPlaying(ChatFile f, string path)
    {
        var cache = VoiceCache;
        var id = f.Id;
        var fallback = f.DurationS ?? 0;
        _decoding = id;
        Raise();
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        LastVoiceDecode = Task.Run(() => OpusCodec.Playable(path, cache)).ContinueWith(t =>
        {
            var playable = t.IsCompletedSuccessfully ? t.Result : null;
            dispatcher.Invoke(() =>
            {
                if (_decoding != id)
                {
                    return; // another note was pressed meanwhile
                }
                _decoding = null;
                if (playable is not { } p)
                {
                    _failedVoice[id] = VoiceNotes.CantPlayText;
                    Raise();
                    return;
                }
                Player.Play(id, p.Path, p.Seconds > 0 ? p.Seconds : fallback);
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Called when the files answer changes: a note asked for that just arrived starts playing.</summary>
    private void PlayIfHere()
    {
        if (_playWhenHere is not { } id || _files?.Downloads?.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } d)
        {
            return;
        }
        if (d is { State: FileState.Done, Path: { } path } && Inside(path, VoiceCache) && IsOurDownload(id, path))
        {
            _playWhenHere = null;
            if (Now - _playAskedAt <= AutoPlayWithin)
            {
                // Fetched while the member waits: it plays. Later (the sender's PC came on much later) it waits for a press.
                StartPlaying(new ChatFile(id, Path.GetFileName(path), d.Total), path);
            }
            else
            {
                Raise();
            }
        }
        else if (d.State is FileState.Failed or FileState.Gone or FileState.Cancelled)
        {
            _playWhenHere = null;
        }
    }

    public void NextVoiceSpeed() => Player.NextSpeed();

    /// <summary>Tests: a fake mic and a fake speaker.</summary>
    internal void UseVoiceForTests(Func<IVoiceCapture> capture, IAudioOut output)
    {
        _captureFactory = capture;
        _audioOut = output;
        _player = null;
    }
}
