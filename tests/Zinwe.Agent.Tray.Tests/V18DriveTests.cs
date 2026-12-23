using System.IO;
using System.Windows;
using System.Windows.Controls;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.8 · FILE-02 / CHAT-05 / FILE-05 / FILE-04 on the tray (WN2-WN5): the ask sheet only for an "Ask each time" rule (never
/// for a voice note or a private chat) and the member's choice on each outbox item; "From Drive" in the attach menu and
/// <c>/drive</c> in the composer; the Drive list (search through the service, no videos on a task, Add = a <c>file_ref</c>
/// outbox item with no path); Drive files on the add-task sheet; the card's Drive line in every state; the task row words;
/// and a 1.7 service or backend showing none of it. Everything runs in a temp folder.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class V18DriveTests : IDisposable
{
    private const long Me = 7;
    private const string FileId = "6f1c2a8e-1d4b-4c55-9a77-0b1f3c2d4e5f";
    private const string OtherId = "7a2d3b9f-2e5c-4d66-8b88-1c2d3e4f5a6b";
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v18d-" + Guid.NewGuid().ToString("N"));
    private readonly List<FileAsk?> _asked = [];

    public V18DriveTests()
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

    private static AgentStatus Status(int? filesVersion = 1) => new(AgentState.Connected, "1.8.0", "PC", 1, Now, null,
        Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Kitecrest", OwnerName: "Ravi Menon", TasksVersion: 1,
        TodosVersion: 1, ChatVersion: 1, FilesVersion: filesVersion);

    private static DriveRules Rules(bool connected = true, string mode = DriveRules.Drive, params DriveRule[] rules) =>
        new(connected, mode, 3, rules);

    private static ChatFilesReply Files(DriveRules? drive, IReadOnlyList<DriveUploadState>? uploads = null, DriveSearchReply? search = null,
        int version = 1) =>
        new(true, new ChatFilesInfo(true, 2L * 1024 * 1024 * 1024, 30, true, drive), [], [], version, [], uploads, search);

    private static TeamConversation Group() => new(3, TeamConversation.GroupKind, "Design",
        Members: [new(Me, "Vishal Shakya"), new(9, "Priya Nair")]);

    private static TeamConversation Direct() => new(4, TeamConversation.DirectKind, "Priya Nair",
        Members: [new(Me, "Vishal Shakya"), new(9, "Priya Nair")]);

    private static ChatFile Doc(string id = FileId, string name = "Invoice-Dec.pdf", string kind = ChatFile.DocumentKind, string? store = null,
        string? drive = null, string? opens = null, bool mine = false, string state = "ok", string? stoppedBy = null) =>
        new(id, name, 250_880, kind == ChatFile.VideoKind ? "video/mp4" : "application/pdf", kind, SenderName: mine ? "Vishal Shakya" : "Karan Mehta",
            SenderFirst: mine ? "Vishal" : "Karan", Mine: mine, Available: state == "ok", State: state, CreatedAt: Now, Store: store,
            DriveState: drive, Opens: opens, StoppedBy: stoppedBy);

    private static DeviceTask Task5() => new(5, "Share the report", Status: "progress", CreatedAt: Now.AddDays(-1), Attachments: []);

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

    /// <summary>Seeds the tray; <paramref name="answer"/> = what the service says to a files ask (null = nothing new).</summary>
    private void Seed(TrayModel model, ChatFilesReply? files, AgentStatus? status = null, Func<FileAsk?, ChatFilesReply?>? answer = null,
        IReadOnlyList<DeviceTask>? tasks = null)
    {
        model.UseForPreview(status ?? Status(), new TasksReply(true, TaskBackend.On, tasks ?? [], Now, 1),
            new ChatReply(true, TaskBackend.On, [Group(), Direct()], [], null, Now, 1),
            new TodosReply(true, TaskBackend.On, [], Me, Now, 1, TaskBackend.On), new TraySettings(), inApp: true, local: new LocalTaskSource(false, _dir));
        model.UseFilesForTests(Widget, ask =>
        {
            _asked.Add(ask);
            return Task.FromResult(answer?.Invoke(ask));
        }, files, new NoMedia(), Path.Combine(_dir, "programdata-shared"));
    }

    private string Picked(string name, long bytes = 4096)
    {
        var folder = Path.Combine(_dir, "picked");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using var f = new FileStream(path, FileMode.Create);
        f.SetLength(bytes);
        return path;
    }

    private static void Pump(Task? task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = (task ?? Task.CompletedTask).ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ---- A 1.7 service or backend: v1.7 exactly ---------------------------------------------------------------------

    [Fact]
    public void Without_a_drive_block_the_tray_is_v17_exactly()
    {
        OnSta(model =>
        {
            Seed(model, Files(null));
            Assert.False(model.DriveAware);
            Assert.False(model.DriveConnected);
            Assert.Equal(DriveRules.Pc, model.DriveDecision("conv:3", ChatFile.DocumentKind, 10));
            Assert.Null(model.DriveLine(Doc(), mine: false, "Karan", "conv:3"));
            Assert.Null(model.DriveLine(Doc(mine: true), mine: true, "Vishal", "conv:3"));
            Assert.Null(model.DriveTaskMeta(Doc()));
            Assert.False(model.OpenDrivePicker("conv:3", forTask: false));
            Assert.Null(model.DrivePicker);

            var host = new Border();
            Assert.Empty(DriveViews.MenuEntries(model, "conv:3")); // the v1.7 attach menu
            Assert.False(DriveViews.TryCommand(host, model, "conv:3", "/drive"));
            Assert.Null(DriveViews.CardLine(model, Doc(), false, "Karan", "conv:3"));

            // Sending never asks and never carries a store choice.
            model.Attach("conv:3", [Picked("a.pdf")]);
            Pump(model.LastAttachDescribed);
            Assert.True(model.SendFiles("conv:3", ""));
            Assert.Null(model.DriveAsking);
            Pump(model.LastFileQueued);
            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Null(item.StoreChoice);
            Assert.Null(item.FileRef);
        });
        // A 1.7 service (no files version) never even asks the pipe.
        OnSta(model =>
        {
            Seed(model, Files(Rules()), status: Status(filesVersion: null));
            Assert.False(model.DriveAware);
            Assert.False(model.OpenDrivePicker("conv:3", forTask: false));
        });
    }

    // ---- The ask sheet (FILE-02) ---------------------------------------------------------------------------------------

    [Fact]
    public void An_ask_each_time_rule_opens_the_sheet_and_the_choice_goes_on_each_file()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(mode: DriveRules.Ask)));
            model.Attach("conv:3", [Picked("a.pdf"), Picked("b.pdf")]);
            Pump(model.LastAttachDescribed);
            Assert.False(model.SendFiles("conv:3", "  For the review "));
            Assert.Equal(new DriveAsk("conv:3", "  For the review ", 2), model.DriveAsking);
            Assert.Equal(2, model.Attached("conv:3").Count); // nothing went yet
            Assert.Empty(new MessageOutbox(Widget).PendingFiles());

            var sheet = Laid(DriveViews.AskSheet(model));
            var texts = Descendants<TextBlock>(sheet).Select(t => t.Text).ToList();
            Assert.Contains(DriveFiles.AskTitle(2), texts);
            Assert.Contains(DriveFiles.AskSend(2), Descendants<Button>(sheet).Select(Name).Concat(texts));

            Assert.False(model.ChooseStore("somewhere"));
            Assert.True(model.ChooseStore(OutboxReply.StoreDrive));
            Assert.Null(model.DriveAsking);
            Pump(model.LastFileQueued);
            var items = new MessageOutbox(Widget).PendingFiles();
            Assert.Equal(2, items.Count);
            Assert.All(items, i => Assert.Equal(OutboxReply.StoreDrive, i.StoreChoice));
            Assert.Equal("For the review", items[^1].Body);
        });
    }

    [Fact]
    public void Cancel_on_the_ask_sheet_sends_nothing_and_keep_on_this_pc_sends_pc()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(true, DriveRules.Drive, new DriveRule([ChatFile.DocumentKind], null, DriveRules.Ask))));
            model.Attach("conv:3", [Picked("a.pdf")]);
            Pump(model.LastAttachDescribed);
            Assert.False(model.SendFiles("conv:3", ""));
            Assert.NotNull(model.DriveAsking);
            model.CancelDriveAsk();
            Assert.Null(model.DriveAsking);
            Assert.Single(model.Attached("conv:3"));
            Assert.Empty(new MessageOutbox(Widget).PendingFiles());
            Assert.False(model.ChooseStore(OutboxReply.StorePc)); // the sheet is closed

            model.SendFiles("conv:3", "");
            Assert.True(model.ChooseStore(OutboxReply.StorePc));
            Pump(model.LastFileQueued);
            Assert.Equal(OutboxReply.StorePc, Assert.Single(new MessageOutbox(Widget).PendingFiles()).StoreChoice);
        });
    }

    [Fact]
    public void No_sheet_for_a_drive_or_pc_rule_a_private_chat_a_disconnected_drive_or_a_voice_note()
    {
        OnSta(model =>
        {
            // A photo rule says ask; a document goes by the mode (drive): no sheet, no choice.
            Seed(model, Files(Rules(true, DriveRules.Drive, new DriveRule([ChatFile.ImageKind], null, DriveRules.Ask))));
            model.Attach("conv:3", [Picked("a.pdf")]);
            Pump(model.LastAttachDescribed);
            Assert.True(model.SendFiles("conv:3", ""));
            Assert.Null(model.DriveAsking);
            Pump(model.LastFileQueued);
            Assert.Single(new MessageOutbox(Widget).PendingFiles(), i => i.StoreChoice is null && i.FileName == "a.pdf"); // a drive rule: no choice sent

            // A private chat: always this PC (the server's DR7), so never the sheet.
            Assert.True(model.IsPrivateChat("conv:4"));
            Assert.True(model.IsPrivateChat("direct:9"));
            Assert.False(model.IsPrivateChat("conv:3"));
            Assert.Equal(DriveRules.Pc, model.DriveDecision("conv:4", ChatFile.ImageKind, 10));
            Assert.Equal(DriveRules.Ask, model.DriveDecision("conv:3", ChatFile.ImageKind, 10));
            // A voice note never asks.
            Assert.Equal(DriveRules.Drive, model.DriveDecision("conv:3", ChatFile.ImageKind, 10, voiceNote: true));
            Assert.Equal(DriveRules.AdminTarget, model.DriveTargetKind(OutboxReply.AdminKey));
            Assert.Equal(DriveRules.TaskTarget, model.DriveTargetKind("taskfile:5"));
            Assert.Null(model.DriveTargetKind("conv:99")); // a chat the tray doesn't know: no guess
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules(connected: false, mode: DriveRules.Ask)));
            Assert.Equal(DriveRules.Pc, model.DriveDecision("conv:3", ChatFile.DocumentKind, 10));
            model.Attach("conv:3", [Picked("a.pdf")]);
            Pump(model.LastAttachDescribed);
            Assert.True(model.SendFiles("conv:3", ""));
            Assert.Null(model.DriveAsking);
        });
    }

    // ---- From Drive (CHAT-05) ------------------------------------------------------------------------------------------

    [Fact]
    public void The_attach_menu_has_from_this_pc_and_from_drive_and_a_private_chat_says_its_files_stay()
    {
        // (The menu is checked as entries: a theme MenuItem made on a second test thread can't use the first one's brushes.)
        OnSta(model =>
        {
            Seed(model, Files(Rules()));
            var group = DriveViews.MenuEntries(model, "conv:3");
            Assert.Equal([DriveViews.MenuEntry.Head, DriveViews.MenuEntry.Line, DriveViews.MenuEntry.Drive], group.Select(e => e.Kind));
            Assert.Equal(DriveFiles.FromThisPc, group[0].Label);
            Assert.Equal(new DriveViews.MenuEntry(DriveViews.MenuEntry.Drive, DriveFiles.FromDrive, DriveFiles.FromDriveSub, true), group[2]);

            var direct = DriveViews.MenuEntries(model, "conv:4");
            Assert.Equal(new DriveViews.MenuEntry(DriveViews.MenuEntry.Note, DriveFiles.PrivateChatNote), direct[^1]);
            Assert.Equal(DriveFiles.PrivateChatNote, DriveViews.MenuEntries(model, "direct:9")[^1].Label);
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules(connected: false)));
            var drive = DriveViews.MenuEntries(model, "conv:3").Single(e => e.Kind == DriveViews.MenuEntry.Drive);
            Assert.False(drive.Enabled); // Drive isn't connected: shown, turned off, with why
            Assert.Equal(DriveFiles.DriveOffSub("Kitecrest"), drive.Sub);
            Assert.True(DriveViews.TryCommand(new Border(), model, "conv:3", "/drive"));
            Assert.Equal(DriveFiles.DriveOffSub("Kitecrest") + ".", model.Snack?.Text);
            Assert.Null(model.DrivePicker);
        });
    }

    [Fact]
    public void Slash_drive_searches_through_the_service_and_add_posts_the_drive_file_by_reference()
    {
        var rows = new[]
        {
            new DriveSearchResult(Doc(), DriveRules.GroupTarget, 3, "Design", Now.AddDays(-2)),
            new DriveSearchResult(Doc(OtherId, "Walkthrough.mp4", ChatFile.VideoKind), DriveRules.TaskTarget, 5, null, null),
        };
        OnSta(model =>
        {
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply(ask.Name ?? "", ask.Folder ?? "", rows), version: 2)
                : null);
            Assert.Equal("invoice", DriveFiles.CommandQuery("/drive invoice"));
            Assert.Equal("", DriveFiles.CommandQuery("  /DRIVE "));
            Assert.Null(DriveFiles.CommandQuery("/drivers wanted"));
            Assert.Null(DriveFiles.CommandQuery("see /drive"));

            Assert.True(model.OpenDrivePicker("conv:3", forTask: false, " invoice "));
            Pump(model.LastDriveSearch);
            var ask = Assert.Single(_asked, a => a?.Action == FileAsk.Search);
            Assert.Equal(("invoice", ""), (ask!.Name, ask.Folder));
            Assert.Equal(new DrivePicking("conv:3", false, "invoice"), model.DrivePicker);
            Assert.Equal(2, model.DriveRows!.Count);
            Assert.Null(model.DriveEmpty);
            Assert.StartsWith("245 KB · Design · ", model.DriveRowMeta(rows[0]), StringComparison.Ordinal);
            Assert.Equal("245 KB · A task", model.DriveRowMeta(rows[1]));

            // A chip searches again; the old answer doesn't show for the new words.
            model.SearchDrive("invoice", ChatFile.DocumentKind);
            Assert.Equal(ChatFile.DocumentKind, model.DrivePicker!.Kind);
            Pump(model.LastDriveSearch);
            Assert.Equal(ChatFile.DocumentKind, _asked.Last()!.Folder);

            Assert.True(model.PickDrive(rows[0]));
            Assert.Null(model.DrivePicker);
            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal(("conv:3", FileId, "Invoice-Dec.pdf", 250_880L), (item.ChatKey, item.FileRef, item.FileName, item.FileSize));
            Assert.True(string.IsNullOrEmpty(item.FilePath)); // nothing is read from this PC
            Assert.False(model.PickDrive(rows[0])); // the list is closed
        });
    }

    [Fact]
    public void A_tasks_drive_list_has_no_videos_and_says_when_nothing_matches()
    {
        OnSta(model =>
        {
            DriveSearchResult[] rows = [new(Doc()), new(Doc(OtherId, "Walkthrough.mp4", ChatFile.VideoKind))];
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply(ask.Name ?? "", ask.Folder ?? "", ask.Name == "zzz" ? [] : rows), version: 2)
                : null, tasks: [Task5()]);
            Assert.DoesNotContain(DriveFiles.Chips(forTask: true), c => c.Kind == ChatFile.VideoKind);
            Assert.True(model.OpenDrivePicker("taskfile:5", forTask: true));
            Pump(model.LastDriveSearch);
            Assert.Equal(["Invoice-Dec.pdf"], model.DriveRows!.Select(r => r.File.Name));
            Assert.False(model.PickDrive(rows[1]));
            model.SearchDrive("", ChatFile.VideoKind); // no Videos chip on a task
            Assert.Equal("", model.DrivePicker!.Kind);

            model.SearchDrive("zzz", "");
            Pump(model.LastDriveSearch);
            Assert.Equal((DriveFiles.PickerNoMatch("zzz"), (string?)DriveFiles.PickerNoMatchSub), model.DriveEmpty); // board: "Try another name, or pick All."

            Assert.True(model.PickDrive(rows[0]));
            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal(("taskfile:5", FileId), (item.ChatKey, item.FileRef));
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply("", "", []), version: 2) : null);
            model.OpenDrivePicker("conv:3", forTask: false);
            Pump(model.LastDriveSearch);
            Assert.Equal((DriveFiles.PickerEmpty, DriveFiles.PickerEmptySub), model.DriveEmpty);
            model.CloseDrivePicker();
            Assert.Null(model.DrivePicker);
        });
    }

    // ---- Task files (FILE-05) ------------------------------------------------------------------------------------------

    [Fact]
    public void Drive_files_picked_on_the_add_task_sheet_go_by_reference_once_it_is_saved()
    {
        OnSta(model =>
        {
            var row = new DriveSearchResult(Doc());
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply("", "", [row]), version: 2) : null);
            model.OpenNewTask();
            Assert.True(model.OpenDrivePicker(TrayModel.SheetTarget, forTask: true));
            Pump(model.LastDriveSearch);
            Assert.True(model.PickDrive(row));
            model.OpenDrivePicker(TrayModel.SheetTarget, forTask: true);
            Assert.True(model.PickDrive(row)); // the same file twice: once on the list
            Assert.Equal([FileId], model.Form.DriveList.Select(d => d.File.Id));
            Assert.Empty(new MessageOutbox(Widget).PendingFiles()); // it waits for the task

            var pc = Picked("notes.docx", 300);
            model.AddSheetFiles([pc]);
            var list = Laid(TaskFilesView.SheetList(model));
            var texts = Descendants<TextBlock>(list).Select(t => t.Text).ToList();
            Assert.Contains("Invoice-Dec.pdf", texts);
            Assert.Contains(texts, t => t.Contains(DriveFiles.StaysOnPc, StringComparison.Ordinal));

            model.SetForm(model.Form with { Title = "Site visit notes" });
            Assert.True(model.SaveForm());
            Pump(model.LastFileQueued);
            var saved = model.TaskList.Single(t => t.Title == "Site visit notes");
            var items = new MessageOutbox(Widget).PendingFiles();
            Assert.Equal(2, items.Count);
            Assert.All(items, i => Assert.Equal(TaskFiles.TodoKey(saved.ClientId!), i.ChatKey));
            Assert.Contains(items, i => i.FileRef == FileId && string.IsNullOrEmpty(i.FilePath));
            Assert.Contains(items, i => i.FilePath == pc && i.FileRef is null);

            model.OpenNewTask();
            Assert.Empty(model.Form.DriveList); // a new sheet starts empty
        });
    }

    [Fact]
    public void A_task_row_says_where_its_file_opens_and_the_panel_note_says_where_new_files_go()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules()), tasks: [Task5()]);
            Assert.Equal("245 KB · " + DriveFiles.OpensAnywhereText,
                model.DriveTaskMeta(Doc(store: ChatFile.StoreDrive, drive: ChatFile.DriveReady)));
            Assert.Equal("245 KB · " + DriveFiles.OpensWhileOn("Karan"), model.DriveTaskMeta(Doc(store: ChatFile.StorePc)));
            var section = Laid(TaskFilesView.Section(model.ItemByRemote(5)!, model));
            Assert.Contains(Descendants<TextBlock>(section), t => t.Text == DriveFiles.TaskPanelNote("Kitecrest", false));
        });
    }

    // ---- Card states (FILE-04) -----------------------------------------------------------------------------------------

    [Fact]
    public void The_card_says_where_a_file_is_in_every_drive_state()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(true, DriveRules.Drive, new DriveRule([ChatFile.VideoKind], 500, DriveRules.Pc)), uploads:
            [
                new DriveUploadState(FileId, DriveUploadState.Uploading, 42, 100),
            ]));
            // Mine, uploading now.
            var up = model.DriveLine(Doc(mine: true, store: ChatFile.StoreDrive, drive: ChatFile.DriveUploading), true, "Vishal", "conv:3")!;
            Assert.Equal(DriveFiles.UploadingText(42), up.Title);
            Assert.Equal(DriveUploadState.Uploading, up.Upload);
            // Someone else's file on Drive, ready.
            Assert.Equal(DriveFiles.OnDriveText, model.DriveLine(Doc(OtherId, store: ChatFile.StoreDrive, drive: ChatFile.DriveReady), false, "Karan", "conv:3")!.Title);
            Assert.Equal(DriveFiles.OnDriveText, model.DriveLine(Doc(OtherId, opens: ChatFile.OpensAnywhere), false, "Karan", "conv:3")!.Title);
            // Someone else's file kept on their PC.
            Assert.Equal(DriveFiles.OpensWhileOn("Karan"), model.DriveLine(Doc(OtherId, store: ChatFile.StorePc), false, "Karan", "conv:3")!.Title);
            // Missing from Drive, Drive disconnected, stopped by the admin: warnings.
            var missing = model.DriveLine(Doc(OtherId, store: ChatFile.StoreDrive, drive: ChatFile.DriveMissing), false, "Karan", "conv:3")!;
            Assert.Equal((DriveFiles.NotOnDriveText, true), (missing.Title, missing.Warn));
            var off = model.DriveLine(Doc(OtherId, store: ChatFile.StoreDrive, drive: ChatFile.DriveOff), false, "Karan", "conv:3")!;
            Assert.Equal((DriveFiles.DriveNotConnectedText, DriveFiles.DriveOffCardSub("Kitecrest", "Ravi Menon")), (off.Title, off.Sub));
            var stopped = model.DriveLine(Doc(OtherId, state: ChatFile.StateStopped, stoppedBy: "owner"), false, "Karan", "conv:3")!;
            Assert.Equal(DriveFiles.StoppedByText("Ravi Menon"), stopped.Title);
            // My own file kept on this PC: in a private chat, and by a rule, it says why.
            var direct = model.DriveLine(Doc(OtherId, mine: true, store: ChatFile.StorePc), true, "Vishal", "conv:4")!;
            Assert.Equal((ChatFiles.OwnFileText, DriveFiles.PrivateChatSub), (direct.Title, direct.Sub));
            var big = Doc(OtherId, "site.mp4", ChatFile.VideoKind, mine: true, store: ChatFile.StorePc) with { Size = 600 * DriveRules.Mb };
            var rule = model.DriveLine(big, true, "Vishal", "conv:3")!;
            Assert.Equal(DriveFiles.RuleSub("Ravi Menon", new DriveRule([ChatFile.VideoKind], 500, DriveRules.Pc)), rule.Sub);

            // The card's line: the bar and Cancel while it uploads.
            var line = Laid(DriveViews.CardLine(model, Doc(mine: true, store: ChatFile.StoreDrive, drive: ChatFile.DriveUploading), true, "Vishal", "conv:3")!);
            Assert.Contains(Descendants<TextBlock>(line), t => t.Text == DriveFiles.UploadingText(42));
            Assert.Contains(Descendants<Grid>(line), g => g.Tag is 42 && Name(g) == DriveFiles.UploadingName("Invoice-Dec.pdf", 42));
            Assert.Contains(Descendants<Button>(line), b => Name(b).StartsWith(DriveFiles.CancelText, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void A_failed_upload_offers_try_again_and_keep_on_this_pc_and_each_goes_to_the_service()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(), uploads: [new DriveUploadState(FileId, DriveUploadState.Failed, 10, 100, "quota")]));
            var mine = Doc(mine: true, store: ChatFile.StoreDrive, drive: ChatFile.DriveFailed);
            var failed = model.DriveLine(mine, true, "Vishal", "conv:3")!;
            Assert.Equal((DriveFiles.UploadFailedText, true), (failed.Title, failed.Warn));
            var line = Laid(DriveViews.CardLine(model, mine, true, "Vishal", "conv:3")!);
            var buttons = Descendants<Button>(line).Select(Name).ToList();
            Assert.Contains(buttons, b => b.StartsWith(DriveFiles.TryAgainText, StringComparison.Ordinal));
            Assert.Contains(buttons, b => b.StartsWith(DriveFiles.KeepOnPc, StringComparison.Ordinal));

            model.RetryDriveUpload(FileId);
            model.KeepOnPc(FileId);
            model.CancelDriveUpload(FileId);
            Assert.Equal([FileAsk.DriveRetry, FileAsk.DriveKeep, FileAsk.DriveCancel],
                _asked.Where(a => a is not null && a.Id == FileId).Select(a => a!.Action));
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules(), uploads: [new DriveUploadState(FileId, DriveUploadState.Waiting)]));
            var waiting = model.DriveLine(Doc(mine: true), true, "Vishal", "conv:3")!;
            Assert.Equal((DriveFiles.WaitingText, DriveFiles.WaitingSub), (waiting.Title, waiting.Sub));
            // Someone else's file never shows my upload's state.
            Assert.Equal(DriveFiles.OpensWhileOn("Karan"), model.DriveLine(Doc(store: ChatFile.StorePc), false, "Karan", "conv:3")!.Title);
        });
    }

    // ---- Review fixes (wave 15) -----------------------------------------------------------------------------------------

    [Fact]
    public void A_card_that_cant_open_says_the_drive_reason_on_the_drawn_card()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules()));
            var stopped = Laid(FileCard.Line(model, Doc(OtherId, state: ChatFile.StateStopped, stoppedBy: "owner"), "Karan", false));
            var texts = Descendants<TextBlock>(stopped).Select(t => t.Text).ToList();
            Assert.Contains(DriveFiles.StoppedByText("Ravi Menon"), texts);
            Assert.DoesNotContain(ChatFiles.NotSharedText, texts);

            var missing = Laid(FileCard.Line(model, Doc(OtherId, store: ChatFile.StoreDrive, drive: ChatFile.DriveMissing, state: ChatFile.StateGone),
                "Karan", false));
            texts = [.. Descendants<TextBlock>(missing).Select(t => t.Text)];
            Assert.Contains(DriveFiles.NotOnDriveText, texts);
            Assert.Equal("File Invoice-Dec.pdf. " + DriveFiles.NotOnDriveText, Name(missing));

            // A file the sender stopped: the plain v1.7 words.
            var bySender = Laid(FileCard.Line(model, Doc(OtherId, state: ChatFile.StateStopped, stoppedBy: "sender"), "Karan", false));
            Assert.Contains(Descendants<TextBlock>(bySender), t => t.Text == ChatFiles.NotSharedText);
        });
        OnSta(model =>
        {
            Seed(model, Files(null)); // a 1.7 backend: v1.7's card
            var card = Laid(FileCard.Line(model, Doc(OtherId, state: ChatFile.StateStopped, stoppedBy: "owner"), "Karan", false));
            Assert.Contains(Descendants<TextBlock>(card), t => t.Text == ChatFiles.NotSharedText);
        });
    }

    [Fact]
    public void Without_drive_connected_the_task_and_sheet_notes_stay_v17()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(connected: false)), tasks: [Task5()]);
            var it = model.ItemByRemote(5)!;
            Assert.Equal(TaskFiles.Note, model.TaskFilesNote(it));
            var section = Laid(TaskFilesView.Section(it, model));
            Assert.DoesNotContain(Descendants<TextBlock>(section), t => t.Text == DriveFiles.TaskPanelNote("Kitecrest", false));
            Assert.Contains(Descendants<TextBlock>(section), t => t.Text == TaskFiles.Note);
            model.OpenNewTask();
            var sheet = Laid(TaskFilesView.SheetList(model));
            Assert.Contains(Descendants<TextBlock>(sheet), t => t.Text == TaskFiles.SheetNote);
            Assert.DoesNotContain(Descendants<TextBlock>(sheet), t => t.Text == DriveFiles.AddSheetNote);
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules()), tasks: [Task5()]);
            Assert.Equal(DriveFiles.TaskPanelNote("Kitecrest", false), model.TaskFilesNote(model.ItemByRemote(5)!));
            model.OpenNewTask();
            Assert.Contains(Descendants<TextBlock>(Laid(TaskFilesView.SheetList(model))), t => t.Text == DriveFiles.AddSheetNote);
            // An own task: private by its visibility, not by being own. One moved from 1.6 (owner_can_read) follows the rules.
            model.SetForm(model.Form with { Title = "Site visit notes" });
            Assert.True(model.SaveForm());
            var own = model.TaskItems.Single(t => t.Own && t.Task.Title == "Site visit notes");
            Assert.Equal(DriveFiles.TaskPanelNote("Kitecrest", true), model.TaskFilesNote(own));
            var moved = own with { Local = own.Local! with { Visibility = Core.Backend.DeviceTodo.OwnerCanRead } };
            Assert.Equal(DriveFiles.TaskPanelNote("Kitecrest", false), model.TaskFilesNote(moved));
        });
    }

    [Fact]
    public void Files_for_a_team_task_under_ask_each_time_wait_for_the_sheet_and_go_with_the_choice()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(mode: DriveRules.Ask)), tasks: [Task5()]);
            var it = model.ItemByRemote(5)!;
            Assert.False(model.AttachToTask(it, [Picked("a.pdf"), Picked("b.pdf")]));
            Assert.Equal(new DriveAsk("taskfile:5", null, 2), model.DriveAsking);
            Assert.Empty(model.TaskUploads(it)); // nothing is on its way yet
            Assert.True(model.ChooseStore(OutboxReply.StoreDrive));
            Assert.Null(model.DriveAsking);
            Pump(model.LastFileQueued);
            var items = new MessageOutbox(Widget).PendingFiles();
            Assert.Equal(2, items.Count);
            Assert.All(items, i => Assert.Equal(("taskfile:5", OutboxReply.StoreDrive), (i.ChatKey, i.StoreChoice)));

            // Cancel drops the picked files; a drive rule never asks.
            Assert.False(model.AttachToTask(it, [Picked("c.pdf")]));
            model.CancelDriveAsk();
            Assert.False(model.ChooseStore(OutboxReply.StorePc));
            Assert.Equal(2, new MessageOutbox(Widget).PendingFiles().Count);
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules()), tasks: [Task5()]);
            Assert.True(model.AttachToTask(model.ItemByRemote(5)!, [Picked("a.pdf")]));
            Assert.Null(model.DriveAsking);
            Pump(model.LastFileQueued);
            Assert.Single(new MessageOutbox(Widget).PendingFiles(), i => i.StoreChoice is null && i.FileName == "a.pdf"); // a drive rule: no choice sent
        });
    }

    [Fact]
    public void The_kept_on_pc_line_names_the_rule_decide_used_or_the_mode()
    {
        OnSta(model =>
        {
            // Any file over 1 GB = ask comes first: a 2 GB video the member chose to keep names no rule.
            Seed(model, Files(Rules(true, DriveRules.Drive, new DriveRule([], 1024, DriveRules.Ask), new DriveRule([ChatFile.VideoKind], 100, DriveRules.Pc))));
            var big = Doc(OtherId, "site.mp4", ChatFile.VideoKind, mine: true, store: ChatFile.StorePc) with { Size = 2048 * DriveRules.Mb };
            Assert.Null(model.DriveLine(big, true, "Vishal", "conv:3")!.Sub);
            var mid = big with { Size = 200 * DriveRules.Mb }; // only the video rule matches: it is named
            Assert.Equal(DriveFiles.RuleSub("Ravi Menon", new DriveRule([ChatFile.VideoKind], 100, DriveRules.Pc)),
                model.DriveLine(mid, true, "Vishal", "conv:3")!.Sub);
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules(true, DriveRules.Pc))); // the mode keeps everything on the PC, no rule rows
            Assert.Equal(DriveFiles.RuleSub("Ravi Menon", null),
                model.DriveLine(Doc(mine: true, store: ChatFile.StorePc), true, "Vishal", "conv:3")!.Sub);
        });
    }

    [Fact]
    public void A_failed_search_says_so_with_try_again_and_a_long_search_still_matches_its_answer()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply(DriveFiles.SearchQuery(ask.Name), ask.Folder ?? "", null, Failed: true), version: 2)
                : null);
            Assert.True(model.OpenDrivePicker("conv:3", forTask: false, "invoice"));
            Pump(model.LastDriveSearch);
            Assert.Null(model.DriveRows);
            Assert.True(model.DriveSearchFailed);
            var view = Laid(new DrivePickerView(model));
            Assert.Contains(Descendants<TextBlock>(view), t => t.Text == DriveFiles.SearchFailedText);
            Assert.DoesNotContain(Descendants<TextBlock>(view), t => t.Text == DriveFiles.SearchingText);
            var asked = _asked.Count;
            model.RetryDriveSearch();
            Pump(model.LastDriveSearch);
            Assert.Equal(asked + 1, _asked.Count);
            Assert.Equal("invoice", _asked[^1]!.Name);
            view.Detach();
        });
        OnSta(model =>
        {
            var row = new DriveSearchResult(Doc());
            Seed(model, Files(Rules()), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply(DriveFiles.SearchQuery(ask.Name), ask.Folder ?? "", [row]), version: 2) : null);
            Assert.True(model.OpenDrivePicker("conv:3", forTask: false, new string('q', 150)));
            Pump(model.LastDriveSearch);
            Assert.Single(model.DriveRows!); // the service cut it to 100: the tray compares the same way
            Assert.False(model.DriveSearchFailed);
        });
    }

    [Fact]
    public void A_task_row_shows_my_upload_with_its_bar_and_a_drive_file_with_the_drive_mark()
    {
        var uploading = Doc(mine: true, store: ChatFile.StoreDrive, drive: ChatFile.DriveUploading);
        var onDrive = Doc(OtherId, store: ChatFile.StoreDrive, drive: ChatFile.DriveReady, opens: ChatFile.OpensAnywhere);
        OnSta(model =>
        {
            Seed(model, Files(Rules(), uploads: [new DriveUploadState(FileId, DriveUploadState.Uploading, 64, 100)]),
                tasks: [Task5() with { Attachments = [uploading, onDrive] }]);
            var it = model.ItemByRemote(5)!;
            Assert.Equal(DriveFiles.UploadingText(64), model.DriveTaskMeta(uploading));
            var row = Laid(TaskFilesView.Row(it, model, uploading));
            Assert.Contains(Descendants<TextBlock>(row), t => t.Text == DriveFiles.UploadingText(64));
            Assert.Contains(Descendants<ProgressGrid>(row), g => g.Value == 64);
            var buttons = Descendants<Button>(row).Select(Name).ToList();
            Assert.Contains(DriveFiles.CancelName("Invoice-Dec.pdf"), buttons);
            Assert.DoesNotContain(buttons, b => b.StartsWith("Open ", StringComparison.Ordinal)); // it can't open while it uploads

            var drive = Laid(TaskFilesView.Row(it, model, onDrive));
            Assert.Contains(Descendants<Viewbox>(drive), v => Name(v) == DriveFiles.OnDriveBadge);
            Assert.Contains(Descendants<TextBlock>(drive), t => t.Text == "245 KB · " + DriveFiles.OpensAnywhereText);
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules(), uploads: [new DriveUploadState(FileId, DriveUploadState.Failed, 10, 100)]),
                tasks: [Task5() with { Attachments = [uploading] }]);
            var row = Laid(TaskFilesView.Row(model.ItemByRemote(5)!, model, uploading));
            Assert.Contains(Descendants<Button>(row), b => Name(b).StartsWith(DriveFiles.TryAgainText, StringComparison.Ordinal));
            // My own PC file keeps the v1.7 words; someone else's says whose PC it needs.
            Assert.Null(model.DriveTaskMeta(Doc(mine: true, store: ChatFile.StorePc) with { Id = OtherId }));
        });
    }

    [Fact]
    public void The_task_menu_shows_from_drive_turned_off_with_why_when_drive_isnt_connected()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(connected: false)), tasks: [Task5()]);
            var off = TaskFilesView.DriveEntry(model, "taskfile:5")!;
            Assert.Equal((DriveFiles.FromDrive, DriveFiles.DriveOffSub("Kitecrest"), false), (off.Label, off.Sub, off.Enabled));
            Assert.Null(TaskFilesView.DriveEntry(model, null));
        });
        OnSta(model =>
        {
            Seed(model, Files(Rules()), tasks: [Task5()]);
            Assert.Equal((DriveFiles.FromDriveSub, true), (TaskFilesView.DriveEntry(model, "taskfile:5")!.Sub, TaskFilesView.DriveEntry(model, "taskfile:5")!.Enabled));
        });
        OnSta(model =>
        {
            Seed(model, Files(null), tasks: [Task5()]);
            Assert.Null(TaskFilesView.DriveEntry(model, "taskfile:5")); // v1.7: no Drive item
        });
    }

    [Fact]
    public void From_drive_respects_the_20_files_of_a_task_and_of_the_add_sheet()
    {
        var twenty = Enumerable.Range(0, 20).Select(i => Doc(Guid.NewGuid().ToString(), $"f{i}.pdf")).ToList();
        var row = new DriveSearchResult(Doc());
        OnSta(model =>
        {
            Seed(model, Files(Rules()), tasks: [Task5() with { Attachments = twenty }]);
            Assert.True(model.OpenDrivePicker("taskfile:5", forTask: true));
            Assert.False(model.PickDrive(row));
            Assert.Equal(TaskFiles.TooManyText, model.Snack?.Text);
            Assert.Empty(new MessageOutbox(Widget).PendingFiles());

            model.OpenNewTask();
            model.SetForm(model.Form with { DriveRefs = [.. twenty.Select(f => new DriveSearchResult(f))] });
            Assert.True(model.OpenDrivePicker(TrayModel.SheetTarget, forTask: true));
            Assert.False(model.PickDrive(row));
            Assert.Equal(20, model.Form.DriveList.Count);
            Assert.False(model.AddSheetFiles([Picked("one-more.pdf")])); // PC files count the Drive ones too
        });
    }

    [Fact]
    public void The_ask_choices_and_chips_read_as_radio_buttons_and_the_bar_as_a_progress_bar()
    {
        OnSta(model =>
        {
            Seed(model, Files(Rules(mode: DriveRules.Ask)), answer: ask => ask?.Action == FileAsk.Search
                ? Files(Rules(), search: new DriveSearchReply("", "", []), version: 2) : null);
            model.Attach("conv:3", [Picked("a.pdf")]);
            Pump(model.LastAttachDescribed);
            model.SendFiles("conv:3", "");
            var sheet = Laid(DriveViews.AskSheet(model));
            var choices = Descendants<ChoiceButton>(sheet).ToList();
            Assert.Equal(2, choices.Count);
            var peers = choices.Select(c => System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(c)).ToList();
            Assert.All(peers, p => Assert.Equal(System.Windows.Automation.Peers.AutomationControlType.RadioButton, p.GetAutomationControlType()));
            var picked = peers.Select(p => ((System.Windows.Automation.Provider.ISelectionItemProvider)p.GetPattern(
                System.Windows.Automation.Peers.PatternInterface.SelectionItem)).IsSelected).ToList();
            Assert.Equal([true, false], picked); // Send to Google Drive is picked first

            var bar = DriveViews.Bar(42, DriveFiles.UploadingName("a.pdf", 42));
            var barPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(bar);
            Assert.Equal(System.Windows.Automation.Peers.AutomationControlType.ProgressBar, barPeer.GetAutomationControlType());
            var range = (System.Windows.Automation.Provider.IRangeValueProvider)barPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.RangeValue);
            Assert.Equal((42d, true), (range.Value, range.IsReadOnly));
            Assert.Equal(DriveFiles.UploadingName("a.pdf", 42), barPeer.GetName()); // the % stays in the name too

            model.CancelDriveAsk();
            model.OpenDrivePicker("conv:3", forTask: false);
            Pump(model.LastDriveSearch);
            var picker = Laid(new DrivePickerView(model));
            var chips = Descendants<ChoiceButton>(picker).ToList();
            Assert.Equal(DriveFiles.Chips(false).Count, chips.Count);
            Assert.True(chips[0].Chosen); // All
            Assert.All(chips.Skip(1), c => Assert.False(c.Chosen));
            picker.Detach();
        });
    }

    private static string Name(DependencyObject d) => System.Windows.Automation.AutomationProperties.GetName(d);

    private static T Laid<T>(T el) where T : FrameworkElement
    {
        var size = new Size(380, 900);
        el.Measure(size);
        el.Arrange(new Rect(size));
        el.UpdateLayout();
        return el;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self)
        {
            yield return self;
        }
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var deeper in Descendants<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
            {
                yield return deeper;
            }
        }
    }
}
