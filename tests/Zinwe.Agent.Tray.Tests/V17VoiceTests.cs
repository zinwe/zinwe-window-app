using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Zinwe.Agent.Core.Audio;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Tray.Audio;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 · CHAT-04 · the tray's voice-note codec on generated sound (no microphone, no speaker): a sine wave through
/// Concentus into WebM and Ogg and back to a WAV the player opens, the 2-minute cap, a cancel writing nothing.
/// </summary>
public sealed class VoiceAudioTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-voice-" + Guid.NewGuid().ToString("N"));

    public VoiceAudioTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    internal static short[] Sine(double seconds, double hz = 440, double amp = 0.4) =>
        [.. Enumerable.Range(0, (int)(seconds * OpusCodec.Rate)).Select(i => (short)(Math.Sin(2 * Math.PI * hz * i / OpusCodec.Rate) * amp * short.MaxValue))];

    private static double Rms(ReadOnlySpan<short> s)
    {
        double sum = 0;
        foreach (var v in s)
        {
            sum += (double)v * v;
        }
        return s.Length == 0 ? 0 : Math.Sqrt(sum / s.Length);
    }

    /// <summary>Zero crossings per second / 2: the pitch of a clean sine.</summary>
    private static double Pitch(ReadOnlySpan<short> s)
    {
        var crossings = 0;
        for (var i = 1; i < s.Length; i++)
        {
            if (s[i - 1] < 0 != s[i] < 0)
            {
                crossings++;
            }
        }
        return crossings / 2.0 / (s.Length / (double)OpusCodec.Rate);
    }

    [Fact]
    public void A_sine_goes_into_webm_opus_and_comes_back_the_same_length_loudness_and_pitch()
    {
        var pcm = Sine(1.5);
        var webm = OpusCodec.EncodeWebm(pcm);
        Assert.Equal(AudioContainer.WebM, AudioFiles.Sniff(webm));
        Assert.InRange(webm.Length, 1_000, 12_000); // about 32 kbit/s

        var stream = AudioFiles.ReadOpus(webm)!;
        Assert.Equal(1, stream.Channels);
        Assert.True(stream.PreSkip > 0);
        Assert.InRange(stream.Seconds, 1.45, 1.6);

        var back = OpusCodec.Decode(stream);
        Assert.InRange(back.Length, pcm.Length, pcm.Length + OpusCodec.FrameSamples); // pre-skip dropped, the last frame padded
        var middle = back.AsSpan(OpusCodec.Rate / 4, OpusCodec.Rate);
        Assert.InRange(Rms(middle) / Rms(pcm), 0.7, 1.3);
        Assert.InRange(Pitch(middle), 430, 450);
    }

    [Fact]
    public void Webm_and_ogg_notes_decode_once_to_a_wav_in_the_cache_and_mp4_plays_as_it_is()
    {
        var webm = OpusCodec.EncodeWebm(Sine(2));
        var webmPath = Path.Combine(_dir, "Voice note.webm");
        File.WriteAllBytes(webmPath, webm);
        var cache = Path.Combine(_dir, "cache");

        var first = OpusCodec.Playable(webmPath, cache);
        Assert.NotNull(first);
        Assert.StartsWith(cache, first.Value.Path, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".wav", first.Value.Path, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(first.Value.Seconds, 1.95, 2.1);
        var wav = WavFile.Read(File.ReadAllBytes(first.Value.Path))!.Value;
        Assert.Equal((48_000, 1), (wav.SampleRate, wav.Channels));
        Assert.InRange(wav.Samples.Length, 2 * 48_000, 2 * 48_000 + OpusCodec.FrameSamples);
        var written = File.GetLastWriteTimeUtc(first.Value.Path);
        Assert.Equal(first.Value.Path, OpusCodec.Playable(webmPath, cache)!.Value.Path); // made once per file
        Assert.Equal(written, File.GetLastWriteTimeUtc(first.Value.Path));

        // D8: what a phone sends (Ogg Opus, .ogg / .opus / .oga).
        var oggPath = Path.Combine(_dir, "from-phone.opus");
        File.WriteAllBytes(oggPath, OggOpus.Write(AudioFiles.ReadOpus(webm)!));
        var ogg = OpusCodec.Playable(oggPath, cache);
        Assert.NotNull(ogg);
        Assert.NotEqual(first.Value.Path, ogg.Value.Path);
        Assert.InRange(WavFile.Read(File.ReadAllBytes(ogg.Value.Path))!.Value.Samples.Length, 2 * 48_000, 2 * 48_000 + OpusCodec.FrameSamples);

        // M4A / MP4 (AAC) is Windows' own: played from where it is.
        var m4a = Path.Combine(_dir, "note.m4a");
        File.WriteAllBytes(m4a, [0, 0, 0, 24, .. "ftypM4A "u8, 0, 0, 0, 0, .. "M4A isom"u8]);
        Assert.Equal((m4a, 0d), OpusCodec.Playable(m4a, cache));

        // Not sound, or gone: nothing to play.
        var junk = Path.Combine(_dir, "junk.webm");
        File.WriteAllBytes(junk, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
        Assert.Null(OpusCodec.Playable(junk, cache));
        Assert.Null(OpusCodec.Playable(Path.Combine(_dir, "missing.ogg"), cache));
    }

    [Fact]
    public void The_recorder_stops_taking_sound_at_two_minutes_and_writes_a_webm_note()
    {
        var folder = Path.Combine(_dir, "notes");
        using var recorder = new VoiceRecorder(new FakeCapture(130), folder);
        var changes = 0;
        recorder.Changed += () => changes++;
        recorder.Start();
        Assert.True(recorder.Capped);
        Assert.Equal(120_000, recorder.ElapsedMs);
        Assert.True(changes > 0);
        Assert.NotEmpty(recorder.Levels);
        Assert.All(recorder.Levels, l => Assert.InRange(l, 0.05, 1));

        var note = recorder.Finish();
        Assert.NotNull(note);
        Assert.Equal(120, note.Value.Seconds);
        Assert.Equal(folder, Path.GetDirectoryName(note.Value.Path));
        Assert.Matches(@"^voice-\d{8}-\d{6}-[0-9a-f]{6}\.webm$", Path.GetFileName(note.Value.Path));
        var stream = AudioFiles.ReadOpus(File.ReadAllBytes(note.Value.Path))!;
        Assert.InRange(stream.Seconds, 119.9, 120.1);
        Assert.InRange(new FileInfo(note.Value.Path).Length, 100_000, 700_000);
    }

    [Fact]
    public void A_cancelled_or_silent_recording_writes_nothing_and_lets_go_of_the_mic()
    {
        var folder = Path.Combine(_dir, "notes");
        var mic = new FakeCapture(3);
        using (var recorder = new VoiceRecorder(mic, folder))
        {
            recorder.Start();
            Assert.Equal(3000, recorder.ElapsedMs);
            recorder.Cancel();
            Assert.True(mic.Stopped);
            Assert.Null(recorder.Finish());
        }
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());

        using var empty = new VoiceRecorder(new FakeCapture(0), folder);
        empty.Start();
        Assert.Null(empty.Finish());
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
    }

    [Fact]
    public void Old_recordings_are_swept_after_their_time()
    {
        var old = Path.Combine(_dir, "voice-old.webm");
        var fresh = Path.Combine(_dir, "voice-new.webm");
        File.WriteAllBytes(old, [1]);
        File.WriteAllBytes(fresh, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - VoiceRecorder.KeepFor - TimeSpan.FromDays(1));
        VoiceRecorder.Sweep(_dir, VoiceRecorder.KeepFor);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        VoiceRecorder.Sweep(Path.Combine(_dir, "no-such-folder"), VoiceRecorder.KeepFor); // nothing to do, no throw
    }
}

/// <summary>A microphone that "hears" a 440 Hz tone for a set time, in 100 ms blocks, as soon as it starts.</summary>
internal sealed class FakeCapture(double seconds, string? refuse = null) : IVoiceCapture
{
    public bool Stopped { get; private set; }

    public void Start(Action<short[]> samples)
    {
        if (refuse is not null)
        {
            throw new VoiceCaptureException(refuse);
        }
        var all = VoiceAudioTests.Sine(seconds);
        for (var at = 0; at < all.Length; at += OpusCodec.Rate / 10)
        {
            samples(all[at..Math.Min(all.Length, at + OpusCodec.Rate / 10)]);
        }
    }

    public void Stop() => Stopped = true;

    public void Dispose() => Stop();
}

/// <summary>A speaker that remembers what it was told.</summary>
internal sealed class FakeOut : IAudioOut
{
    public string? Opened { get; private set; }
    public int Plays { get; private set; }
    public double Ratio { get; private set; } = 1;
    public bool Paused { get; private set; }

    public void Open(string path) => Opened = path;

    public void Play()
    {
        Plays++;
        Paused = false;
    }

    public void Pause() => Paused = true;

    public void Stop()
    {
    }

    public double SpeedRatio { set => Ratio = value; }
    public TimeSpan Position { get; set; }
    public TimeSpan? Duration => null;
    public event Action? Ended;
    public event Action? Failed;

    public void End() => Ended?.Invoke();

    public void Fail() => Failed?.Invoke();
}

/// <summary>
/// v1.7 · CHAT-04 (L34, L35) and L74(1) on the tray model and its views: hold to record (release sends, slide or Esc
/// cancels, a short press is a click), the outbox item the service registers as a voice note, the player (speeds, own note,
/// "Plays when Priya’s PC is on"), the previews, the mic in the composer, and the "window shown" signal. A fake mic and
/// speaker; everything in a temp folder.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class V17VoiceTests : IDisposable
{
    private const long Me = 7;
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v17v-" + Guid.NewGuid().ToString("N"));

    public V17VoiceTests()
    {
        Directory.CreateDirectory(_dir);
        ChatPrefs.PathOverride = Path.Combine(_dir, "chat-prefs.json");
        TrayModel.DownloadsOverride = Path.Combine(_dir, "Downloads");
    }

    public void Dispose()
    {
        ChatPrefs.PathOverride = null;
        TrayModel.DownloadsOverride = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string Widget => Path.Combine(_dir, "widget");

    private static AgentStatus Status(int? filesVersion = 1) => new(AgentState.Connected, "1.7.0", "PC", 1, Now, null,
        Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Skytechno", OwnerName: "Ananya Rao", TasksVersion: 1,
        TodosVersion: 1, ChatVersion: 1, FilesVersion: filesVersion);

    private static ChatFilesReply On(IReadOnlyList<FileState>? downloads = null, IReadOnlyList<SharedFile>? shared = null) =>
        new(true, new ChatFilesInfo(true, 2L * 1024 * 1024 * 1024, 30, true), downloads ?? [], [], 1, shared ?? []);

    private static TeamConversation Group() => new(3, TeamConversation.GroupKind, "Design",
        Members: [new(Me, "Vishal Shakya"), new(9, "Priya Nair")]);

    private static ChatFile Voice(string id = "a1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f", bool mine = false, bool available = true, double seconds = 14) =>
        new(id, VoiceNotes.FileName, 56_000, VoiceNotes.Mime, ChatFile.AudioKind, DurationS: seconds, SenderName: mine ? "Vishal Shakya" : "Priya Nair",
            SenderFirst: mine ? "Vishal" : "Priya", Mine: mine, Available: available, State: "ok", CreatedAt: Now);

    private sealed class NoMedia : IShellMedia
    {
        public MediaInfo Describe(string path) => new();
    }

    private void OnSta(Action<TrayModel> body)
    {
        Exception? error = null;
        var notes = new NotificationStore(Path.Combine(_dir, "notifications.json"));
        if (Application.Current is null)
        {
            var maker = new Thread(() =>
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                new App().InitializeComponent();
            });
            maker.SetApartmentState(ApartmentState.STA);
            maker.Start();
            maker.Join();
        }
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                using var watcher = new NotificationWatcher(notes, TimeSpan.FromMinutes(5));
                using var model = new TrayModel(notes, watcher, () => Task.FromResult<string?>(null));
                body(model);
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new Xunit.Sdk.XunitException(error.ToString());
        }
    }

    private FakeOut Seed(TrayModel model, ChatFilesReply? files = null, AgentStatus? status = null, double micSeconds = 3, string? refuse = null)
    {
        model.UseForPreview(status ?? Status(), new TasksReply(true, TaskBackend.On, [], Now, 1),
            new ChatReply(true, TaskBackend.On, [Group()], [], null, Now, 1),
            new TodosReply(true, TaskBackend.On, [], Me, Now, 1), new TraySettings(), inApp: true, local: new LocalTaskSource(false, _dir));
        model.UseFilesForTests(Widget, _ => Task.FromResult<ChatFilesReply?>(null), files ?? On(), new NoMedia(),
            Path.Combine(_dir, "programdata-shared"));
        var output = new FakeOut();
        model.UseVoiceForTests(() => new FakeCapture(micSeconds, refuse), output);
        return output;
    }

    private static void Pump(Task? task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = (task ?? Task.CompletedTask).ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ---- Recording ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_held_mic_sends_on_release_as_a_webm_voice_note_the_service_registers_as_one()
    {
        OnSta(model =>
        {
            Seed(model, micSeconds: 3);
            Assert.True(model.CanRecordVoice("conv:3"));
            Assert.True(model.VoiceDown("conv:3"));
            Assert.True(model.IsRecording("conv:3"));
            Assert.False(model.IsRecording(OutboxReply.AdminKey));
            Assert.False(model.CanRecordVoice(OutboxReply.AdminKey)); // one recording at a time

            Assert.Equal(VoiceRelease.Send, model.VoiceUp(heldMs: 3200, slidPx: 10));
            Assert.False(model.IsRecording("conv:3"));

            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal(("conv:3", VoiceNotes.FileName, VoiceNotes.Mime, true, 3d), (item.ChatKey, item.FileName, item.Mime, item.VoiceNote, item.DurationS));
            Assert.Equal(model.VoiceFolder, Path.GetDirectoryName(item.FilePath));
            var bytes = File.ReadAllBytes(item.FilePath!);
            Assert.Equal(AudioContainer.WebM, AudioFiles.Sniff(bytes));
            Assert.Equal(bytes.Length, item.FileSize);
        });
    }

    [Fact]
    public void Slid_away_or_esc_cancels_and_nothing_is_sent_or_kept()
    {
        OnSta(model =>
        {
            Seed(model);
            model.VoiceDown("conv:3");
            model.VoiceSlide(VoiceNotes.CancelSlidePx + 4);
            Assert.Equal(VoiceNotes.CancelSlidePx + 4, model.VoiceSlid);
            Assert.Equal(VoiceRelease.Cancel, model.VoiceUp(2000, VoiceNotes.CancelSlidePx + 4));

            model.VoiceDown(OutboxReply.AdminKey);
            model.CancelVoice(); // Esc, the bin or Cancel
            Assert.False(model.IsRecording(OutboxReply.AdminKey));

            Assert.Empty(new MessageOutbox(Widget).PendingFiles());
            Assert.False(Directory.Exists(model.VoiceFolder) && Directory.EnumerateFiles(model.VoiceFolder).Any());
        });
    }

    [Fact]
    public void A_short_press_is_a_click_that_keeps_recording_until_send_and_a_too_short_hold_says_how()
    {
        OnSta(model =>
        {
            Seed(model, micSeconds: 2);
            model.VoiceDown("conv:3");
            Assert.Equal(VoiceRelease.Keep, model.VoiceUp(150, 0)); // L35: a click
            Assert.True(model.VoiceClickMode);
            Assert.True(model.IsRecording("conv:3"));
            Assert.Equal(VoiceRelease.Keep, model.VoiceUp(150, 0)); // the mouse coming up again changes nothing
            model.VoiceClick("conv:3"); // the orange Send
            Assert.False(model.IsRecording("conv:3"));
            Assert.Single(new MessageOutbox(Widget).PendingFiles());

            // From the keyboard: Space on the mic starts a clicked recording.
            model.VoiceClick(OutboxReply.AdminKey);
            Assert.True(model.VoiceClickMode);
            model.CancelVoice();
        });
        OnSta(model =>
        {
            Seed(model, micSeconds: 0.3);
            model.VoiceDown("conv:3");
            Assert.Equal(VoiceRelease.TooShort, model.VoiceUp(VoiceNotes.HoldMs + 50, 0));
            Assert.Equal(VoiceNotes.TooShortText, model.Snack?.Text);
            Assert.Single(new MessageOutbox(Widget).PendingFiles()); // still only the clicked note from before
        });
    }

    [Fact]
    public void A_mic_windows_refuses_says_where_to_turn_it_on_and_an_older_service_or_files_off_never_records()
    {
        OnSta(model =>
        {
            Seed(model, refuse: VoiceNotes.NoMicText);
            Assert.False(model.VoiceDown("conv:3"));
            Assert.Equal(VoiceNotes.NoMicText, model.Snack?.Text);
            Assert.False(model.IsRecording("conv:3"));
        });
        OnSta(model =>
        {
            Seed(model, status: Status(filesVersion: null));
            Assert.False(model.CanRecordVoice("conv:3"));
            Assert.False(model.VoiceDown("conv:3"));
        });
        OnSta(model =>
        {
            Seed(model, files: new ChatFilesReply(true, new ChatFilesInfo(false, 0, 30, true), [], [], 1, []));
            Assert.False(model.CanRecordVoice("conv:3"));
            Assert.False(model.VoiceDown("conv:3"));
            Assert.Equal(ChatFiles.SharingOffText, model.Snack?.Text);
        });
    }

    // ---- Playing --------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_own_note_decodes_off_the_window_thread_plays_and_steps_through_the_three_speeds()
    {
        OnSta(model =>
        {
            Directory.CreateDirectory(Path.Combine(Widget, "voice-notes"));
            var path = Path.Combine(Widget, "voice-notes", "voice-20261222-101500-abc123.webm");
            File.WriteAllBytes(path, OpusCodec.EncodeWebm(VoiceAudioTests.Sine(2)));
            var f = Voice(mine: true, seconds: 2);
            var speaker = Seed(model, files: On(shared: [new SharedFile(f.Id, f.Name, f.Size, "conv:3", Now, LocalPath: path)]));
            Assert.Equal(path, model.VoicePath(f, mine: true));

            model.ToggleVoice(f, null, mine: true);
            Assert.True(model.VoiceViewOf(f, null, true).Busy); // decoding
            Pump(model.LastVoiceDecode);
            var view = model.VoiceViewOf(f, null, true);
            Assert.True(view.Playing);
            Assert.False(view.Busy);
            Assert.InRange(view.Duration, 1.95, 2.1);
            Assert.Equal(model.VoiceCache, Path.GetDirectoryName(speaker.Opened));
            Assert.Equal(1, speaker.Plays);

            Assert.Equal(1, view.Speed);
            model.NextVoiceSpeed();
            Assert.Equal((1.5, 1.5), (model.VoiceViewOf(f, null, true).Speed, speaker.Ratio));
            model.NextVoiceSpeed();
            Assert.Equal(2, speaker.Ratio);
            model.NextVoiceSpeed();
            Assert.Equal(1, speaker.Ratio);

            model.ToggleVoice(f, null, mine: true); // pause
            Assert.True(speaker.Paused);
            Assert.False(model.VoiceViewOf(f, null, true).Playing);

            speaker.End();
            Assert.Equal(0, model.VoiceViewOf(f, null, true).Position);
        });
    }

    [Fact]
    public void A_note_from_a_pc_that_is_off_says_when_it_plays_and_a_broken_one_says_it_cant()
    {
        OnSta(model =>
        {
            Seed(model);
            var off = model.VoiceViewOf(Voice(available: false), "Priya", mine: false);
            Assert.Equal(("Plays when Priya’s PC is on", false), (off.Note, off.CanPlay));
            Assert.Equal(14, off.Duration);

            var on = model.VoiceViewOf(Voice(id: "b1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f"), "Priya", mine: false);
            Assert.Equal((null, true), (on.Note, on.CanPlay));
        });
        OnSta(model =>
        {
            Directory.CreateDirectory(Path.Combine(Widget, "voice-notes"));
            var path = Path.Combine(Widget, "voice-notes", "voice-broken.webm");
            File.WriteAllBytes(path, [0x1A, 0x45, 0xDF, 0xA3, 0x80, 1, 2, 3]);
            var f = Voice(mine: true);
            Seed(model, files: On(shared: [new SharedFile(f.Id, f.Name, f.Size, "conv:3", Now, LocalPath: path)]));
            model.ToggleVoice(f, null, mine: true);
            Pump(model.LastVoiceDecode);
            Assert.Equal(VoiceNotes.CantPlayText, model.VoiceViewOf(f, null, true).Note);

            // Our own note that this PC doesn't share (recorded on the member's other PC; "mine" is per member, not per PC):
            // it is fetched from that PC like anyone's (review win-n4n6 finding 2), never "can't play".
            var gone = Voice(id: "c1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f", mine: true);
            model.ToggleVoice(gone, null, mine: true);
            Assert.Null(model.VoiceViewOf(gone, null, true).Note);
        });
    }

    [Fact]
    public void Someone_elses_note_is_fetched_into_the_voice_cache_on_the_first_play()
    {
        OnSta(model =>
        {
            var asked = new List<FileAsk?>();
            Seed(model);
            model.UseFilesForTests(Widget, ask =>
            {
                asked.Add(ask);
                return Task.FromResult<ChatFilesReply?>(null);
            }, On(), new NoMedia(), Path.Combine(_dir, "programdata-shared"));
            var f = Voice();
            model.ToggleVoice(f, "Priya", mine: false);
            var ask = Assert.Single(asked, a => a is not null);
            Assert.Equal((FileAsk.Download, f.Id, model.VoiceCache), (ask!.Action, ask.Id, ask.Folder));
        });
    }

    // ---- Words and views ------------------------------------------------------------------------------------------------

    [Fact]
    public void Previews_read_voice_note_and_its_length_and_the_chat_line_is_a_player()
    {
        Assert.Equal("Voice note · 0:14", ChatFiles.Preview(Voice()));
        var said = new TeamMessage(41, "member", 9, "Priya Nair", "📎 Voice note.webm (56 KB)", At: Now, File: Voice());
        Assert.Equal("Voice note · 0:14", ChatFiles.PreviewLine(said)); // the chat list and a reply's quote
        var song = new ChatFile("x", "song.mp3", 10, "audio/mpeg", ChatFile.AudioKind, DurationS: 200);
        Assert.DoesNotContain("Voice note", ChatFiles.Preview(song));

        OnSta(model =>
        {
            Seed(model);
            var bubble = FileCard.Line(model, Voice(), "Priya", mine: false);
            Assert.IsType<VoiceBubble>(bubble);
            Assert.IsNotType<VoiceBubble>(FileCard.Line(model, song with { Id = "d1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f" }, "Priya", mine: false));
        });
    }

    [Fact]
    public void The_composer_shows_the_mic_when_empty_and_the_recording_bar_while_recording()
    {
        OnSta(model =>
        {
            Seed(model, micSeconds: 2);
            model.OpenConv("conv:3");
            var view = new TeamThreadView { Model = model, Width = 380, Height = 640 };
            view.Render();
            Layout(view);
            var mic = Assert.Single(Descendants<MicButton>(view));
            Assert.Equal(Visibility.Visible, mic.Visibility);
            Assert.Equal(VoiceNotes.MicTooltip, Name(mic));
            var bar = Assert.Single(Descendants<RecordingBar>(view));
            Assert.Equal(Visibility.Collapsed, bar.Visibility);

            model.VoiceClick("conv:3");
            view.Render();
            Layout(view);
            Assert.Same(mic, Assert.Single(Descendants<MicButton>(view))); // the same mic: a held mouse stays captured
            Assert.Equal(Visibility.Visible, bar.Visibility);
            Assert.Equal("Send voice note", Name(mic));
            Assert.Equal(VoiceNotes.ClickRecordingText, bar.StatusLine.Text);

            model.CancelVoice();
            view.Render();
            Layout(view);
            Assert.Equal(Visibility.Collapsed, bar.Visibility);
            Assert.Equal(VoiceNotes.MicTooltip, Name(mic));
        });
    }

    // ---- L74(1) · the window was shown ----------------------------------------------------------------------------------

    [Fact]
    public void The_window_shown_tells_the_service_at_most_once_in_ten_seconds()
    {
        OnSta(model =>
        {
            Seed(model);
            var told = 0;
            model.UseShownPipe(() =>
            {
                told++;
                return Task.CompletedTask;
            });
            var at = DateTimeOffset.UtcNow;
            Assert.True(model.OnWindowShown(at));
            Assert.False(model.OnWindowShown(at.AddSeconds(4)));
            Assert.True(model.OnWindowShown(at + TrayModel.ShownTellGap + TimeSpan.FromSeconds(1)));
            Assert.Equal(2, told);

            // No service: nothing breaks.
            model.UseShownPipe(() => Task.FromException(new TimeoutException()));
            Assert.True(model.OnWindowShown(at.AddMinutes(5)));
        });
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private static void Layout(FrameworkElement el)
    {
        var size = new Size(el.Width, el.Height);
        el.Measure(size);
        el.Arrange(new Rect(size));
        el.UpdateLayout();
    }

    private static string Name(DependencyObject d) => System.Windows.Automation.AutomationProperties.GetName(d);

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit)
            {
                yield return hit;
            }
            foreach (var deeper in Descendants<T>(child))
            {
                yield return deeper;
            }
        }
    }
}
