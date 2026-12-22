using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Zinwe.Agent.Core.Audio;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Audio;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// Review win-n4n6 (wave 10): the mic's buffers in queue order, the microphone privacy switch, the decode caps against a
/// crafted note, own notes from another PC, "Download it instead", the mic released at the cap and never left open behind
/// a hidden window, a blocked Concentus.dll, voice files tidied, refused file take-offs shown, and paste / drag safety.
/// Generated sound only (no microphone, no speaker).
/// </summary>
public sealed class VoiceCaptureReviewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v17r-" + Guid.NewGuid().ToString("N"));

    public VoiceCaptureReviewTests() => Directory.CreateDirectory(_dir);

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

    // ---- Finding 1: buffers come back in queue order -------------------------------------------------------------------

    [Fact]
    public void Buffers_are_read_in_the_order_winmm_queued_them_even_when_the_wrap_around_finishes_together()
    {
        // A fake winmm: 10 buffers queued 0…9, each re-queued at the end once read. The pump is late (GC, a busy PC):
        // buffers 8, 9 and then 0, 1 (re-queued, so newer) are all done when it wakes. Index order would read 0, 1 before
        // 8, 9 and swap 200 ms of the note; queue order reads 8, 9, 0, 1.
        var count = WaveInCapture.Buffers;
        Assert.True(count >= 8);
        var ring = new CaptureRing(count);
        var done = new bool[count];
        var read = new List<int>();
        void Finish(params int[] which)
        {
            foreach (var i in which)
            {
                done[i] = true;
            }
        }
        int Drain() => ring.Drain(i => done[i], i =>
        {
            read.Add(i);
            done[i] = false;
        });

        Finish(0, 1, 2, 3, 4, 5, 6, 7);
        Assert.Equal(8, Drain());
        Finish(8, 9, 0, 1); // the late wake-up: the wrap-around finished together
        Assert.Equal(4, Drain());
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 1], read);

        // A buffer that isn't done yet stops the drain, even when a later one (impossible in practice) says done.
        Finish(3);
        Assert.Equal(0, Drain());
        Assert.Equal(2, ring.Next);
        Finish(2);
        Assert.Equal(2, Drain());
        Assert.Equal([2, 3], read[^2..]);

        ring.Reset();
        Assert.Equal(0, ring.Next);
    }

    // ---- Finding 12: the microphone privacy switch ---------------------------------------------------------------------

    [Fact]
    public void Any_microphone_privacy_switch_set_to_deny_is_refused_before_the_open()
    {
        string? Read(bool machine, string key, string? pc, string? user, string? desktop) =>
            machine ? pc : key.EndsWith("NonPackaged", StringComparison.Ordinal) ? desktop : user;

        Assert.False(MicConsent.Denied((m, k) => Read(m, k, null, null, null))); // no keys: a PC that never changed them
        Assert.False(MicConsent.Denied((m, k) => Read(m, k, "Allow", "Allow", "Allow")));
        Assert.True(MicConsent.Denied((m, k) => Read(m, k, "Allow", "Allow", "Deny"))); // "Let desktop apps access…" off
        Assert.True(MicConsent.Denied((m, k) => Read(m, k, "Allow", "Deny", "Allow"))); // "Let apps access…" off
        Assert.True(MicConsent.Denied((m, k) => Read(m, k, "deny ", null, null))); // the PC's "Microphone access" off
        Assert.All(MicConsent.Keys, k => Assert.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone", k.Key, StringComparison.Ordinal));
        Assert.Contains(MicConsent.Keys, k => !k.Machine && k.Key.EndsWith(@"\NonPackaged", StringComparison.Ordinal));
        _ = MicConsent.ReadRegistry(false, MicConsent.Keys[1].Key); // the real registry: readable or null, never a throw
    }

    // ---- Findings 5 and 10: a crafted or huge note is never decoded in full ---------------------------------------------

    [Fact]
    public void A_note_bigger_than_the_cap_is_not_read_and_a_packet_bomb_is_not_decoded()
    {
        var cache = Path.Combine(_dir, "cache");

        // Over 8 MB on disk: refused before ReadAllBytes.
        var big = Path.Combine(_dir, "big.webm");
        var webm = OpusCodec.EncodeWebm(VoiceAudioTests.Sine(1));
        using (var f = File.Create(big))
        {
            f.Write(webm);
            f.SetLength(VoiceNotes.MaxPlayBytes + 1);
        }
        Assert.Null(OpusCodec.Playable(big, cache));

        // ~60 KB of 1-byte packets, each claiming 60 ms (SILK 60 ms, TOC only): 30 000 packets = 30 minutes of "sound".
        var bomb = Enumerable.Range(0, 30_000).Select(_ => new byte[] { 3 << 3 }).ToList();
        var ogg = Path.Combine(_dir, "bomb.ogg");
        File.WriteAllBytes(ogg, OggOpus.Write(new OpusStream(1, 312, bomb)));
        Assert.True(new FileInfo(ogg).Length < VoiceNotes.MaxPlayBytes);
        Assert.Null(OpusCodec.Playable(ogg, cache)); // says far more than 2 minutes: never decoded
        Assert.False(Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());

        // Decode itself stops at the cap, whatever a stream says (here 3 minutes of 60 ms packets).
        var pcm = OpusCodec.Decode(new OpusStream(1, 312, [.. bomb.Take(3000)]));
        Assert.InRange(pcm.Length, 1, (int)(VoiceNotes.MaxDecodeSeconds * OpusCodec.Rate) + 312);

        // A real 2-minute note still plays in full.
        var two = OpusCodec.Decode(AudioFiles.ReadOpus(OpusCodec.EncodeWebm(VoiceAudioTests.Sine(VoiceNotes.MaxSeconds)))!);
        Assert.InRange(two.Length, VoiceNotes.MaxSeconds * OpusCodec.Rate, VoiceNotes.MaxSeconds * OpusCodec.Rate + OpusCodec.FrameSamples);
    }

    [Fact]
    public void Making_an_encoder_never_lets_concentus_look_for_a_native_opus_dll()
    {
        _ = new OpusCodec.Encoder();
        Assert.False(Concentus.OpusCodecFactory.AttemptToUseNativeLibrary);
    }

    // ---- Findings 6 and 15: the BSD licence ships next to Concentus.dll ----------------------------------------------------

    [Fact]
    public void The_third_party_notices_ship_next_to_concentus_with_its_licence()
    {
        var notices = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        Assert.True(File.Exists(notices), notices);
        var text = File.ReadAllText(notices);
        Assert.Contains("Concentus 2.2.3", text, StringComparison.Ordinal);
        Assert.Contains("Xiph.Org Foundation", text, StringComparison.Ordinal);
        Assert.Contains("Redistributions in binary form must reproduce the above copyright notice", text, StringComparison.Ordinal);
        Assert.Contains("System.Memory 4.5.4", text, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Concentus.dll")));
    }
}

/// <summary>A mic that gives only silence (Windows' privacy switch on some PCs), as soon as it starts.</summary>
internal sealed class SilentCapture(double seconds) : IVoiceCapture
{
    public bool Stopped { get; private set; }

    public void Start(Action<short[]> samples)
    {
        for (var at = 0; at < seconds * OpusCodec.Rate; at += OpusCodec.Rate / 10)
        {
            samples(new short[OpusCodec.Rate / 10]);
        }
    }

    public void Stop() => Stopped = true;

    public void Dispose() => Stop();
}

[Collection(WpfCollection.Name)]
public sealed class V17VoiceReviewTests : IDisposable
{
    private const long Me = 7;
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v17vr-" + Guid.NewGuid().ToString("N"));

    public V17VoiceReviewTests()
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

    private static AgentStatus Status(long device = 1, bool removed = false) => new(removed ? AgentState.Rejected : AgentState.Connected,
        "1.7.0", "PC", device, Now, null, Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Skytechno",
        OwnerName: "Ananya Rao", TasksVersion: 1, TodosVersion: 1, ChatVersion: 1, FilesVersion: 1, Removed: removed);

    private static ChatFilesReply On(IReadOnlyList<FileState>? downloads = null, IReadOnlyList<SharedFile>? shared = null) =>
        new(true, new ChatFilesInfo(true, 2L * 1024 * 1024 * 1024, 30, true), downloads ?? [], [], 1, shared ?? []);

    private static TeamConversation Group() => new(3, TeamConversation.GroupKind, "Design",
        Members: [new(Me, "Vishal Shakya"), new(9, "Priya Nair")]);

    private static ChatFile Voice(string id = "a1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f", bool mine = false, long size = 56_000) =>
        new(id, VoiceNotes.FileName, size, VoiceNotes.Mime, ChatFile.AudioKind, DurationS: 14, SenderName: mine ? "Vishal Shakya" : "Priya Nair",
            SenderFirst: mine ? "Vishal" : "Priya", Mine: mine, Available: true, State: "ok", CreatedAt: Now);

    private static ChatFile Doc(int i, bool mine = false) =>
        new($"{i:00000000}-1d4b-4c55-9a77-0b1f3c2d4e5f", $"brief-{i}.pdf", 120_000, "application/pdf", ChatFile.DocumentKind,
            SenderName: mine ? "Vishal Shakya" : "Priya Nair", SenderFirst: mine ? "Vishal" : "Priya", Mine: mine, Available: true,
            State: "ok", CreatedAt: Now);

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

    private List<FileAsk?> Seed(TrayModel model, ChatFilesReply? files = null, AgentStatus? status = null, Func<IVoiceCapture>? mic = null,
        Func<IVoiceCapture, string, VoiceRecorder>? recorder = null, IReadOnlyList<DeviceTask>? tasks = null)
    {
        var asked = new List<FileAsk?>();
        model.UseForPreview(status ?? Status(), new TasksReply(true, TaskBackend.On, tasks ?? [], Now, 1),
            new ChatReply(true, TaskBackend.On, [Group()], [], null, Now, 1),
            new TodosReply(true, TaskBackend.On, [], Me, Now, 1), new TraySettings(), inApp: true, local: new LocalTaskSource(false, _dir));
        model.UseFilesForTests(Widget, ask =>
        {
            asked.Add(ask);
            return Task.FromResult<ChatFilesReply?>(null);
        }, files ?? On(), new NoMedia(), Path.Combine(_dir, "programdata-shared"));
        model.UseVoiceForTests(mic ?? (() => new FakeCapture(3)), new FakeOut(), recorder);
        return asked;
    }

    private static void Pump(Task? task = null)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = (task ?? Task.CompletedTask).ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static void Layout(FrameworkElement el)
    {
        var size = new Size(380, 900);
        el.Measure(size);
        el.Arrange(new Rect(size));
        el.UpdateLayout();
    }

    private static string Name(DependencyObject d) => System.Windows.Automation.AutomationProperties.GetName(d);

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self)
        {
            yield return self;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var deeper in Descendants<T>(VisualTreeHelper.GetChild(root, i)))
            {
                yield return deeper;
            }
        }
    }

    // ---- Finding 2: own notes from another PC, and "Download it instead" ------------------------------------------------

    [Fact]
    public void An_own_note_recorded_on_another_pc_is_fetched_through_the_relay_like_anyone_elses()
    {
        OnSta(model =>
        {
            var asked = Seed(model); // this PC shares nothing: the note came from the member's other PC
            var f = Voice(mine: true);
            Assert.Null(model.VoiceViewOf(f, null, mine: true).Note);
            model.ToggleVoice(f, null, mine: true);
            var ask = Assert.Single(asked, a => a is not null);
            Assert.Equal((FileAsk.Download, f.Id, model.VoiceCache), (ask!.Action, ask.Id, ask.Folder));

            // The other PC is off: the line says so in the member's own words.
            model.TakeFiles(On(downloads: [new FileState(f.Id, FileState.Waiting)]));
            var off = model.VoiceViewOf(f, null, mine: true);
            Assert.Equal((VoiceNotes.PlaysWhenOwnText, false), (off.Note, off.CanPlay));
        });
    }

    [Fact]
    public void A_note_that_cant_play_offers_a_download_or_the_members_own_copy_in_file_explorer()
    {
        OnSta(model =>
        {
            // Someone else's note that won't decode: "Download it instead" with a Download button doing the usual download.
            var theirs = Voice();
            var asked = Seed(model);
            model.ToggleVoice(theirs, "Priya", mine: false); // fetched into the voice cache…
            var fetched = Path.Combine(Directory.CreateDirectory(model.VoiceCache).FullName, "Voice note.webm");
            File.WriteAllBytes(fetched, [0x1A, 0x45, 0xDF, 0xA3, 0x80, 1, 2, 3]); // …and it is no sound
            model.TakeFiles(On(downloads: [new FileState(theirs.Id, FileState.Done, Path: fetched)]));
            Pump(model.LastVoiceDecode);
            asked.Clear();
            var view = model.VoiceViewOf(theirs, "Priya", false);
            Assert.Equal((VoiceNotes.CantPlayText, VoiceFix.Download), (view.Note, view.Fix));
            model.VoiceFixAction(theirs, "Priya", mine: false);
            var download = Assert.Single(asked, a => a is not null);
            Assert.Equal((FileAsk.Download, model.SaveFolder), (download!.Action, download.Folder));

            // The bubble shows the button, and reads as the board says.
            var bubble = (FrameworkElement)FileCard.Line(model, theirs, "Priya", mine: false);
            Layout(bubble);
            Assert.Equal("Voice note from Priya, 0:14", Name(bubble));
            Assert.Contains(Descendants<Button>(bubble), b => b.Visibility == Visibility.Visible && b.Content as string == VoiceNotes.DownloadText);
            Assert.Contains(Descendants<Button>(bubble), b => Name(b) == VoiceNotes.PlayName);
        });
        OnSta(model =>
        {
            // The member's own note, recorded here, that won't decode (e.g. a Windows N edition): Show in folder.
            var folder = Path.Combine(Widget, "voice-notes");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "voice-broken.webm");
            File.WriteAllBytes(path, [0x1A, 0x45, 0xDF, 0xA3, 0x80, 1, 2, 3]);
            var f = Voice(mine: true);
            Seed(model, files: On(shared: [new SharedFile(f.Id, f.Name, f.Size, "conv:3", Now, LocalPath: path)]));
            model.ToggleVoice(f, null, mine: true);
            Pump(model.LastVoiceDecode);
            Assert.Equal((VoiceNotes.CantPlayText, VoiceFix.ShowOwn), (model.VoiceViewOf(f, null, true).Note, model.VoiceViewOf(f, null, true).Fix));
            var bubble = (FrameworkElement)FileCard.Line(model, f, null, mine: true);
            Layout(bubble);
            Assert.Equal("Voice note from you, 0:14", Name(bubble));
            Assert.Contains(Descendants<Button>(bubble), b => b.Visibility == Visibility.Visible && b.Content as string == VoiceNotes.ShowInFolderText);

            // Sent from this PC and the recording is gone: no other PC holds it, so nothing is offered.
            var gone = Voice(id: "c1b2c3d4-1d4b-4c55-9a77-0b1f3c2d4e5f", mine: true);
            Seed(model, files: On(shared: [new SharedFile(gone.Id, gone.Name, gone.Size, "conv:3", Now, LocalPath: Path.Combine(folder, "missing.webm"))]));
            model.ToggleVoice(gone, null, mine: true);
            Assert.Equal((VoiceNotes.GoneHereText, VoiceFix.None), (model.VoiceViewOf(gone, null, true).Note, model.VoiceViewOf(gone, null, true).Fix));
        });
    }

    [Fact]
    public void A_voice_note_bigger_than_the_cap_is_never_fetched_to_play_and_shows_as_a_file_card()
    {
        OnSta(model =>
        {
            var asked = Seed(model);
            var huge = Voice(size: VoiceNotes.MaxPlayBytes + 1);
            model.ToggleVoice(huge, "Priya", mine: false);
            Assert.DoesNotContain(asked, a => a is not null);
            Assert.IsNotType<VoiceBubble>(FileCard.Line(model, huge, "Priya", mine: false));
        });
    }

    // ---- Finding 11: the mic is let go at the cap and never stays open behind a hidden window ---------------------------

    [Fact]
    public void At_two_minutes_the_mic_is_let_go_at_once_and_send_still_works()
    {
        OnSta(model =>
        {
            var mic = new FakeCapture(130);
            Seed(model, mic: () => mic);
            model.VoiceClick("conv:3");
            Pump();
            Assert.True(mic.Stopped); // Windows' "microphone in use" icon goes now, not when the member presses Send
            Assert.True(model.IsRecording("conv:3"));
            Assert.True(model.Recorder!.Capped);
            Assert.True(model.SendVoice());
            Assert.Equal(120d, Assert.Single(new MessageOutbox(Widget).PendingFiles()).DurationS);
        });
    }

    [Fact]
    public void Hiding_the_window_another_chat_another_tab_or_signing_out_drops_the_recording()
    {
        OnSta(model =>
        {
            var mic = new FakeCapture(3);
            Seed(model, mic: () => mic);
            model.OpenConv("conv:3");
            model.VoiceClick("conv:3");
            model.OnHidden();
            Assert.False(model.IsRecording("conv:3"));
            Assert.True(mic.Stopped);
            Assert.Empty(new MessageOutbox(Widget).PendingFiles()); // nothing sent
            Assert.False(Directory.Exists(model.VoiceFolder) && Directory.EnumerateFiles(model.VoiceFolder).Any());

            mic = new FakeCapture(3);
            model.OpenConv("conv:3");
            model.VoiceClick("conv:3");
            model.OpenConv(OutboxReply.AdminKey); // another chat
            Assert.False(model.IsRecording("conv:3"));
            Assert.True(mic.Stopped);

            mic = new FakeCapture(3);
            model.VoiceClick(OutboxReply.AdminKey);
            Assert.True(model.IsRecording(OutboxReply.AdminKey)); // the admin chat is open: recording for it goes on
            model.Go(Tab.Tasks);
            Assert.False(model.IsRecording(OutboxReply.AdminKey));
            Assert.True(mic.Stopped);

            mic = new FakeCapture(3);
            model.Go(Tab.Chat);
            model.OpenConv("conv:3");
            model.VoiceClick("conv:3");
            model.UseForPreview(Status(removed: true), null, null, inApp: false); // removed: not on the app screens any more
            model.VoiceAfterStatus();
            Assert.False(model.IsRecording("conv:3"));
            Assert.True(mic.Stopped);
        });
    }

    // ---- Finding 12: a silent mic says where to look --------------------------------------------------------------------

    [Fact]
    public void A_mic_that_gives_only_silence_says_where_to_look_once()
    {
        OnSta(model =>
        {
            Seed(model, mic: () => new SilentCapture(2));
            model.VoiceClick("conv:3");
            Pump();
            Assert.Equal(VoiceNotes.SilentMicText, model.Snack?.Text);
            model.CancelVoice();
        });
        OnSta(model =>
        {
            Seed(model, mic: () => new FakeCapture(2)); // a real tone: no hint
            model.VoiceClick("conv:3");
            Pump();
            Assert.NotEqual(VoiceNotes.SilentMicText, model.Snack?.Text);
            model.CancelVoice();
        });
    }

    // ---- Finding 14: Concentus.dll missing or blocked ----------------------------------------------------------------------

    [Fact]
    public void A_blocked_or_missing_codec_dll_says_voice_notes_are_unavailable_and_the_tray_stays_up()
    {
        foreach (var failure in new Func<Exception>[]
        {
            () => new FileLoadException("Concentus.dll was blocked by your organization's policy"),
            () => new FileNotFoundException("Concentus.dll"),
            () => new TypeInitializationException("Zinwe.Agent.Tray.Audio.OpusCodec", new FileNotFoundException()),
        })
        {
            OnSta(model =>
            {
                var mic = new FakeCapture(3);
                Seed(model, mic: () => mic, recorder: (_, _) => throw failure());
                Assert.False(model.VoiceDown("conv:3"));
                Assert.Equal(VoiceNotes.UnavailableText, model.Snack?.Text);
                Assert.True(mic.Stopped); // the capture made for it is let go
                Assert.False(model.IsRecording("conv:3"));
            });
        }
    }

    // ---- Finding 16: voice files tidied ---------------------------------------------------------------------------------------

    [Fact]
    public void Removal_wipes_the_voice_files_and_another_member_on_this_pc_loses_the_decoded_notes_and_what_isnt_shared()
    {
        OnSta(model =>
        {
            Seed(model, status: Status(device: 1));
            model.VoiceAfterStatus(); // remembers device 1
            var cache = Directory.CreateDirectory(model.VoiceCache).FullName;
            var notes = Directory.CreateDirectory(model.VoiceFolder).FullName;
            var pasted = Directory.CreateDirectory(model.PastedFolder).FullName;
            File.WriteAllBytes(Path.Combine(cache, "a.wav"), [1]);
            var shared = Path.Combine(notes, "voice-shared.webm");
            var old = Path.Combine(notes, "voice-old-member.webm");
            var picture = Path.Combine(pasted, "Pasted picture.png");
            File.WriteAllBytes(shared, [1]);
            File.WriteAllBytes(old, [1]);
            File.WriteAllBytes(picture, [1]);

            // Connected as another member (device 2): decoded notes go at once; recordings and pictures this PC no longer
            // shares go once the service's files answer is in.
            Seed(model, status: Status(device: 2));
            model.VoiceAfterStatus();
            Assert.Empty(Directory.EnumerateFiles(cache));
            Assert.True(File.Exists(old));
            model.TakeFiles(On(shared: [new SharedFile("s1", "Voice note.webm", 1, "conv:3", Now, LocalPath: shared)]));
            Assert.True(File.Exists(shared));
            Assert.False(File.Exists(old));
            Assert.False(File.Exists(picture));

            // Removed: everything goes.
            File.WriteAllBytes(Path.Combine(cache, "b.wav"), [1]);
            model.UseForPreview(Status(device: 2, removed: true), null, null, inApp: false);
            model.VoiceAfterStatus();
            Assert.Empty(Directory.EnumerateFiles(cache));
            Assert.False(File.Exists(shared));
        });
    }

    [Fact]
    public void A_pasted_picture_taken_off_the_send_tray_is_deleted_and_old_files_go_at_start()
    {
        OnSta(model =>
        {
            Seed(model);
            var pasted = Directory.CreateDirectory(model.PastedFolder).FullName;
            var picture = Path.Combine(pasted, "Pasted picture 2026-12-22 10.00.00.png");
            var bitmap = new RenderTargetBitmap(8, 8, 96, 96, PixelFormats.Pbgra32);
            bitmap.Freeze();
            using (var s = File.Create(picture))
            {
                var e = new PngBitmapEncoder();
                e.Frames.Add(BitmapFrame.Create(bitmap));
                e.Save(s);
            }
            Assert.True(model.Attach("conv:3", [picture]));
            var draft = Assert.Single(model.Attached("conv:3"));
            model.RemoveAttach("conv:3", draft);
            Assert.False(File.Exists(picture));

            // A file the member picked from elsewhere is never deleted.
            var own = Path.Combine(_dir, "mine.png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"), own);
            Assert.True(model.Attach("conv:3", [own]));
            model.RemoveAttach("conv:3", Assert.Single(model.Attached("conv:3")));
            Assert.True(File.Exists(own));

            // At start: recordings and pictures older than 31 days, decoded notes older than 7.
            var oldNote = Path.Combine(Directory.CreateDirectory(model.VoiceFolder).FullName, "voice-old.webm");
            var oldWav = Path.Combine(Directory.CreateDirectory(model.VoiceCache).FullName, "old.wav");
            var oldPic = Path.Combine(pasted, "old.png");
            foreach (var (p, age) in new[] { (oldNote, 32), (oldWav, 8), (oldPic, 32) })
            {
                File.WriteAllBytes(p, [1]);
                File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-age));
            }
            model.SweepVoiceAndPasted();
            Assert.False(File.Exists(oldNote) || File.Exists(oldWav) || File.Exists(oldPic));
        });
    }

    // ---- Finding 4: a refused take-off keeps the file, with Retry and ✕ ------------------------------------------------------

    [Fact]
    public void A_take_off_the_backend_refused_shows_the_file_again_with_retry_and_dismiss()
    {
        OnSta(model =>
        {
            var mine = Doc(2, mine: true);
            Seed(model, tasks: [new DeviceTask(5, "Share the report", Status: "progress", CreatedAt: Now.AddDays(-1), Attachments: [Doc(1), mine])]);
            var it = model.ItemByRemote(5)!;
            model.RemoveTaskFile(it, mine);
            Assert.Equal([Doc(1).Id], model.TaskFilesOf(it).Select(f => f.Id)); // pending: hidden

            var outbox = new MessageOutbox(Widget);
            var item = Assert.Single(outbox.PendingFiles());
            outbox.Update(item.Id, i => i with { Refused = true, Error = "You can't remove this file." });
            Assert.Equal([Doc(1).Id, mine.Id], model.TaskFilesOf(it).Select(f => f.Id)); // refused: still on the task
            Assert.NotNull(model.RefusedDetach(it, mine));
            Assert.Null(model.RefusedDetach(it, Doc(1)));

            var section = TaskFilesView.Section(it, model);
            Layout(section);
            var texts = Descendants<TextBlock>(section).Select(t => t.Text).ToList();
            Assert.Contains("You can't remove this file.", texts);
            Assert.Single(Descendants<Button>(section), b => Name(b) == "Retry removing brief-2.pdf");
            Assert.Contains(Descendants<Button>(section), b => Name(b) == TaskFiles.KeepOnTaskText + " brief-2.pdf");

            model.RetryFile(Assert.Single(outbox.PendingFiles()));
            Assert.Equal([Doc(1).Id], model.TaskFilesOf(it).Select(f => f.Id)); // trying again: hidden again

            outbox.Update(item.Id, i => i with { Refused = true, Error = "" });
            model.RemoveFile(Assert.Single(outbox.PendingFiles())); // ✕: keep it on the task, stop trying
            Assert.Empty(outbox.PendingFiles());
            Assert.Equal(2, model.TaskFilesOf(it).Count);
        });
    }

    // ---- Findings 13 and 17: paste and drag safety -----------------------------------------------------------------------------

    [Fact]
    public void A_huge_picture_is_refused_and_a_normal_one_is_frozen_for_saving_off_the_window_thread()
    {
        Assert.False(DropPaste.TooBig(3840, 2160));
        Assert.False(DropPaste.TooBig(7000, 7000));
        Assert.True(DropPaste.TooBig(8000, 8000));
        Assert.True(DropPaste.TooBig(100_000, 600));
        OnSta(_ =>
        {
            // 64 megapixels at 1 bit a pixel (8 MB): only its size is looked at.
            var huge = BitmapSource.Create(8000, 8000, 96, 96, PixelFormats.BlackWhite, null, new byte[1000 * 8000], 1000);
            Assert.Equal((null, null, DropPaste.PictureTooBigText), DropPaste.Ready(huge));

            var shot = new RenderTargetBitmap(64, 48, 96, 96, PixelFormats.Pbgra32); // not frozen, as from the clipboard
            var (files, image, problem) = DropPaste.Ready(shot);
            Assert.Null(files);
            Assert.Null(problem);
            Assert.True(image!.IsFrozen);
            var folder = Path.Combine(_dir, "pasted");
            var saved = Task.Run(() => DropPaste.SavePicture(image, folder)).GetAwaiter().GetResult(); // another thread
            Assert.True(File.Exists(saved));
        });
    }

    [Fact]
    public void Dragging_over_only_looks_at_the_format_and_the_paths_are_checked_at_the_drop()
    {
        OnSta(_ =>
        {
            var offline = new DataObject(DataFormats.FileDrop, new[] { @"\\offline-server-zinwe-test\share\report.pdf" });
            Assert.True(DropPaste.HasFileDrop(offline)); // no File.Exists on the share while the mouse moves
            Assert.Null(DropPaste.DroppedFiles(offline)); // checked once, at the drop
            Assert.False(DropPaste.HasFileDrop(new DataObject(DataFormats.UnicodeText, "hello")));
            Assert.False(DropPaste.HasFileDrop(null));
        });
    }
}
