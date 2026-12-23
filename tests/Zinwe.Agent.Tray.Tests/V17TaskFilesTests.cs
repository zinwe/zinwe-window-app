using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 · TASK-07 / WA-03 on the tray: files on a task's card (the paperclip) and details (Files · n, Add a file, ✕ on the
/// member's own), attaching from this PC (no video or audio, 20 a task, the plan's size), the outbox items the service puts
/// on the task (<c>taskfile:</c> / <c>todofile:</c>, a detach), the add-task sheet's Files (optional), drag and drop, and
/// older services and backends (no Files at all). Everything runs in a temp folder.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class V17TaskFilesTests : IDisposable
{
    private const long Me = 7;
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v17f-" + Guid.NewGuid().ToString("N"));

    public V17TaskFilesTests()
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

    private static ChatFilesReply On(long max = 2L * 1024 * 1024 * 1024) =>
        new(true, new ChatFilesInfo(true, max, 30, true), [], [], 1, []);

    private static ChatFile Doc(int i, bool mine = false, bool available = true) =>
        new($"{i:00000000}-1d4b-4c55-9a77-0b1f3c2d4e5f", $"brief-{i}.pdf", 120_000, "application/pdf", ChatFile.DocumentKind,
            SenderName: mine ? "Vishal Shakya" : "Priya Nair", SenderFirst: mine ? "Vishal" : "Priya", Mine: mine, Available: available,
            State: "ok", CreatedAt: Now);

    private static DeviceTask Task5(IReadOnlyList<ChatFile>? files, string status = "progress") =>
        new(5, "Share the report", Status: status, CreatedAt: Now.AddDays(-1), Attachments: files);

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

    private void Seed(TrayModel model, IReadOnlyList<DeviceTask>? tasks = null, AgentStatus? status = null, ChatFilesReply? files = null,
        string tasksApi = TaskBackend.On)
    {
        model.UseForPreview(status ?? Status(), new TasksReply(true, TaskBackend.On, tasks ?? [], Now, 1),
            new ChatReply(true, TaskBackend.On, [], [], null, Now, 1),
            new TodosReply(true, TaskBackend.On, [], Me, Now, 1, tasksApi), new TraySettings(), inApp: true, local: new LocalTaskSource(false, _dir));
        model.UseFilesForTests(Widget, _ => Task.FromResult<ChatFilesReply?>(null), files ?? On(), new NoMedia(),
            Path.Combine(_dir, "programdata-shared"));
    }

    private string Picked(string name, long size)
    {
        var folder = Path.Combine(_dir, "picked");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using (var f = File.Create(path))
        {
            f.SetLength(size);
        }
        return path;
    }

    private static void Pump(Task? task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = (task ?? Task.CompletedTask).ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ---- Showing ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_tasks_files_show_on_its_details_and_as_a_paperclip_count_on_its_card()
    {
        OnSta(model =>
        {
            Seed(model, [Task5([Doc(1), Doc(2, mine: true)])]);
            var it = model.ItemByRemote(5)!;
            Assert.True(model.TaskFilesShown(it));
            Assert.True(model.CanAddTaskFiles(it));
            Assert.Equal("taskfile:5", TrayModel.TaskFileKey(it));
            Assert.Equal(2, model.TaskFileCount(it));

            var section = TaskFilesView.Section(it, model);
            Layout(section);
            Assert.Equal("Files · 2", Name(section));
            var texts = Texts(section).Select(t => t.Text).ToList();
            Assert.Contains("brief-1.pdf", texts);
            Assert.Contains("brief-2.pdf", texts);
            Assert.Contains(TaskFiles.AddText, texts);
            Assert.Contains(TaskFiles.Note, texts);
            // ✕ only on the member's own file.
            Assert.Contains(Descendants<Button>(section), b => Name(b).EndsWith("brief-2.pdf", StringComparison.Ordinal) && Name(b).StartsWith(TaskFiles.RemoveText, StringComparison.Ordinal));
            Assert.DoesNotContain(Descendants<Button>(section), b => Name(b).EndsWith("brief-1.pdf", StringComparison.Ordinal) && Name(b).StartsWith(TaskFiles.RemoveText, StringComparison.Ordinal));

            var clip = TaskFilesView.Clip(model.TaskFileCount(it))!;
            Assert.Equal("2 files", Name(clip));
            Assert.Equal("1 file", Name(TaskFilesView.Clip(1)!));
            Assert.Null(TaskFilesView.Clip(0));
        });
    }

    [Fact]
    public void Older_backends_and_services_show_no_files_and_a_finished_task_still_takes_files()
    {
        OnSta(model =>
        {
            Seed(model, [Task5(null)]); // a 1.6 backend: no attachments key
            var it = model.ItemByRemote(5)!;
            Assert.False(model.TaskFilesShown(it));
            Assert.Equal(0, model.TaskFileCount(it));
            Assert.False(model.AttachToTask(it, [Picked("a.pdf", 10)]));
        });
        OnSta(model =>
        {
            Seed(model, [Task5([Doc(1)])], status: Status(filesVersion: null)); // a 1.6 service
            var it = model.ItemByRemote(5)!;
            Assert.False(model.TaskFilesShown(it));
            Assert.Equal(0, model.TaskFileCount(it));
        });
        OnSta(model =>
        {
            Seed(model, [Task5([Doc(1)], status: "approved")]);
            var it = model.ItemByRemote(5)!;
            Assert.True(model.TaskFilesShown(it));
            Assert.True(model.CanAddTaskFiles(it)); // L80(1): files may be added to a done task
            var texts = Texts(Laid(TaskFilesView.Section(it, model))).Select(t => t.Text).ToList();
            Assert.Contains(TaskFiles.AddText, texts);
        });
    }

    // ---- Adding and removing --------------------------------------------------------------------------------------------

    [Fact]
    public void Files_added_to_a_task_go_to_the_outbox_for_it_and_video_audio_or_empty_files_are_refused()
    {
        OnSta(model =>
        {
            Seed(model, [Task5([Doc(1)])]);
            var it = model.ItemByRemote(5)!;
            var pdf = Picked("site plan.pdf", 2000);
            Assert.True(model.AttachToTask(it, [pdf, Picked("walkthrough.mp4", 5000), Picked("memo.m4a", 100), Picked("blank.txt", 0)]));
            Assert.Contains(TaskFiles.NotAllowedText, model.Snack?.Text);
            Assert.Contains(ChatFiles.EmptyText, model.Snack?.Text);
            Assert.Single(model.TaskUploads(it)); // "Adding…" at once
            Pump(model.LastFileQueued);

            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal(("taskfile:5", "site plan.pdf", "application/pdf", 2000L, null), (item.ChatKey, item.FileName, item.Mime, item.FileSize, item.Action));
            Assert.Equal(pdf, item.FilePath); // the file stays where the member keeps it
            Assert.Equal(2, model.TaskFileCount(it));
            Assert.Contains("Files · 2", Name(TaskFilesView.Section(it, model)));
        });
    }

    [Fact]
    public void A_task_holds_twenty_files_and_the_plans_size_limit_holds_too()
    {
        OnSta(model =>
        {
            Seed(model, [Task5([.. Enumerable.Range(1, 19).Select(i => Doc(i))])], files: On(max: 1024 * 1024));
            var it = model.ItemByRemote(5)!;
            Assert.True(model.AttachToTask(it, [Picked("a.pdf", 10), Picked("b.pdf", 10)]));
            Assert.Equal(TaskFiles.TooManyText, model.Snack?.Text);
            Pump(model.LastFileQueued);
            Assert.Equal(["a.pdf"], new MessageOutbox(Widget).PendingFiles().Select(i => i.FileName));
            Assert.Equal(20, model.TaskFileCount(it));
            Assert.False(model.AttachToTask(it, [Picked("c.pdf", 10)]));

            var small = model.ItemByRemote(5)! with { Task = Task5([]) };
            Assert.False(model.AttachToTask(small, [Picked("big.pdf", 1024 * 1024 + 1)]));
            Assert.Equal(ChatFiles.TooBigText(1024 * 1024), model.Snack?.Text);
        });
    }

    [Fact]
    public void Removing_an_own_file_queues_a_detach_and_hides_it_and_someone_elses_cant_be_removed()
    {
        OnSta(model =>
        {
            var mine = Doc(2, mine: true);
            Seed(model, [Task5([Doc(1), mine])]);
            var it = model.ItemByRemote(5)!;
            model.RemoveTaskFile(it, Doc(1));
            Assert.Empty(new MessageOutbox(Widget).PendingFiles());

            model.RemoveTaskFile(it, mine);
            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal(("taskfile:5", TaskFiles.Detach, mine.Id), (item.ChatKey, item.Action, item.FileId));
            Assert.Equal("Removed: brief-2.pdf", model.Snack?.Text);
            Assert.Equal([Doc(1).Id], model.TaskFilesOf(it).Select(f => f.Id));
            Assert.Empty(model.TaskUploads(it)); // a detach is not an upload
            Assert.Equal(1, model.TaskFileCount(it));
        });
    }

    [Fact]
    public void Someone_elses_file_line_says_it_opens_while_their_pc_is_on()
    {
        Assert.Equal(TaskFiles.OpensWhileText("Priya"), TaskFiles.StateLine(Doc(1, available: false), Now));
        Assert.Null(TaskFiles.StateLine(Doc(1), Now));
        Assert.Null(TaskFiles.StateLine(Doc(1, mine: true, available: false), Now));
        Assert.Equal(ChatFiles.NotSharedText, TaskFiles.StateLine(Doc(1) with { State = ChatFile.StateStopped }, Now));
        Assert.Contains("*.jpg", TaskFiles.PickerFilter(photos: true), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*.mp4", TaskFiles.PickerFilter(photos: true), StringComparison.OrdinalIgnoreCase);
    }

    // ---- The add-task sheet -------------------------------------------------------------------------------------------

    [Fact]
    public void Files_picked_on_the_add_task_sheet_wait_for_the_new_task_under_its_client_id()
    {
        OnSta(model =>
        {
            Seed(model);
            Assert.True(model.SheetFilesOn);
            model.OpenNewTask();
            Assert.Empty(model.Form.FileList);
            var a = Picked("notes.docx", 300);
            Assert.True(model.AddSheetFiles([a, Picked("clip.mov", 300)]));
            Assert.Equal(TaskFiles.NotAllowedText, model.Snack?.Text);
            Assert.False(model.AddSheetFiles([a])); // already on the list
            Assert.Equal([a], model.Form.FileList);

            var b = Picked("photo.png", 100);
            model.AddSheetFiles([b]);
            model.RemoveSheetFile(b);
            Assert.Equal([a], model.Form.FileList);

            var list = Laid(TaskFilesView.SheetList(model));
            Assert.Contains("notes.docx", Texts(list).Select(t => t.Text));

            model.SetForm(model.Form with { Title = "Site visit notes" });
            Assert.True(model.SaveForm());
            Pump(model.LastFileQueued);
            var saved = model.TaskList.Single(t => t.Title == "Site visit notes");
            Assert.NotNull(saved.ClientId);
            var item = Assert.Single(new MessageOutbox(Widget).PendingFiles());
            Assert.Equal((TaskFiles.TodoKey(saved.ClientId!), "notes.docx", a), (item.ChatKey, item.FileName, item.FilePath));
        });
    }

    [Fact]
    public void The_sheet_offers_no_files_without_the_task_api()
    {
        OnSta(model =>
        {
            Seed(model, tasksApi: TaskBackend.Off);
            Assert.False(model.SheetFilesOn);
            model.OpenNewTask();
            Assert.False(model.AddSheetFiles([Picked("a.pdf", 10)]));
            Assert.Empty(model.Form.FileList);
        });
    }

    // ---- Drag and drop / paste ------------------------------------------------------------------------------------------

    [Fact]
    public void A_drag_from_explorer_gives_its_files_and_text_or_folders_give_none()
    {
        OnSta(_ =>
        {
            var a = Picked("a.pdf", 10);
            var folder = Path.Combine(_dir, "picked");
            var drop = new DataObject(DataFormats.FileDrop, new[] { a, folder, Path.Combine(_dir, "missing.pdf") });
            Assert.Equal([a], DropPaste.DroppedFiles(drop));
            Assert.Null(DropPaste.DroppedFiles(new DataObject(DataFormats.FileDrop, new[] { folder })));
            Assert.Null(DropPaste.DroppedFiles(new DataObject(DataFormats.UnicodeText, "hello")));
            Assert.Null(DropPaste.DroppedFiles(null));

            Assert.Equal("Drop files to send to Ananya", DropPaste.ChatDropTitle(" Ananya "));
            Assert.Equal("Drop files to send", DropPaste.ChatDropTitle(null));
            var zone = Laid(DropPaste.Zone(TaskFiles.DropTitle, TaskFiles.DropNote));
            Assert.False(zone.IsHitTestVisible); // the drop lands on the panel under it
            Assert.Equal(TaskFiles.DropTitle, Name(zone));
        });
    }

    [Fact]
    public void A_pasted_picture_is_saved_as_a_png_in_the_members_own_folder()
    {
        OnSta(_ =>
        {
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(40, 30, 96, 96, PixelFormats.Pbgra32);
            bitmap.Freeze();
            var folder = Path.Combine(_dir, "pasted");
            var path = DropPaste.SavePicture(bitmap, folder);
            Assert.NotNull(path);
            Assert.Equal(folder, Path.GetDirectoryName(path));
            Assert.Matches(@"^Pasted picture \d{4}-\d{2}-\d{2} \d{2}\.\d{2}\.\d{2}.*\.png$", Path.GetFileName(path));
            var bytes = File.ReadAllBytes(path!);
            Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], bytes[..4]);
        });
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private static T Laid<T>(T el) where T : FrameworkElement
    {
        Layout(el);
        return el;
    }

    private static void Layout(FrameworkElement el)
    {
        var size = new Size(380, 900);
        el.Measure(size);
        el.Arrange(new Rect(size));
        el.UpdateLayout();
    }

    private static string Name(DependencyObject d) => System.Windows.Automation.AutomationProperties.GetName(d);

    private static IEnumerable<TextBlock> Texts(DependencyObject root) => Descendants<TextBlock>(root);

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
}
