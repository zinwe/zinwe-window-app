using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.6 TASK-03 (decision D1) · Undo replaces "done is final": "Done · Undo" for 3 s, "Undo m:ss" on the task for 5
/// minutes, then it locks. The windows (fake clocks), the overlay of a queued undo, and the model end to end with a
/// temp outbox: a done still queued is taken back with nothing sent, a sent one queues "undo" with the server's
/// activity id, a refused one says what the server said, once.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class TaskUndoTests : IDisposable
{
    private const long Me = 7;
    private static readonly DateTimeOffset Wall0 = new(2026, 12, 4, 15, 0, 0, TimeSpan.FromHours(5.5));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-undo-" + Guid.NewGuid().ToString("N"));

    private TimeSpan _mono = TimeSpan.FromHours(1);
    private DateTimeOffset _wall = Wall0;

    public TaskUndoTests()
    {
        Directory.CreateDirectory(_dir);
        ChatPrefs.PathOverride = Path.Combine(_dir, "chat-prefs.json");
    }

    public void Dispose()
    {
        ChatPrefs.PathOverride = null;
        OwnerTasks.MeId = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private UndoWindows Windows() => new(() => _mono, () => _wall);

    private static DeviceTask Task(long id, string status = "review", long? rev = 3, DeviceTaskUndo? undo = null,
        IReadOnlyList<DeviceTaskActivity>? activity = null) => new(id, "Send the deck " + id, Status: status,
        People: [new(Me, "Priya Nair", status == "review" ? "done" : "progress")], Me: new(MemberId: Me),
        CreatedAt: Wall0.AddDays(-1), Rev: rev, MyUndo: undo, Activity: activity ?? []);

    // A team task: this member and Emily. `mine` = this member's state, the task's status as the server has it.
    private static DeviceTask Team(long id, string status = "progress", string mine = "progress", DeviceTaskUndo? undo = null) =>
        Task(id, status, undo: undo) with { People = [new(Me, "Priya Nair", mine), new(8, "Emily Carter", "progress")] };

    // ---- The windows ------------------------------------------------------------------------------------------

    [Fact]
    public void The_label_and_what_narrator_reads()
    {
        Assert.Equal("Undo 4:12", UndoWindows.Label(252));
        Assert.Equal("Undo 0:05", UndoWindows.Label(5));
        Assert.Equal("Undo 5:00", UndoWindows.Label(300));
        Assert.Equal("Undo, 4 minutes 12 seconds left", UndoWindows.Aria(252));
        Assert.Equal("Undo, 1 minute left", UndoWindows.Aria(60));
        Assert.Equal("Undo, 1 second left", UndoWindows.Aria(1));
        Assert.Equal("This task is locked. Ask Ananya to reopen it.", UndoWindows.Locked("Ananya", own: false));
        Assert.Contains("ask Ananya to reopen it", UndoWindows.Hint("Ananya", own: false));
        Assert.Contains("stays done", UndoWindows.Hint("Ananya", own: true));
    }

    [Fact]
    public void A_done_on_this_pc_may_be_undone_at_4_59_and_not_at_5_01()
    {
        var w = Windows();
        var t = Task(41);
        w.Done(41, "q1", Task(41, "progress"));
        Assert.Equal(300, w.LeftOwner(t, doneOnServer: false));

        _mono += TimeSpan.FromSeconds(4 * 60 + 59);
        Assert.Equal(1, w.LeftOwner(t, doneOnServer: false));

        _mono += TimeSpan.FromSeconds(2);
        Assert.Equal(0, w.LeftOwner(t, doneOnServer: false));
    }

    [Fact]
    public void A_wrong_wall_clock_never_changes_the_window_the_monotonic_one_does()
    {
        var w = Windows();
        w.Done(41, "q1", null);
        _wall = _wall.AddHours(-3); // the PC's clock set back
        Assert.Equal(300, w.LeftOwner(Task(41), doneOnServer: false));
    }

    [Fact]
    public void On_the_server_its_seconds_left_count_down_from_when_the_list_was_fetched()
    {
        var w = Windows();
        var t = Task(41, undo: new(77, "done", Wall0.AddMinutes(4), 200));
        w.Snapshot(_wall.AddSeconds(-10)); // fetched 10 s ago
        Assert.Equal(190, w.LeftOwner(t, doneOnServer: true));

        _mono += TimeSpan.FromSeconds(30);
        Assert.Equal(160, w.LeftOwner(t, doneOnServer: true));

        // Done on this PC 20 s ago too (local 280 - 30): the shorter one.
        w.Done(41, null, null);
        _mono += TimeSpan.FromSeconds(290);
        Assert.Equal(0, w.LeftOwner(t, doneOnServer: true));
    }

    [Fact]
    public void No_undo_on_an_old_backend_off_review_or_when_the_server_says_nothing_to_undo()
    {
        var w = Windows();
        w.Done(41, "q1", null);
        Assert.Equal(0, w.LeftOwner(Task(41, rev: null), doneOnServer: false)); // a backend without undo
        Assert.Equal(0, w.LeftOwner(Task(41, "approved"), doneOnServer: false)); // the owner gave the OK
        Assert.Equal(0, w.LeftOwner(Task(41), doneOnServer: true)); // the server has no my_undo
        Assert.Equal(0, w.LeftOwner(Task(41, undo: new(77, "started", null, 200)), doneOnServer: true)); // not a done
    }

    [Fact]
    public void A_part_finished_then_settled_by_a_teammate_shows_no_undo_the_server_would_refuse()
    {
        // The member finished their part ("finished", the task stayed in progress), then a teammate's done moved it to
        // review. The server keeps "status" in the finished row's snapshot, so that undo is always 409 undo_conflict.
        var w = Windows();
        w.Snapshot(_wall);
        Assert.Equal(0, w.LeftOwner(Task(41, undo: new(77, "finished", null, 200)), doneOnServer: true));
        // The member's own done (the move to review) still may be undone.
        Assert.Equal(200, w.LeftOwner(Task(41, undo: new(78, "done", null, 200)), doneOnServer: true));
    }

    [Fact]
    public void A_part_finished_while_the_team_still_works_may_be_undone_for_5_minutes_L29()
    {
        // DECISIONS L29: the member finished only their part ("finished"), the task is not in review yet: "Undo m:ss".
        var w = Windows();
        w.Snapshot(_wall);
        Assert.Equal(200, w.LeftOwner(Team(41, mine: "done", undo: new(77, "finished", null, 200)), doneOnServer: true));
        Assert.Equal(200, w.LeftOwner(Team(41, "help", mine: "done", undo: new(77, "finished", null, 200)), doneOnServer: true));
        // Not once the owner closed it, and never a "done" while the task is still at work.
        Assert.Equal(0, w.LeftOwner(Team(41, "approved", mine: "done", undo: new(77, "finished", null, 200)), doneOnServer: true));
        Assert.Equal(0, w.LeftOwner(Team(41, "cancelled", mine: "done", undo: new(77, "finished", null, 200)), doneOnServer: true));
        Assert.Equal(0, w.LeftOwner(Team(41, mine: "done", undo: new(77, "done", null, 200)), doneOnServer: true));

        // Finished here, not on the server yet: the PC's own window, 5 minutes on the monotonic clock.
        w.Done(42, "q1", Team(42), part: true);
        Assert.Equal(300, w.LeftOwner(Team(42, mine: "done"), doneOnServer: false));
        _mono += TimeSpan.FromSeconds(4 * 60 + 59);
        Assert.Equal(1, w.LeftOwner(Team(42, mine: "done"), doneOnServer: false));
        _mono += TimeSpan.FromSeconds(2);
        Assert.Equal(0, w.LeftOwner(Team(42, mine: "done"), doneOnServer: false));
    }

    [Fact]
    public void A_part_finished_here_then_settled_by_a_teammate_has_no_local_undo_either()
    {
        var w = Windows();
        w.Done(41, "q1", Team(41), part: true);
        // Emily's done moved it to review before this PC's finish reached the server: the server would refuse it.
        Assert.Equal(0, w.LeftOwner(Team(41, "review", mine: "done"), doneOnServer: false));
        // A whole-task done made here never shows while the task is still at work.
        w.Done(43, "q2", Team(43));
        Assert.Equal(0, w.LeftOwner(Team(43, mine: "done"), doneOnServer: false));
        Assert.True(UndoWindows.Fits("progress", part: true));
        Assert.True(UndoWindows.Fits("sent", part: true));
        Assert.False(UndoWindows.Fits("review", part: true));
        Assert.True(UndoWindows.Fits("review", part: false));
        Assert.False(UndoWindows.Fits("progress", part: false));
    }

    [Fact]
    public void An_own_to_do_counts_from_its_done_time()
    {
        var w = Windows();
        var done = new MemberTask { Id = 1, Title = "Mine", Mine = true, Status = MemberTaskStatus.Done, DoneAt = _wall.AddSeconds(-(4 * 60 + 59)) };
        Assert.Equal(1, w.LeftOwn(done));
        Assert.Equal(0, w.LeftOwn(done with { DoneAt = _wall.AddSeconds(-301) }));
        Assert.Equal(0, w.LeftOwn(done with { Status = MemberTaskStatus.Progress }));
        Assert.Equal(0, w.LeftOwn(done with { Status = MemberTaskStatus.Cancelled }));
    }

    // ---- The overlay ------------------------------------------------------------------------------------------

    private static OutboxReply Undo(long taskId, DateTimeOffset at) =>
        new(Guid.NewGuid().ToString("N"), "", at, OutboxReply.TaskActionKind, TaskId: taskId, Action: TaskActions.Undo, UndoOf: 77);

    [Fact]
    public void A_queued_undo_shows_the_task_exactly_as_before_the_done()
    {
        OwnerTasks.MeId = Me;
        var before = Task(41, "progress") with { Steps = [new(1, "Draft", true), new(2, "Send", false)] };
        var undo = Undo(41, Wall0);
        var after = Assert.Single(OwnerTasks.Overlay([Task(41, undo: new(77, "finished", null, 200))], [undo],
            new Dictionary<string, DeviceTask> { [undo.Id] = before }));

        Assert.Equal("progress", after.Status);
        Assert.Equal([false], after.Steps!.Skip(1).Select(s => s.Done));
        Assert.Equal("progress", Assert.Single(after.People!).State);
        Assert.Null(after.MyUndo);
        Assert.Equal("undone", after.Activity!.Last().Action);
    }

    [Fact]
    public void Without_the_before_copy_an_undo_puts_the_task_back_to_work()
    {
        OwnerTasks.MeId = Me;
        var after = OwnerTasks.Apply(Task(41), Undo(41, Wall0));
        Assert.Equal("progress", after.Status);
        Assert.Equal("progress", Assert.Single(after.People!).State);
        Assert.Equal(TaskBucket.Needs, TeamTaskEngine.Bucket(after, new TaskContext(Me, "Ananya", "Ananya", Wall0)));
    }

    [Fact]
    public void Without_the_before_copy_an_undone_part_opens_the_members_part_again()
    {
        OwnerTasks.MeId = Me;
        var after = OwnerTasks.Apply(Team(41, mine: "done"), Undo(41, Wall0));
        Assert.Equal("progress", after.Status);
        Assert.Equal(["progress", "progress"], after.People!.Select(p => p.State));
    }

    [Fact]
    public void An_undo_is_on_the_server_once_its_undone_line_is_there()
    {
        OwnerTasks.MeId = Me;
        var undo = Undo(41, Wall0);
        Assert.False(OwnerTasks.Reflected(Task(41), undo));
        var undone = Task(41, "progress", activity: [new(Wall0.AddSeconds(2), "member", "undone", "finished", Me)]);
        Assert.True(OwnerTasks.ServerHas(undone, undo));
        Assert.True(OwnerTasks.Reflected(undone, undo));
        // The owner acted since (approved): their move is the truth.
        Assert.True(OwnerTasks.Reflected(Task(41, "approved", activity: [new(Wall0.AddSeconds(5), "owner", "approved")]), undo));
    }

    [Fact]
    public void The_history_reads_an_undo_in_plain_words()
    {
        OwnerTasks.MeId = Me;
        Assert.Equal("You undid Done", OwnerTasks.Describe(new(Wall0, "member", "undone", "finished", Me), "Ananya"));
        Assert.Equal("Ananya undid the OK", OwnerTasks.Describe(new(Wall0, "owner", "undone", "approved"), "Ananya"));
        Assert.Equal("Ananya undid the reopen", OwnerTasks.Describe(new(Wall0, "owner", "undone", "reopened"), "Ananya"));
    }

    // ---- The model, end to end (a temp outbox, fake clocks) -----------------------------------------------------

    private static AgentStatus Status() => new(AgentState.Connected, "1.6.0", "PC", 1, Wall0, null,
        Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Skytechno", OwnerName: "Ananya Rao",
        TasksVersion: 1, TodosVersion: 1, ChatVersion: 1);

    private void Seed(TrayModel model, params DeviceTask[] tasks) =>
        model.UseForPreview(Status(), new TasksReply(true, TaskBackend.On, tasks, _wall, 1), new ChatReply(true, TaskBackend.On, [], [], null, _wall, 1),
            new TodosReply(true, TaskBackend.On, [], Me, _wall, 1), new TraySettings(), inApp: true, local: new LocalTaskSource(false, _dir));

    private void OnSta(Action<TrayModel> body)
    {
        Exception? error = null;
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
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                var notes = new NotificationStore(Path.Combine(_dir, "notifications.json"));
                using var watcher = new NotificationWatcher(notes, TimeSpan.FromMinutes(5));
                using var model = new TrayModel(notes, watcher, () => System.Threading.Tasks.Task.FromResult<string?>(null));
                model.UseOutboxForTests(Path.Combine(_dir, "outbox"));
                model.UseUndoClockForTests(() => _mono, () => _wall);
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

    private MessageOutbox Outbox() => new(Path.Combine(_dir, "outbox"));

    private const int Key = -41;

    [Fact]
    public void Done_shows_done_undo_and_an_undo_before_it_is_sent_takes_it_back_with_nothing_sent()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress"));
            model.RunTaskAct(model.Item(Key)!, "finish");

            var snack = model.Snack!;
            Assert.Equal("Done", snack.Text);
            Assert.True(snack.Dot);
            Assert.Equal(TimeSpan.FromSeconds(3), snack.Ttl);
            Assert.Equal("Undo", Assert.Single(snack.Actions).Label);
            Assert.Equal("review", model.Item(Key)!.Task.Status);
            Assert.Equal(300, model.UndoLeft(Key));
            Assert.Single(Outbox().PendingTaskActions());

            _mono += TimeSpan.FromSeconds(48);
            Assert.Equal(252, model.UndoLeft(Key));
            snack.Actions[0].Run(); // "Undo" on the snack

            Assert.Empty(Outbox().PendingTaskActions()); // never left this PC
            Assert.Equal("progress", model.Item(Key)!.Task.Status);
            Assert.Equal(0, model.UndoLeft(Key));
            Assert.Null(model.Snack);
        });
    }

    [Fact]
    public void A_done_already_sent_queues_undo_with_the_servers_activity_id()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress"));
            model.RunTaskAct(model.Item(Key)!, "finish");
            var sent = Assert.Single(Outbox().PendingTaskActions());
            Assert.True(Outbox().TryRemove(sent.Id)); // the service posted it
            Seed(model, Task(41, undo: new(77, "done", null, 290)));

            model.UndoDone(Key);

            var undo = Assert.Single(Outbox().PendingTaskActions());
            Assert.Equal((TaskActions.Undo, 41L, 77L), (undo.Action, undo.TaskId!.Value, undo.UndoOf!.Value));
            Assert.Equal("progress", model.Item(Key)!.Task.Status); // shown as before the done, at once
        });
    }

    [Fact]
    public void A_done_taken_back_that_the_service_had_already_posted_is_undone_on_its_own()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress"));
            model.RunTaskAct(model.Item(Key)!, "finish");
            // The service reads the pending done; the member presses Undo; the file is taken back, nothing seems sent.
            model.UndoDone(Key);
            Assert.Empty(Outbox().PendingTaskActions());

            // ...but the service had read it already and posted it: the next list has the done, undoable.
            Seed(model, Task(41, undo: new(77, "done", null, 280)));

            var undo = Assert.Single(Outbox().PendingTaskActions());
            Assert.Equal((TaskActions.Undo, 41L, 77L), (undo.Action, undo.TaskId!.Value, undo.UndoOf!.Value));
            Assert.Equal("progress", model.Item(Key)!.Task.Status); // never flips back to "waiting for the OK"

            // Once: the next list (the undo still on its way) queues nothing more.
            Seed(model, Task(41, undo: new(77, "done", null, 270)));
            Assert.Single(Outbox().PendingTaskActions());
        });
    }

    [Fact]
    public void A_take_back_never_undoes_a_later_done_or_one_past_the_window()
    {
        OnSta(model =>
        {
            // The member finishes again after the take-back: that done is a real one.
            Seed(model, Task(41, "progress"));
            model.RunTaskAct(model.Item(Key)!, "finish");
            model.UndoDone(Key);
            model.RunTaskAct(model.Item(Key)!, "finish");
            var done = Assert.Single(Outbox().PendingTaskActions());
            Assert.True(Outbox().TryRemove(done.Id)); // the service posted it
            Seed(model, Task(41, undo: new(78, "done", null, 290)));
            Assert.Empty(Outbox().PendingTaskActions());
            Assert.Equal("review", model.Item(Key)!.Task.Status);

            // A take-back whose done shows up only after the 5 minutes: nothing to undo any more.
            Seed(model, Task(42, "progress"));
            model.RunTaskAct(model.Item(-42)!, "finish");
            model.UndoDone(-42);
            Seed(model, Task(42, "progress")); // not there yet
            _mono += TimeSpan.FromSeconds(301);
            Seed(model, Task(42, undo: new(79, "done", null, 5)));
            Assert.Empty(Outbox().PendingTaskActions());
        });
    }

    [Fact]
    public void A_refused_undo_says_what_the_server_said_once_and_leaves_the_outbox()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, undo: new(77, "done", null, 100)));
            model.UndoDone(Key);
            var undo = Assert.Single(Outbox().PendingTaskActions());
            Outbox().MarkTaskActionRefused(undo.Id, "Ananya already gave the OK.");
            Seed(model, Task(41, "approved"));

            model.TakeRefusedUndos();
            Assert.Equal("Ananya already gave the OK.", model.Snack!.Text);
            Assert.Empty(Outbox().RefusedTaskActions());
            Assert.Equal("approved", model.Item(Key)!.Task.Status);

            model.CloseSnack();
            model.TakeRefusedUndos();
            Assert.Null(model.Snack);
        });
    }

    [Fact]
    public void After_5_minutes_the_task_is_locked_and_the_snack_says_ask_the_owner()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress"));
            model.RunTaskAct(model.Item(Key)!, "finish");
            _mono += TimeSpan.FromSeconds(301);
            Assert.Equal(0, model.UndoLeft(Key));

            model.UndoDone(Key);
            Assert.Equal($"This task is locked. Ask {model.OwnerFirstStart} to reopen it.", model.Snack!.Text);
            Assert.Single(Outbox().PendingTaskActions()); // the done stays queued, no undo
        });
    }

    [Fact]
    public void A_backend_without_undo_keeps_the_old_words_and_no_undo()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress", rev: null));
            model.RunTaskAct(model.Item(Key)!, "finish");
            Assert.Equal($"Done. {model.OwnerFirstStart} gives the OK next.", model.Snack!.Text);
            Assert.False(model.Snack.Dot);
            Assert.Equal(0, model.UndoLeft(Key));
        });
    }

    [Fact]
    public void Done_on_a_card_gives_undo_for_the_whole_task_and_for_the_members_part_L29()
    {
        OnSta(model =>
        {
            // One person: Mark done (QuickRun / the tick / the snack) moves it to review: "Done · Undo".
            Seed(model, Task(41, "progress"));
            model.DoneTask(OwnerTasks.ToMemberTask(model.Item(Key)!.Task, "Ananya", _wall));
            Assert.Equal("Done", model.Snack!.Text);
            Assert.Equal(300, model.UndoLeft(Key));

            // A team task where a teammate still works: only this member's part is done, the task stays in progress.
            // DECISIONS L29: that part may be undone too ("Done · Undo", then "Undo m:ss").
            Seed(model, Team(43));
            model.DoneTask(OwnerTasks.ToMemberTask(model.Item(-43)!.Task, "Ananya", _wall));
            Assert.Equal("Done", model.Snack!.Text);
            Assert.True(model.Snack.Dot);
            Assert.Equal("progress", model.Item(-43)!.Task.Status);
            Assert.Equal(300, model.UndoLeft(-43));
            Assert.Equal(TaskActions.Done, Outbox().PendingTaskActions().Last(a => a.TaskId == 43).Action);

            // A backend without undo keeps the old words for a part.
            Seed(model, Team(44) with { Rev = null });
            model.DoneTask(OwnerTasks.ToMemberTask(model.Item(-44)!.Task, "Ananya", _wall));
            Assert.NotEqual("Done", model.Snack!.Text);
            Assert.False(model.Snack.Dot);
            Assert.Equal(0, model.UndoLeft(-44));
        });
    }

    [Fact]
    public void Finishing_my_part_then_undo_before_it_is_sent_takes_it_back_L29()
    {
        OnSta(model =>
        {
            Seed(model, Team(43));
            model.RunTaskAct(model.Item(-43)!, "finish");
            var snack = model.Snack!;
            Assert.Equal("Done", snack.Text);
            Assert.Equal("Undo", Assert.Single(snack.Actions).Label);
            Assert.Equal("done", model.Item(-43)!.Task.People!.First(p => p.MemberId == Me).State);
            Assert.Equal(300, model.UndoLeft(-43));

            snack.Actions[0].Run();
            Assert.Empty(Outbox().PendingTaskActions()); // never left this PC
            Assert.Equal("progress", model.Item(-43)!.Task.People!.First(p => p.MemberId == Me).State);
            Assert.Equal(0, model.UndoLeft(-43));
        });
    }

    [Fact]
    public void A_part_already_sent_queues_undo_with_the_servers_finished_id_and_locks_once_a_teammate_settles_L29()
    {
        OnSta(model =>
        {
            Seed(model, Team(43));
            model.RunTaskAct(model.Item(-43)!, "finish");
            var sent = Assert.Single(Outbox().PendingTaskActions());
            Assert.True(Outbox().TryRemove(sent.Id)); // the service posted it
            Seed(model, Team(43, mine: "done", undo: new(77, "finished", null, 290)));
            Assert.True(model.UndoLeft(-43) > 0);

            model.UndoDone(-43);
            var undo = Assert.Single(Outbox().PendingTaskActions());
            Assert.Equal((TaskActions.Undo, 43L, 77L), (undo.Action, undo.TaskId!.Value, undo.UndoOf!.Value));
            Assert.Equal("progress", model.Item(-43)!.Task.People!.First(p => p.MemberId == Me).State); // at once

            // Another part, settled by Emily's done before the member pressed Undo: no Undo the server would refuse.
            Seed(model, Team(45));
            model.RunTaskAct(model.Item(-45)!, "finish");
            var part = Outbox().PendingTaskActions().Single(a => a.TaskId == 45);
            Assert.True(Outbox().TryRemove(part.Id));
            Seed(model, Team(45, "review", mine: "done", undo: new(78, "finished", null, 280)));
            Assert.Equal(0, model.UndoLeft(-45));
        });
    }

    [Fact]
    public void A_part_taken_back_that_the_service_had_already_posted_is_undone_on_its_own_L29()
    {
        OnSta(model =>
        {
            Seed(model, Team(43));
            model.RunTaskAct(model.Item(-43)!, "finish");
            model.UndoDone(-43);
            Assert.Empty(Outbox().PendingTaskActions());

            Seed(model, Team(43, mine: "done", undo: new(77, "finished", null, 280)));
            var undo = Assert.Single(Outbox().PendingTaskActions());
            Assert.Equal((TaskActions.Undo, 43L, 77L), (undo.Action, undo.TaskId!.Value, undo.UndoOf!.Value));
            Assert.Equal("progress", model.Item(-43)!.Task.People!.First(p => p.MemberId == Me).State);
        });
    }

    /// <summary>
    /// The v1.6 screens drawn whole at the window size, for the review against the boards (win-home, win-support,
    /// win-tasks-done): Home with Support, Help and support, and the Done tab with "Undo m:ss". ZINWE_V16_SHOTS=&lt;folder&gt;
    /// saves them as PNGs (light). Only this test's temp files and outbox are used.
    /// </summary>
    [Fact]
    public void The_v16_screens_render_at_the_window_size()
    {
        OnSta(model =>
        {
            var shots = Environment.GetEnvironmentVariable("ZINWE_V16_SHOTS");
            Seed(model, Task(41, "progress"), Task(42, "approved") with { StatusChangedAt = _wall.AddHours(-1) });
            var window = new WidgetWindow(model);
            try
            {
                model.Go(Tab.Home);
                Shot(model, window, shots, "v16_home");
                model.OpenSupport();
                Shot(model, window, shots, "v16_support");
                model.CloseSheet();
                model.Go(Tab.Tasks);
                model.RunTaskAct(model.Item(Key)!, "finish");
                model.CloseSnack();
                model.SetChip(TaskChip.Done);
                _mono += TimeSpan.FromSeconds(48);
                Shot(model, window, shots, "v16_tasks_done_undo");
                Assert.Equal("Undo 4:12", UndoWindows.Label(model.UndoLeft(Key)));
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>The whole window as on screen, any open sheet included (the model's capture leaves sheets out on purpose).</summary>
    private static void Shot(TrayModel model, WidgetWindow window, string? dir, string name)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
        var png = model.CaptureWindow!(); // the window at its size, sheet left out
        Assert.NotNull(png);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }
        // As the capture draws it (RenderTargetBitmap of Root), but with the sheet showing; then the window's background.
        var root = (FrameworkElement)window.FindName("Root");
        root.UpdateLayout();
        var (w, h) = ((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight));
        var drawn = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        drawn.Render(root);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.FindResource("Z.Bg"), null, new Rect(0, 0, w, h));
            dc.DrawImage(drawn, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(dir);
        using var f = File.Create(Path.Combine(dir, name + ".png"));
        enc.Save(f);
    }

    [Fact]
    public void The_done_chip_lists_waiting_for_ok_then_done()
    {
        OnSta(model =>
        {
            Seed(model, Task(41, "progress"), Task(42, "approved"));
            model.RunTaskAct(model.Item(Key)!, "finish");
            model.SetChip(TaskChip.Done);

            var sections = model.TaskSections;
            Assert.Equal(["Waiting for OK", "Done"], sections.Select(s => s.Name));
            Assert.Equal(model.OwnerFirstStart + " checks it next", sections[0].Sub);
            Assert.Equal(model.OwnerFirstStart + " gave the OK", sections[1].Sub);
            Assert.Equal([Key], sections[0].Items.Select(i => i.Key));
        });
    }

    [Fact]
    public void An_own_to_do_done_by_its_last_step_comes_back_with_that_step_open()
    {
        OnSta(model =>
        {
            Seed(model);
            var key = model.Tasks.NextId();
            model.Tasks.Save(new MemberTask
            {
                Id = key, Title = "Water the plants", Mine = true, Status = MemberTaskStatus.New, SentAt = _wall,
                Steps = [new TaskStep("Fill", false), new TaskStep("Pour", false)],
            });
            model.RunTaskAct(model.Item(key)!, "tick:0");
            model.RunTaskAct(model.Item(key)!, "tick:1");
            Assert.Equal("Done", model.Snack!.Text);
            Assert.True(model.UndoLeft(key) > 0);

            model.UndoDone(key);
            var back = model.Item(key)!.Local!;
            Assert.Equal(MemberTaskStatus.Progress, back.Status);
            Assert.Null(back.DoneAt);
            Assert.Equal([true, false], back.Steps.Select(s => s.Done));
        });
    }
}
