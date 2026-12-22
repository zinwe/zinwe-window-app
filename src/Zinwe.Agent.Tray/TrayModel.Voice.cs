using System.IO;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Tray.Audio;

namespace Zinwe.Agent.Tray;

/// <summary>What a voice bubble shows (see <see cref="TrayModel.VoiceView"/>).</summary>
public sealed record VoiceView(bool Playing, bool Started, double Position, double Duration, double Speed, bool Busy, string? Note,
    bool CanPlay, VoiceFix Fix = VoiceFix.None);

/// <summary>What the bubble offers when a note can't play here ("Download it instead").</summary>
public enum VoiceFix
{
    None,
    /// <summary>Download the file (through the usual download: Save files to, then Open · Show in folder).</summary>
    Download,
    /// <summary>The member's own recording is on this PC but won't play: show it in File Explorer.</summary>
    ShowOwn,
}

/// <summary>
/// v1.7 · CHAT-04 · voice notes in the tray (DECISIONS L34, L35; boards WinChat <c>chatVoice</c>). Record: hold the mic
/// (release sends, slide left or Esc cancels) or click it (then Cancel or Send). The note is WebM Opus, at most 2 minutes,
/// kept in the member's own folder and sent like any file (it plays while this PC is on). Play: a note from someone else
/// is fetched into the voice cache the first time, from the sender's PC ("Plays when {name}'s PC is on" while it is off).
/// </summary>
public sealed partial class TrayModel
{
    private Func<IVoiceCapture> _captureFactory = () => new WaveInCapture();
    private Func<IVoiceCapture, string, VoiceRecorder> _newRecorder = (capture, folder) => new VoiceRecorder(capture, folder);

    /// <summary>The mic has given nothing for this long: say so once (privacy switch, a muted or dead mic).</summary>
    public const double SilentAfterMs = 1500;

    /// <summary>Quieter than this all along counts as nothing at all (real rooms are never this quiet).</summary>
    public const double SilentLevel = 0.002;

    private bool _silentShown;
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
        IVoiceCapture? capture = null;
        VoiceRecorder recorder;
        try
        {
            capture = _captureFactory();
            recorder = _newRecorder(capture, VoiceFolder); // makes the Opus encoder: Concentus.dll loads here
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException
            or TypeInitializationException or MissingMethodException or DllNotFoundException)
        {
            // Concentus.dll missing, blocked (AppLocker / WDAC) or broken: no voice notes, and the tray stays up.
            capture?.Dispose();
            ShowSnack(VoiceNotes.UnavailableText, [("OK", CloseSnack)]);
            return false;
        }
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        // Before Start: a mic that delivers at once still reaches the model (the call runs once the window's thread is free).
        recorder.Changed += () => dispatcher.BeginInvoke(() => OnVoiceSound(recorder));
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
        _silentShown = false;
        Recorder = recorder;
        VoiceKey = key;
        VoiceClickMode = false;
        VoiceSlid = 0;
        Raise();
        return true;
    }

    private bool _cappedShown;

    private void OnVoiceSound(VoiceRecorder from)
    {
        if (!ReferenceEquals(from, Recorder))
        {
            return; // a recording already sent or cancelled
        }
        if (from.Capped && from.Listening)
        {
            from.ReleaseMic(); // 2 minutes: nothing more is taken, so the mic (and Windows' "in use" icon) goes now
        }
        if (from.Capped && !_cappedShown)
        {
            _cappedShown = true;
            if (VoiceClickMode)
            {
                Raise(); // the bar says so, with Send and Cancel
            }
        }
        if (!_silentShown && from.ElapsedMs >= SilentAfterMs && from.PeakLevel < SilentLevel)
        {
            // Some PCs open a mic that Windows' privacy switch blocks and deliver silence: say where to look, once.
            _silentShown = true;
            ShowSnack(VoiceNotes.SilentMicText, [("OK", CloseSnack)]);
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
    public void CancelVoice() => CancelVoice(raise: true);

    /// <summary>
    /// The same, without a redraw (<paramref name="raise"/> false) when the caller redraws anyway: the window was tucked
    /// away, another chat or tab opened, or the member is signed out. The mic never stays open behind a hidden window.
    /// </summary>
    internal void CancelVoice(bool raise)
    {
        var recorder = Recorder;
        Recorder = null;
        VoiceKey = null;
        VoiceClickMode = false;
        VoiceSlid = 0;
        _cappedShown = false;
        recorder?.Dispose();
        if (raise)
        {
            Raise();
        }
    }

    /// <summary>The open chat changed to <paramref name="key"/>: a note being recorded for another one is dropped.</summary>
    private void VoiceFollowsChat(string? key)
    {
        if (Recorder is not null && VoiceKey != key)
        {
            CancelVoice(raise: false);
        }
    }

    /// <summary>After a status: signed out, removed or on another screen = no recording; and the voice files follow the PC.</summary>
    internal void VoiceAfterStatus()
    {
        if (Recorder is not null && Stage != Stage.App)
        {
            CancelVoice(raise: false);
        }
        ForgetVoiceFilesIfMoved();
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
            TryDelete(n.Path); // never sent: the recording isn't kept either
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
        else if (VoicePath(f, mine) is null && !(mine && SharedHere(f)))
        {
            // Someone else's note, or the member's own from another of their PCs: it comes from that PC.
            if (state is { State: FileState.Waiting } || f.Available == false)
            {
                // L34 / WinChat chatGroup: the sender's PC is off: the line says when it plays, the play button rests.
                note = mine ? VoiceNotes.PlaysWhenOwnText : VoiceNotes.PlaysWhenText(f.FirstName(senderFirst));
                canPlay = false;
            }
            busy = state is { State: FileState.Working } && _downloadTargets.ContainsKey(f.Id);
        }
        busy |= _decoding is { } decoding && string.Equals(decoding, f.Id, StringComparison.OrdinalIgnoreCase);
        var fix = note != VoiceNotes.CantPlayText ? VoiceFix.None
            : mine && OwnVoiceCopy(f) is not null ? VoiceFix.ShowOwn
            : state is { Busy: true } ? VoiceFix.None
            : VoiceFix.Download;
        return new VoiceView(here && player.IsPlaying, here, here ? player.Position : 0, duration, player.Speed, busy, note, canPlay, fix);
    }

    /// <summary>This PC shares the file (the service's list): it is one of the member's own, sent from here.</summary>
    private bool SharedHere(ChatFile f) => SharedFiles.Any(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The member's own recording, kept on this PC in the voice-notes folder (null when it isn't).</summary>
    private string? OwnVoiceCopy(ChatFile f)
    {
        var own = SharedFiles.FirstOrDefault(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase))?.LocalPath;
        return own is not null && Inside(own, VoiceFolder) && File.Exists(own) ? own : null;
    }

    /// <summary>"Download it instead": the usual download (Save files to), or File Explorer on the member's own copy.</summary>
    public void VoiceFixAction(ChatFile f, string? senderFirst, bool mine)
    {
        switch (VoiceViewOf(f, senderFirst, mine).Fix)
        {
            case VoiceFix.ShowOwn when OwnVoiceCopy(f) is { } own:
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{own}\"") { UseShellExecute = false });
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // nothing else to do
                }
                break;
            case VoiceFix.Download:
                Download(f, senderFirst, mine);
                break;
        }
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
        if (mine && SharedHere(f))
        {
            // Sent from this PC and its recording is gone: no other PC holds it, so there is nothing to fetch or download.
            _failedVoice[f.Id] = VoiceNotes.GoneHereText;
            Raise();
            return;
        }
        if (f.Size > VoiceNotes.MaxPlayBytes)
        {
            _failedVoice[f.Id] = VoiceNotes.CantPlayText; // far bigger than any 2-minute note: never fetched to play
            Raise();
            return;
        }
        // Someone else's note, or the member's own from another of their PCs ("mine" is per member, not per PC): it is
        // fetched from the PC that sent it, through the relay, into the voice cache.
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

    // ---- Keeping the voice files tidy (review win-n4n6 finding 16) -------------------------------------------------------

    private const string DeviceMarker = "voice-device.txt";
    private bool _forgotForRemoval;
    private bool _sweepUnshared;

    /// <summary>
    /// At the tray's start (off the window's thread): recordings and pasted pictures older than a shared file lives (31
    /// days), and decoded notes of others older than 7 days, go. Before this they went only on the first play or paste.
    /// </summary>
    public void SweepVoiceAndPasted()
    {
        VoiceRecorder.Sweep(VoiceFolder, VoiceRecorder.KeepFor);
        VoiceRecorder.Sweep(VoiceCache, TimeSpan.FromDays(7));
        VoiceRecorder.Sweep(PastedFolder, Views.DropPaste.KeepPasted);
    }

    /// <summary>
    /// The PC was removed: every recording, decoded note and pasted picture goes (nothing is shared from here any more).
    /// It connected as another member (a new device id): other people's decoded notes go now, and once the service's
    /// files answer is in, the old member's recordings and pasted pictures that this PC no longer shares go too.
    /// </summary>
    private void ForgetVoiceFilesIfMoved()
    {
        if (Status?.Removed == true)
        {
            if (!_forgotForRemoval)
            {
                _forgotForRemoval = true;
                _player?.Pause();
                EmptyFolder(VoiceCache, null);
                EmptyFolder(VoiceFolder, null);
                EmptyFolder(PastedFolder, null);
                TryDelete(Path.Combine(_widgetDir, DeviceMarker));
            }
            return;
        }
        _forgotForRemoval = false;
        if (Status?.DeviceId is not { } device)
        {
            return;
        }
        var marker = Path.Combine(_widgetDir, DeviceMarker);
        var now = device.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? was = null;
        try
        {
            was = File.Exists(marker) ? File.ReadAllText(marker).Trim() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (was == now)
        {
            return;
        }
        if (was is { Length: > 0 })
        {
            _player?.Pause();
            EmptyFolder(VoiceCache, null);
            _sweepUnshared = true;
        }
        try
        {
            Directory.CreateDirectory(_widgetDir);
            File.WriteAllText(marker, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // next status
        }
    }

    /// <summary>After a move to another member, with the service's files answer in: what this PC no longer shares goes.</summary>
    private void SweepUnsharedIfWanted()
    {
        if (!_sweepUnshared || _files is null)
        {
            return;
        }
        _sweepUnshared = false;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Keep(string? path)
        {
            if (path is { Length: > 0 })
            {
                try
                {
                    keep.Add(Path.GetFullPath(path));
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // not a path we made
                }
            }
        }
        foreach (var s in SharedFiles)
        {
            Keep(s.LocalPath);
        }
        try
        {
            foreach (var i in _outbox.PendingFiles())
            {
                Keep(i.FilePath);
            }
        }
        catch (Exception)
        {
            return; // the outbox can't be read now: keep everything rather than guess
        }
        foreach (var i in _copying)
        {
            Keep(i.FilePath);
        }
        foreach (var d in _attach.Values.SelectMany(v => v))
        {
            Keep(d.Path);
        }
        foreach (var p in Form.FileList)
        {
            Keep(p);
        }
        EmptyFolder(VoiceFolder, keep);
        EmptyFolder(PastedFolder, keep);
    }

    /// <summary>Delete the files of <paramref name="folder"/> (not <paramref name="keep"/>); a file in use stays for the next sweep.</summary>
    private static void EmptyFolder(string folder, HashSet<string>? keep)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (keep is null || !keep.Contains(Path.GetFullPath(file)))
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // next time
        }
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // in use: the age sweep takes it later
        }
    }

    /// <summary>A pasted picture taken off a send tray or the add-task sheet before it was sent: it goes (never shared).</summary>
    private void ForgetPasted(string? path)
    {
        if (path is null || !Inside(path, PastedFolder))
        {
            return;
        }
        var full = Path.GetFullPath(path);
        var held = _attach.Values.SelectMany(v => v).Any(d => SamePath(d.Path, full)) || Form.FileList.Any(p => SamePath(p, full))
            || _copying.Any(i => SamePath(i.FilePath, full));
        try
        {
            held |= _outbox.PendingFiles().Any(i => SamePath(i.FilePath, full));
        }
        catch (Exception)
        {
            return;
        }
        if (!held)
        {
            TryDelete(full);
        }
    }

    private static bool SamePath(string? a, string b)
    {
        try
        {
            return a is not null && string.Equals(Path.GetFullPath(a), b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Tests: a fake mic and a fake speaker (and, optionally, a recorder maker that fails like a blocked DLL).</summary>
    internal void UseVoiceForTests(Func<IVoiceCapture> capture, IAudioOut output, Func<IVoiceCapture, string, VoiceRecorder>? recorder = null)
    {
        _captureFactory = capture;
        _audioOut = output;
        _player = null;
        if (recorder is not null)
        {
            _newRecorder = recorder;
        }
    }
}
