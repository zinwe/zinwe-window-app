using System.Windows;
using Zinwe.Agent.Core;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 · CHAT-02 (N1) and TASK-04 (N2) in the tray: the status poll while the window is seen; the one add-task sheet
/// (WinAddTodo board: New task / Make a task / Edit your task, Priority, Checklist, Details, who can see it); own tasks'
/// priority, time and details to and from the service; Make task in the chat line menus.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class V17LiveTaskTests
{
    private static readonly TimeSpan Offset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 10));
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 11, 0, 0, Offset);
    private static readonly DateOnly Today = new(2026, 12, 10);

    [Theory]
    [InlineData(false, false, 5)]
    [InlineData(false, true, 1)] // new: the window is seen, so a live event shows within a second
    [InlineData(true, false, 1)] // an update or a file moving (as before)
    [InlineData(true, true, 1)]
    public void Status_is_asked_every_second_while_the_window_is_seen(bool busy, bool visible, int seconds) =>
        Assert.Equal(seconds, TrayModel.StatusSeconds(busy, visible));

    // ---- The sheet's words (WinAddTodo board, L43) ---------------------------------------------------------------

    [Fact]
    public void The_sheet_says_new_make_or_edit_and_who_can_see_the_task()
    {
        var fresh = TrayModel.SheetWords(null, fromChat: false, privateTasks: true, sharingOn: true, "Ananya", "Ananya");
        Assert.Equal(new AddSheetWords("New task", "", "Add task", "Private. Only you see it.", "Ananya can’t see your private tasks."), fresh);
        Assert.Equal("Make a task", TrayModel.SheetWords(null, fromChat: true, true, true, "Ananya", "Ananya").Title);

        var mine = new MemberTask { Id = 1, Mine = true, ClientId = "aaaaaaaa", Visibility = DeviceTodo.Private };
        var edit = TrayModel.SheetWords(mine, false, true, true, "Ananya", "Ananya");
        Assert.Equal(("Edit your task", "Save changes", "Private. Only you see it."), (edit.Title, edit.Cta, edit.Privacy));

        var moved = mine with { Visibility = DeviceTodo.OwnerCanRead };
        var old = TrayModel.SheetWords(moved, false, true, true, "Ananya", "Ananya");
        Assert.Equal(("Ananya can see this one", "It was added before private tasks, so Ananya can still see it."), (old.Privacy, old.Foot));

        // An older backend: no lock line, the 1.6 words under the button.
        var legacy = TrayModel.SheetWords(null, false, privateTasks: false, sharingOn: true, "Ananya", "Ananya");
        Assert.Equal(("", "Ananya can see it, but doesn't need to do anything.", "Add task"), (legacy.Privacy, legacy.Foot, legacy.Cta));
        Assert.Equal(TaskBoard.FormHint(null, sharingOn: true), legacy.Hint);
    }

    [Theory]
    [InlineData("Great work. Let’s go over the Q4 plan on Monday at 11.", "Great work. Let’s go over the Q4 plan on Monday at 11.")]
    [InlineData("\n  First line  \nsecond", "First line")]
    public void Make_task_takes_the_lines_first_words_as_the_title(string text, string title) =>
        Assert.Equal(title, TrayModel.TitleFrom(text));

    [Fact]
    public void A_make_task_title_is_cut_to_200() => Assert.Equal(200, TrayModel.TitleFrom(new string('x', 300)).Length);

    // ---- Own tasks to and from the service ------------------------------------------------------------------------

    private static MemberTask Shared(string? visibility = null) => new()
    {
        Id = 2, Title = "Send the GST invoice", Mine = true, ClientId = "aaaaaaaa", UpdatedAt = Now, SyncedAt = Now, SyncedFor = 7,
        DueDate = Today.AddDays(2), DueOn = Today.AddDays(2), DueKey = DueKey.Later, SentAt = Now.AddHours(-1),
        DueAt = new DateTimeOffset(Today.AddDays(2).ToDateTime(new TimeOnly(16, 0), DateTimeKind.Local)),
        High = true, Details = "Use the new template.", Visibility = visibility, SourceKind = "admin_line", SourceId = 501,
    };

    [Fact]
    public void With_the_task_api_priority_time_details_and_the_source_go_up()
    {
        var wire = OwnTodos.ToWire(Shared(DeviceTodo.Private), tasksApi: true);
        Assert.Equal((DeviceTodo.High, "16:00", "Use the new template.", "admin_line", 501L),
            (wire.Priority, wire.DueTime, wire.Note, wire.SourceKind, wire.SourceId));

        // A task the admin can still read (moved from 1.6) keeps its details on this PC.
        Assert.Null(OwnTodos.ToWire(Shared(DeviceTodo.OwnerCanRead), tasksApi: true).Note);
        // An older backend: as 1.6, nothing of that goes up.
        var old = OwnTodos.ToWire(Shared());
        Assert.Equal((null, null, null, null), (old.Priority, old.DueTime, old.Note, old.SourceKind));
    }

    [Fact]
    public void A_server_copy_from_the_task_api_brings_priority_time_and_details()
    {
        var local = Shared() with { High = false, Details = "", DueAt = null, UpdatedAt = Now.AddMinutes(-5), SyncedAt = Now.AddMinutes(-5) };
        var remote = new DeviceTodo("aaaaaaaa", "Send the GST invoice", Today.AddDays(2), [], DeviceTodo.Open, Now.AddHours(-1), Now,
            Priority: DeviceTodo.High, DueTime: "16:30", Note: "From the web", Visibility: DeviceTodo.Private);

        var t = OwnTodos.Merge([local], [remote], 7, Now).Single();

        Assert.True(t.High);
        Assert.Equal("From the web", t.Details);
        Assert.Equal(new TimeOnly(16, 30), TimeOnly.FromDateTime(t.DueAt!.Value.LocalDateTime));
        Assert.Equal(DeviceTodo.Private, t.Visibility);
    }

    [Fact]
    public void A_priority_changed_elsewhere_at_the_same_stamp_still_shows_here()
    {
        var local = Shared() with { High = false };
        var remote = OwnTodos.ToWire(local, tasksApi: true) with { Priority = DeviceTodo.High };

        var t = OwnTodos.Merge([local], [remote], 7, Now).Single();

        Assert.True(t.High);
    }

    [Fact]
    public void An_older_backends_copy_leaves_priority_time_and_details_alone()
    {
        var local = Shared() with { UpdatedAt = Now.AddMinutes(-5), SyncedAt = Now.AddMinutes(-5) };
        var remote = new DeviceTodo("aaaaaaaa", "Renamed", Today.AddDays(2), [], DeviceTodo.Open, Now.AddHours(-1), Now);

        var t = OwnTodos.Merge([local], [remote], 7, Now).Single();

        Assert.Equal(("Renamed", true, "Use the new template."), (t.Title, t.High, t.Details));
        Assert.Equal(new TimeOnly(16, 0), TimeOnly.FromDateTime(t.DueAt!.Value.LocalDateTime)); // same day: kept
    }

    [Fact]
    public void A_moved_tasks_details_from_the_server_never_replace_the_ones_here()
    {
        var local = Shared(DeviceTodo.OwnerCanRead) with { UpdatedAt = Now.AddMinutes(-5), SyncedAt = Now.AddMinutes(-5) };
        var remote = OwnTodos.ToWire(local, tasksApi: true) with { UpdatedAt = Now, Note = "Server note", Visibility = DeviceTodo.OwnerCanRead };
        Assert.Equal("Use the new template.", OwnTodos.Merge([local], [remote], 7, Now).Single().Details);
    }

    // ---- Fix round (wave 4 review): a task whose visibility the server hasn't given is never treated as private ----

    [Fact]
    public void A_synced_task_of_unknown_visibility_keeps_its_details_here_and_the_sheet_promises_nothing()
    {
        // A 1.6 to-do right after the update (the server has it, readable by the admin) before its first full sync.
        var moved = Shared(visibility: null) with { Details = "Kept on the PC since 1.6" };
        Assert.True(moved.VisibilityUnknown);
        Assert.Null(OwnTodos.ToWire(moved, tasksApi: true).Note);
        var words = TrayModel.SheetWords(moved, false, privateTasks: true, sharingOn: true, "Ananya", "Ananya");
        Assert.Equal(("", ""), (words.Privacy, words.Foot)); // no "Private. Only you see it." until the server says so
        Assert.Equal(("Edit your task", "Save changes"), (words.Title, words.Cta));

        // A server copy without visibility (the task API didn't list it) never replaces the details here either.
        var remote = OwnTodos.ToWire(moved, tasksApi: true) with { UpdatedAt = Now.AddMinutes(1), Note = "Server note" };
        Assert.Equal("Kept on the PC since 1.6", OwnTodos.Merge([moved], [remote], 7, Now).Single().Details);

        // Once the server says private, the details are the server's and go up from then on.
        var said = remote with { UpdatedAt = Now.AddMinutes(2), Visibility = DeviceTodo.Private };
        var t = OwnTodos.Merge([moved], [said], 7, Now).Single();
        Assert.Equal((DeviceTodo.Private, "Server note"), (t.Visibility, t.Details));
        Assert.Equal("Server note", OwnTodos.ToWire(t, tasksApi: true).Note);
    }

    [Fact]
    public void A_new_task_the_server_never_had_is_private_from_the_start()
    {
        var fresh = new MemberTask { Id = 9, Title = "New", Mine = true, ClientId = "bbbbbbbb", UpdatedAt = Now, Details = "Only me" };
        Assert.False(fresh.VisibilityUnknown); // not confirmed by the server yet: it will be made private
        Assert.Equal("Only me", OwnTodos.ToWire(fresh, tasksApi: true).Note);
        Assert.Equal("Private. Only you see it.", TrayModel.SheetWords(fresh, false, true, true, "Ananya", "Ananya").Privacy);
    }

    [Theory]
    [InlineData("high")]
    [InlineData("details")]
    [InlineData("time")]
    public void Priority_details_or_time_alone_are_a_change(string what)
    {
        var old = Shared();
        var edited = what switch
        {
            "high" => old with { High = false },
            "details" => old with { Details = "Other" },
            _ => old with { DueAt = old.DueAt!.Value.AddHours(1) },
        };
        Assert.True(OwnTodos.Changed(old, edited));
    }

    // ---- The sheet and Make task in the app --------------------------------------------------------------------

    private static void OnSta(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                body();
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

    private static TeamLine Line(long id, string body = "Can you send the Q4 numbers by Friday?") =>
        new(new TeamMessage(id, "member", 6, "Emily Carter", body, At: Now), false, false, "Emily", "EC");

    [Fact]
    public void Make_task_sits_after_reply_in_the_team_line_menu_and_opens_the_sheet_with_the_line()
    {
        OnSta(() =>
        {
            var store = new NotificationStore();
            using var watcher = new NotificationWatcher(store, TimeSpan.FromMinutes(5));
            using var model = new TrayModel(store, watcher, () => Task.FromResult<string?>(null));
            using var tasks = new TestTaskFolder(); // not the Debug build's sample board (no Make task there)
            model.UseForPreview(new AgentStatus(AgentState.Connected, "1.7.0", "PC", 1, Now, null, OwnerName: "Ananya Rao", ChatVersion: 1), null, null,
                local: tasks.Source);

            var menu = TeamThreadView.LineMenu(model, Line(96));
            Assert.Equal(["Copy", "Reply", "Make task", "Report this message"], menu.Select(e => e.Label));
            Assert.DoesNotContain(TeamThreadView.LineMenu(model, Line(97, body: " ")), e => e.Label == "Make task");

            menu.Single(e => e.Label == "Make task").Run();
            Assert.Equal(Sheet.NewTask, model.Sheet);
            Assert.Equal("Can you send the Q4 numbers by Friday?", model.Form.Title);
            Assert.Equal((MakeTaskSource.ChatLine, 96L), (model.Form.Source!.Kind, model.Form.Source.Id));
            Assert.StartsWith("From your chat with Emily · ", model.Form.Source.Line, StringComparison.Ordinal);
            Assert.Equal("Make a task", model.FormWords.Title);

            // Admin chat: Copy · Reply · Make task in the app's look; a line still sending keeps Copy only.
            var row = new ThreadRow { Key = "501", Kind = ThreadKind.Text, Text = "Please check the GST invoice", At = Now };
            var adminMenu = ChatView.AdminLineMenu(model, row);
            Assert.NotNull(adminMenu);
            var bubble = BubbleText.Build("Please check the GST invoice", [], 13.5, adminMenu);
            Assert.Equal(["Copy", "Reply", "Make task"], bubble.MenuEntries().Select(e => e.Label));
            Assert.NotNull(bubble.EnsureMenu().Style); // Z.Menu, as the admin chat's menu always was
            Assert.Null(ChatView.AdminLineMenu(model, row with { Key = "pending:x", Pending = true }));

            bubble.MenuEntries()[2].Run();
            Assert.Equal((MakeTaskSource.AdminLine, 501L), (model.Form.Source!.Kind, model.Form.Source.Id));
            Assert.StartsWith("From your chat with Ananya · ", model.Form.Source.Line, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void The_sheet_shows_priority_checklist_details_and_the_lines_source()
    {
        OnSta(() =>
        {
            var store = new NotificationStore();
            using var watcher = new NotificationWatcher(store, TimeSpan.FromMinutes(5));
            using var model = new TrayModel(store, watcher, () => Task.FromResult<string?>(null));
            using var tasks = new TestTaskFolder();
            model.UseForPreview(new AgentStatus(AgentState.Connected, "1.7.0", "PC", 1, Now, null, OwnerName: "Ananya Rao", ChatVersion: 1), null, null,
                local: tasks.Source);
            model.OpenMakeTask(new MakeTaskSource(MakeTaskSource.AdminLine, 501, "From your chat with Ananya · 1:20 PM", "Q4 hiring plan on Monday"));
            var view = new SheetView { Model = model };
            view.Render();

            Assert.Equal(Visibility.Visible, view.NtSrc.Visibility);
            Assert.Equal("From your chat with Ananya · 1:20 PM", view.NtSrcLine.Text);
            Assert.Equal(["Normal", "High"], view.NtPriority.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().Select(c => c.Content as string));
            Assert.Equal("Add task", view.NtCta.Content);
            Assert.Equal("Make a task", view.Title.Text);
            Assert.Equal(Visibility.Visible, view.NtDetails.Visibility);

            // High, and details: kept on the form the save reads.
            view.NtPriority.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().Last().IsChecked = true;
            Assert.True(model.Form.High);
            view.NtDetails.Text = "Bring the shortlist";
            Assert.Equal("Bring the shortlist", model.Form.Details);
            Assert.Equal((MakeTaskSource.AdminLine, 501L), (model.Form.Source!.Kind, model.Form.Source.Id));
        });
    }
}

/// <summary>
/// The member's own tasks from a throwaway folder (never this PC's tasks.json, never the Debug build's sample board), so a
/// test sees the same menus in Debug and Release.
/// </summary>
internal sealed class TestTaskFolder : IDisposable
{
    private readonly string _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "zinwe-tray-tasks-" + Guid.NewGuid().ToString("N"));

    public TestTaskFolder() => Source = new LocalTaskSource(samples: false, directory: _dir);

    public LocalTaskSource Source { get; }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_dir))
            {
                System.IO.Directory.Delete(_dir, recursive: true);
            }
        }
        catch (System.IO.IOException)
        {
            // best effort
        }
    }
}
