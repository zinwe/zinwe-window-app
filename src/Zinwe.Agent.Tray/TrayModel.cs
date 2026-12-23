using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Zinwe.Agent.Core;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Core.Work;
using Zinwe.Agent.Tray.Resources;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray;

/// <summary>Which full-window view shows (before the tabbed app, or instead of it).</summary>
public enum Stage { NotRunning, Connect, Consent, Welcome, Removed, App }

public enum Tab { Home, Chat, Tasks, Me }

/// <summary>The pop-overs under the Tasks filters: All's month calendar, Done's status menu.</summary>
public enum TaskPop { None, Calendar, Status }

/// <summary>Screens pushed over a tab, with a Back arrow.</summary>
public enum Push { None, Time, Privacy, Settings, Notifications, Help, SharedFiles }

/// <summary>Bottom sheets.</summary>
public enum Sheet { None, Break, Out, Ask, Cant, Note, NewTask, Photo, Feedback, Issue, Leave, Support }

/// <summary>
/// The dark bar at the bottom ("Done · Undo", "Deleted: …  Undo"). It goes after <see cref="Ttl"/> (9 s when null).
/// v1.6: <see cref="Dot"/> = a grey "·" between the words and the action, the words not stretched ("Done · Undo").
/// </summary>
public sealed record Snack(string Text, IReadOnlyList<(string Label, Action Run)> Actions, DateTimeOffset Born,
    TimeSpan? Ttl = null, bool Dot = false);

/// <summary>The "Add a task for yourself" / "Edit your task" form.</summary>
/// <param name="High">v1.7 · TASK-04: the Priority choice (Normal / High).</param>
/// <param name="Details">v1.7: the sheet's Details (≤ 1000).</param>
/// <param name="Source">v1.7: Make task's chat line (null for Add).</param>
public sealed record NewTaskForm(string Title = "", string Due = "today", DateOnly? Date = null, IReadOnlyList<string>? Steps = null, int? EditId = null,
    TimeOnly? Time = null, bool High = false, string Details = "", MakeTaskSource? Source = null, IReadOnlyList<string>? Files = null,
    IReadOnlyList<Core.Chat.DriveSearchResult>? DriveRefs = null)
{
    /// <summary>v1.8 · FILE-05: Drive files picked "From Drive" to put on the task when it is saved (they open anywhere).</summary>
    public IReadOnlyList<Core.Chat.DriveSearchResult> DriveList => DriveRefs ?? [];

    public IReadOnlyList<string> StepList => Steps ?? [];

    /// <summary>v1.7 · TASK-07: files from this PC to put on the task when it is saved (paths).</summary>
    public IReadOnlyList<string> FileList => Files ?? [];
}

/// <summary>
/// Everything the tray app v2 shows and does, in one place: the service's status (named pipe), consent, the work
/// day, the chat, tasks (seam), the notification history and settings. Lives as long as the tray (not the window),
/// so reminders and the unread dot keep working while Zinwe is minimized. Views render from it on
/// <see cref="Changed"/> and call its methods; it never touches WPF elements.
/// </summary>
public sealed partial class TrayModel : IDisposable
{
    private readonly NotificationStore _noteStore;
    private readonly NotificationWatcher _watcher;
    private readonly Func<Task<string?>> _startUpdate;
    private readonly WorkTimerStore _timerStore = new();
    private readonly ConsentStore _consent = new();
    private MessageOutbox _outbox = new();
    private TraySettingsStore _settingsStore = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private int _secondsSinceSave;

    // Connect: when the member last pressed Connect, and the status message showing just before.
    private DateTimeOffset _connectSubmittedAt = DateTimeOffset.MinValue;
    private string? _messageBeforeSubmit;

    // End day is committed (saved + logged for the agent) when its Undo goes away, so Undo leaves no trace.
    private (string Before, DateTimeOffset At)? _pendingEnd;

    // FR-20 v2 · the owner's tasks: the service's last snapshot (pipe "tasks"), the version it was fetched at, and the
    // member's actions not confirmed by a snapshot yet (still in the outbox, or posted after that snapshot was taken).
    private TasksReply? _remote;
    private int? _remoteVersion;
    private List<OutboxReply> _actions = [];
    private readonly TaskSeenStore _taskSeen = new();

    // The member's own to-dos: the service's last list (pipe "todos"), the version it was fetched at, and which change
    // of each to-do this run of the tray already handed to the outbox.
    private TodosReply? _todos;
    private int? _todosVersion;
    private readonly Dictionary<string, DateTimeOffset> _handed = new(StringComparer.Ordinal);

    // F-16 · a ticked task stays where it was, ticked, for TaskBoard.TickHold, then moves to Done. The tick is saved (own
    // to-do) or queued for the owner at once; v1.6 (TASK-03): it can be undone for 5 minutes (TrayModel.Undo.cs).
    // With each hold, the status the task had before its tick (TaskFilter.HeldWas).
    private readonly Dictionary<int, (DateTimeOffset At, TaskStatusKey? Was)> _holds = [];
    private DateOnly _today = DateOnly.FromDateTime(DateTime.Now);

    // FR-44 · the member's picture: their fresh pick (drawn at once), and how it reaches the service (pipe "picture").
    private readonly PicturePick _pick = new();
    private readonly Func<PictureChoice, Task<PipeProtocol.EnrollAck?>> _sendPicture;

    public TrayModel(NotificationStore noteStore, NotificationWatcher watcher, Func<Task<string?>> startUpdate,
        Func<PictureChoice, Task<PipeProtocol.EnrollAck?>>? sendPicture = null)
    {
        _noteStore = noteStore;
        _watcher = watcher;
        _startUpdate = startUpdate;
        _sendPicture = sendPicture ?? (choice => AgentPipeClient.SetPictureAsync(choice, TimeSpan.FromSeconds(5)));
        Tasks = new LocalTaskSource(TraySeams.UseSamples);
        Settings = _settingsStore.Load();
        Timer = _timerStore.Load(DateTimeOffset.Now);
        Notes = _noteStore.Load();
        Log = DayLog.Read();
        Profile = MemberProfile.Load();
        History.DropBefore(DateTime.Today);
        if (Tasks.IsSample && !History.Local.Any(e => e.Go.StartsWith("task:", StringComparison.Ordinal)))
        {
            // The sample owner "sent" the new sample tasks: their notices feed the Tasks badge like real ones will.
            foreach (var t in Tasks.Load().Where(t => t.IsNew))
            {
                History.Add("New task from your admin", $"{t.Title} · due {TaskBoard.DueLabel(t, Now).ToLowerInvariant()}", "task:" + t.Id, t.SentAt);
            }
        }
        HighContrastTheme.SetDark(Settings.Dark);

        _watcher.Refreshed += file =>
        {
            Notes = file;
            Raise();
        };
        Tasks.Changed += Raise;
        _tick.Tick += (_, _) => OnTick();
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync();
        _actions = [.. SafePendingActions()];
    }

    public void Start()
    {
        _tick.Start();
        _statusTimer.Start();
        _ = RefreshStatusAsync();
    }

    /// <summary>Something visible changed: re-render.</summary>
    public event Action? Changed;

    /// <summary>Every second (clock text only).</summary>
    public event Action? Ticked;

    /// <summary>A notice to pop up as a Windows toast (the tray decides whether the window is in front).</summary>
    public event Action<NoticeEntry, string>? Toast;

    /// <summary>The window should come to the front (a toast's action, a reminder).</summary>
    public event Action? OpenRequested;

    /// <summary>A view should move keyboard focus (e.g. "composer" after Reply).</summary>
    public event Action<string>? FocusRequested;

    // ---- State -----------------------------------------------------------------

    public AgentStatus? Status { get; private set; }
    public bool StatusKnown { get; private set; }
    public WorkTimerState Timer { get; private set; }
    public NotificationFile Notes { get; private set; }
    public IReadOnlyList<DayLog.Entry> Log { get; private set; }
    public TraySettings Settings { get; private set; }
    public MemberProfile Profile { get; private set; }
    public ITaskSource Tasks { get; private set; }
    public NoticeHistory History { get; } = new();
    public ReplyQuotes Quotes { get; } = new();

    public Tab Tab { get; private set; } = Tab.Home;
    public Push Push { get; private set; } = Push.None;
    public Sheet Sheet { get; private set; } = Sheet.None;
    public bool WorkMenuOpen { get; private set; }
    public bool Welcome { get; private set; }
    public bool Reconnecting { get; private set; }
    public string PrivacyTab { get; private set; } = "pc";
    public bool ConfirmWithdraw { get; private set; }

    public string ConnectMessage { get; private set; } = "";
    public bool ConnectError { get; private set; }
    public bool ConnectBusy { get; private set; }
    public string? UpdateRefused { get; private set; }

    // Work sheet
    public string? Reason { get; private set; }
    public string ReasonNote { get; private set; } = "";

    // Tasks
    public TaskView View { get; private set; } = TaskView.Today;
    /// <summary>"Done today" unfolded at the bottom of Today.</summary>
    public bool ShowDoneToday { get; private set; }
    public int? OpenCard { get; private set; }
    /// <summary>The task whose Log is open.</summary>
    public int? OpenLog { get; private set; }
    public int? FocusId { get; private set; }
    public int? SelTask { get; private set; }
    public string TaskReason { get; private set; } = "";
    public NewTaskForm Form { get; private set; } = new();

    // Chat
    public Quote? ReplyTo { get; private set; }
    public string Draft { get; set; } = "";
    public string? PhotoStatus { get; private set; }
    public string? PhotoError { get; private set; }

    public Snack? Snack { get; private set; }

    public DateTimeOffset Now => DateTimeOffset.Now;

    // The notice in force when the service last answered: while it's down, an answer already given still counts.
    private string? _lastNoticeVersion;

    public ConsentState Consent => _consent.State(Status?.NoticeVersion ?? _lastNoticeVersion);
    public ConsentRecord? ConsentRecord => _consent.Load();
    public bool WorkHoursOn => PlanModules.Allows(Status?.Entitlements, PlanModules.WorkTime);
    public bool ChatOn => PlanModules.Allows(Status?.Entitlements, PlanModules.TeamChat);
    public bool Offline => Status?.State == AgentState.Offline;
    public string OwnerName => string.IsNullOrWhiteSpace(Status?.OwnerName) ? "your admin" : Status.OwnerName.Trim();
    /// <summary>The owner's full name, or "Your admin" (labels, sentence starts).</summary>
    public string OwnerNameStart => string.IsNullOrWhiteSpace(Status?.OwnerName) ? "Your admin" : Status.OwnerName.Trim();
    public string OwnerFirst => Avatars.First(Status?.OwnerName) is { Length: > 0 } f ? f : "your admin";
    /// <summary>"Ananya" for a sentence start ("Ananya can see it"), "Your admin" when the name isn't known.</summary>
    public string OwnerFirstStart => Avatars.First(Status?.OwnerName) is { Length: > 0 } f ? f : "Your admin";
    public string Company => ConsentText.Employer(Status?.CompanyName);
    public string CompanyStart => ConsentText.Employer(Status?.CompanyName, sentenceStart: true);
    /// <summary>
    /// Every task the Tasks tab shows: the member's own to-dos and, from a service + backend that have
    /// them, the owner's tasks with the member's unconfirmed actions applied. While the owner's real tasks are on,
    /// the board's sample owner tasks (Debug) are left out.
    /// </summary>
    public IReadOnlyList<MemberTask> TaskList
    {
        get
        {
            var local = Tasks.Load();
            if (!RemoteOn)
            {
                return local;
            }
            var remote = OwnerTasks.Overlay(_remote!.Tasks ?? [], _actions, _undoBefore)
                .Select(d => OwnerTasks.ToMemberTask(d, OwnerFirstStart, Now, queued: PendingInOutbox.Contains(d.Id)));
            return [.. local.Where(t => t.Mine), .. remote];
        }
    }

    /// <summary>Tasks ticked within the last <see cref="TaskBoard.TickHold"/>: still in place, ticked, with Add a note.</summary>
    public IReadOnlySet<int> Holding => _holds.Keys.ToHashSet();

    /// <summary>The status each held task had before its tick, so it holds its place under an open status filter too.</summary>
    public IReadOnlyDictionary<int, TaskStatusKey> HeldWas =>
        _holds.Where(h => h.Value.Was is not null).ToDictionary(h => h.Key, h => h.Value.Was!.Value);

    /// <summary>The filter as the Tasks views apply it: the member's pick plus <see cref="HeldWas"/>.</summary>
    public TaskFilter ViewFilter => Filter with { HeldWas = HeldWas };

    /// <summary>True when the service and the backend both have the owner's tasks (FR-20 v2).</summary>
    public bool RemoteOn => _remote is { Supported: true, Backend: TaskBackend.On };

    /// <summary>
    /// True when an own to-do saved now reaches the member's admin: a service that knows them is running and the
    /// backend hasn't said no (older backend, plan without tasks). Off, the app says they stay on this PC, and they do.
    /// </summary>
    public bool TodoSharingOn => !Tasks.IsSample && Status?.TodosVersion is not null && _todos?.Backend != TaskBackend.Off;

    // Task ids with an action still waiting in the outbox (the "sends when you're back online" line).
    private HashSet<long> PendingInOutbox { get; set; } = [];
    public IReadOnlyList<OutboxReply> PendingReplies => _outbox.Pending();
    public UpdateView Update => UpdateView.From(Status);

    public Stage Stage
    {
        get
        {
            if (_previewApp)
            {
                return Stage.App; // a test's preview of the app screens, whatever this PC's own consent file says
            }
            var layout = WidgetLayout.From(Status, Consent);
            return layout.Screen switch
            {
                WidgetScreen.None => Stage.NotRunning,
                WidgetScreen.Connect => layout.Removed && !Reconnecting ? Stage.Removed : Stage.Connect,
                WidgetScreen.Consent => Stage.Consent,
                _ => Welcome ? Stage.Welcome : Stage.App,
            };
        }
    }

    public bool NotRunning => Status is null && StatusKnown;

    /// <summary>Notification history, newest first: the tray's own notices + chat messages + protection notices.</summary>
    public IReadOnlyList<NoticeEntry> NoticeList => History.Merge(Notes.Items, OwnerName);

    public UnreadCounts Unread => UnreadCounts.Of(NoticeList);

    public bool Paused => Settings.Paused(Now);

    // ---- The clock -----------------------------------------------------------------

    private void OnTick()
    {
        var now = Now;
        if (Timer.RollOverIfNewDay(now))
        {
            _timerStore.Save(Timer);
            Log = DayLog.Read();
            History.DropBefore(DateTime.Today);
            Raise();
        }
        if (DateOnly.FromDateTime(now.LocalDateTime) is var today && today != _today)
        {
            _today = today; // midnight: "Tomorrow" becomes "Today", today's tasks become overdue
            Raise();
        }
        if (_holds.Count > 0 && _holds.Where(h => now - h.Value.At >= TaskBoard.TickHold).Select(h => h.Key).ToList() is { Count: > 0 } ended)
        {
            ended.ForEach(id => _holds.Remove(id));
            Raise();
        }
        if (++_secondsSinceSave >= 30)
        {
            _secondsSinceSave = 0;
            if (_pendingEnd is null)
            {
                _timerStore.Save(Timer); // a crash loses at most ~30 s of the running segment
            }
            CheckReminders();
        }
        if (Snack is { } snack && now - snack.Born > (snack.Ttl ?? TimeSpan.FromSeconds(9)))
        {
            CloseSnack();
        }
        if (UndoTick())
        {
            Raise(); // a task's Undo just locked: the cards and the panel lose it
        }
        Ticked?.Invoke();
    }

    private void CheckReminders()
    {
        if (Stage != Stage.App)
        {
            return;
        }
        var due = Reminders.Due(Settings, Consent == ConsentState.Given, WorkHoursOn, Timer, TaskList, Now, Now - _startedAt);
        if (due.Count == 0)
        {
            return;
        }
        SaveSettings(Reminders.Remember(Settings, due, Now));
        foreach (var r in due)
        {
            Notify(r.Title, r.Body, r.Go, r.Action);
        }
    }

    /// <summary>A notice: always a line in the history, a toast while Zinwe is minimized (unless paused / switched off).</summary>
    public NoticeEntry Notify(string title, string body, string go, string action = "Open", string? key = null)
    {
        var entry = History.Add(title, body, go, Now, key);
        if (Settings.NotifyOn && !Paused)
        {
            Toast?.Invoke(entry, action);
        }
        Raise();
        return entry;
    }

    /// <summary>True when the tray may pop a toast now (Settings › Pop-up notifications, Pause for 1 hour).</summary>
    public bool ToastsAllowed => Settings.NotifyOn && !Paused;

    public void Raise() => Changed?.Invoke();

    // ---- Status ---------------------------------------------------------------------

    public async Task RefreshStatusAsync()
    {
        Status = await AgentPipeClient.GetStatusAsync(TimeSpan.FromSeconds(3));
        StatusKnown = true;
        VoiceAfterStatus(); // v1.7: no recording while signed out or removed; voice files follow the PC
        _pick.Observe(Status?.Picture);
        if (Status?.NoticeVersion is { } notice)
        {
            _lastNoticeVersion = notice;
        }
        if (Status?.Removed == true)
        {
            _consent.Clear(); // removed from this company: a new one asks afresh
        }
        _statusTimer.Interval = TimeSpan.FromSeconds(StatusSeconds(Update.Busy || FilesBusy, WindowVisible));
        if (Update.Show is false)
        {
            UpdateRefused = null;
        }
        UpdateConnectMessage();
        ApplyWorkDay();
        await RefreshTasksAsync();
        await RefreshTodosAsync();
        if (!_chatTimerOn || (Status?.ChatVersion is { } cv && cv != _chat?.Version))
        {
            await RefreshChatAsync(); // v1.4: the team chat moved (or first look)
        }
        await RefreshFilesIfMovedAsync(); // v1.5: file sharing moved (on/off, a download done)
        Raise();
    }

    /// <summary>
    /// One work day across PCs: the server says the day moved away (the timer stops, the strip says where, no prompt)
    /// or moved here (the timer carries on from the day so far). Offline, this happens when the PC reconnects.
    /// </summary>
    private void ApplyWorkDay()
    {
        if (Status?.DayMoved is { } moved)
        {
            CommitPendingEnd();
            if (Timer.MoveAway(moved.ToHostname, moved.At, Now))
            {
                if (Sheet is Sheet.Break or Sheet.Out)
                {
                    Sheet = Sheet.None; // there's no day here to take a break from
                }
                WorkMenuOpen = false;
                SaveWorkDay("moved", moved.At, moved.ToHostname);
            }
        }
        else if (Status?.DayCarry is { } carry
            && Timer.CarryOn(carry.At, carry.WorkedSeconds, carry.BreakSeconds, carry.Breaks, carry.FirstStart))
        {
            SaveWorkDay("carried", carry.At, carry.FromHostname);
        }
    }

    private void SaveWorkDay(string action, DateTimeOffset at, string? host)
    {
        _timerStore.Save(Timer);
        _timerStore.AppendLog(action, Timer, at, host);
        Log = DayLog.Read();
    }

    // ---- The owner's tasks (FR-20 v2) ------------------------------------------------------------

    /// <summary>
    /// Fetches the owner's tasks when the service says they changed (status TasksVersion), and retires the member's
    /// actions a newer snapshot already holds. An older service has no TasksVersion: own to-dos only.
    /// </summary>
    private async Task RefreshTasksAsync()
    {
        TakeRefusedUndos(); // v1.6: an undo the server refused: say why
        var outbox = SafePendingActions();
        PendingInOutbox = [.. outbox.Where(a => a.TaskId is not null).Select(a => a.TaskId!.Value)];
        foreach (var a in outbox.Where(a => _actions.All(x => x.Id != a.Id)))
        {
            _actions.Add(a); // queued before this tray started (or by another copy)
        }
        if (Status?.TasksVersion is not { } version)
        {
            if (Status is not null)
            {
                _remote = null; // an older service: no owner tasks
                _remoteVersion = null;
            }
            return;
        }
        if (version == _remoteVersion && _remote is not null)
        {
            RetireActions(outbox);
            return;
        }
        if (await AgentPipeClient.GetTasksAsync(TimeSpan.FromSeconds(3)) is not { } reply)
        {
            return; // not reachable right now: keep what we have
        }
        _remote = reply;
        _remoteVersion = reply.Version;
        RetireActions(outbox);
        UndoSnapshot(reply);
        if (reply.Backend == TaskBackend.On)
        {
            AnnounceTaskChanges(reply.Tasks ?? []);
        }
    }

    /// <summary>An action is confirmed once the agent posted it and the snapshot shows it (<see cref="OwnerTasks.Retire"/>).</summary>
    private void RetireActions(IReadOnlyList<OutboxReply> outbox)
    {
        var waiting = outbox.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        _actions = [.. OwnerTasks.Retire(_actions, waiting, _remote)];
    }

    private void AnnounceTaskChanges(IReadOnlyList<DeviceTask> tasks)
    {
        if (Stage is not (Stage.App or Stage.Welcome))
        {
            return; // not connected / no answer yet: nothing to announce to
        }
        var (notices, marks) = TaskNotices.Diff(_taskSeen.Load(), tasks, OwnerFirst, Now);
        _taskSeen.Save(marks);
        foreach (var n in notices)
        {
            if (History.Local.Any(e => e.Key == n.Key))
            {
                continue;
            }
            Notify(n.Title, n.Body, n.Go, "Open", n.Key);
        }
    }

    private IReadOnlyList<OutboxReply> SafePendingActions()
    {
        try
        {
            return _outbox.PendingTaskActions();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Queue what the member did on an owner's task; it shows at once and the agent posts it (offline: later).</summary>
    private OutboxReply? Act(MemberTask t, string action, string? note = null, long? stepId = null, bool? stepDone = null)
    {
        if (t.RemoteId is not { } id)
        {
            return null;
        }
        try
        {
            var item = _outbox.AppendTaskAction(id, action, note, stepId, stepDone);
            _takenBack.Remove(id); // the member acted on it again: an earlier take-back no longer speaks for it
            _actions.Add(item);
            PendingInOutbox.Add(id);
            return item;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- The member's own to-dos ------------------------------------------------------------------

    /// <summary>
    /// Merges the service's list into this PC's copy when it changed (status TodosVersion), then queues what still has
    /// to go up. An older service has no TodosVersion: nothing is asked and nothing is queued.
    /// </summary>
    private async Task RefreshTodosAsync()
    {
        if (Tasks.IsSample || Status is null)
        {
            return; // samples never leave this PC; service away: keep what we have
        }
        if (Status.TodosVersion is not { } version)
        {
            _todos = null; // an older service
            _todosVersion = null;
            return;
        }
        if (version != _todosVersion || _todos is null)
        {
            if (await AgentPipeClient.GetTodosAsync(TimeSpan.FromSeconds(3)) is not { } reply)
            {
                return; // not reachable right now: keep what we have
            }
            if (reply.Backend == TaskBackend.On && _todos?.Backend != TaskBackend.On)
            {
                _handed.Clear(); // back on: anything dropped while it was off goes up again
            }
            _todos = reply;
            _todosVersion = reply.Version;
            if (reply.Backend == TaskBackend.On)
            {
                var all = Tasks.LoadAll();
                // Changes that haven't gone up yet win over the list (it may be older than them).
                var waiting = OwnTodos.Unsent(all, _handed, reply.MemberId).Select(t => t.ClientId!)
                    .Concat(PendingTodoIds()).ToHashSet(StringComparer.Ordinal);
                var merged = OwnTodos.Merge(all, reply.Todos ?? [], reply.MemberId, Now, waiting);
                if (!merged.SequenceEqual(all))
                {
                    Tasks.ReplaceAll(merged);
                }
            }
        }
        if (_todos.Backend == TaskBackend.On)
        {
            foreach (var t in OwnTodos.Unsent(Tasks.LoadAll(), _handed, _todos.MemberId))
            {
                QueueTodo(t);
            }
        }
    }

    /// <summary>
    /// Saves an own to-do or a sample on this PC. A shared to-do also gets this change's time and goes to the outbox;
    /// while it can't (an older service, offline at first start), it stays marked unsent and goes up later.
    /// </summary>
    private void SaveOwn(MemberTask t)
    {
        if (t.ClientId is null)
        {
            Tasks.Save(t.Mine ? t with { Queued = false } : t);
            return;
        }
        var last = Tasks.LoadAll().FirstOrDefault(x => x.Id == t.Id)?.UpdatedAt;
        var stamped = t with
        {
            UpdatedAt = OwnTodos.Stamp(Now, last > t.UpdatedAt || t.UpdatedAt is null ? last : t.UpdatedAt),
            Queued = Offline,
        };
        Tasks.Save(stamped);
        QueueTodo(stamped);
    }

    /// <summary>Client ids of to-dos still waiting in the outbox for the agent.</summary>
    private IEnumerable<string> PendingTodoIds()
    {
        try
        {
            return [.. _outbox.PendingTodos().Select(i => i.TodoId).OfType<string>()];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>The newest state of a shared to-do into the outbox, only while a service that knows them is running.</summary>
    private void QueueTodo(MemberTask t)
    {
        if (!TodoSharingOn || t.ClientId is null || t.UpdatedAt is not { } at || (t.SyncedFor is { } member && member != _todos?.MemberId))
        {
            return;
        }
        try
        {
            // v1.7 · TASK-04: priority, time, details and Make task's line go too, unless the service found an older backend.
            if (_outbox.ReplaceTodo(OwnTodos.ToWire(t, tasksApi: _todos?.TasksApi != TaskBackend.Off)) is not null)
            {
                _handed[t.ClientId] = at;
            }
        }
        catch (Exception)
        {
            // Stays marked unsent: the next refresh tries again.
        }
    }

    // ---- Navigation -----------------------------------------------------------------

    public void Go(Tab tab)
    {
        if (tab != Tab.Chat && Recorder is not null)
        {
            CancelVoice(raise: false); // v1.7: leaving the chat drops a note being recorded
        }
        Tab = tab;
        Push = Push.None;
        Sheet = Sheet.None;
        DetailId = null;
        Pop = TaskPop.None;
        WorkMenuOpen = false;
        CloseMenus();
        if (tab == Tab.Chat)
        {
            // v1.4: Chat opens on the list (the admin chat is its first row); without team chat, on the admin chat.
            ChatOpen = null;
            TeamReplyTo = null;
            Report = null;
            if (!TeamChatOn)
            {
                ReadChat();
            }
        }
        Raise();
    }

    public void Open(Push push)
    {
        if (push != Push.None && Recorder is not null)
        {
            CancelVoice(raise: false); // a page over the chat: the note being recorded is dropped
        }
        Push = push;
        Sheet = Sheet.None;
        WorkMenuOpen = false;
        CloseMenus();
        if (push == Push.Privacy)
        {
            PrivacyTab = "pc";
            ConfirmWithdraw = false;
        }
        Raise();
    }

    public void Back()
    {
        if (Push == Push.None && Tab == Tab.Chat && ChatOpen is not null && TeamChatOn)
        {
            BackToChatList();
            return;
        }
        Push = Push.None;
        Sheet = Sheet.None;
        Raise();
    }

    public void SetWorkMenu(bool open)
    {
        WorkMenuOpen = open;
        Raise();
    }

    /// <summary>Esc: close the menu, the sheet, the pushed screen; returns false when there was nothing to close.</summary>
    public bool Escape()
    {
        if (WorkMenuOpen)
        {
            SetWorkMenu(false);
            return true;
        }
        if (MenuOpen)
        {
            CloseMenus();
            Raise();
            return true;
        }
        if (Sheet != Sheet.None)
        {
            CloseSheet();
            return true;
        }
        if (Report is not null)
        {
            CloseReport();
            return true;
        }
        if (DeleteAsk is not null)
        {
            CancelDelete();
            return true;
        }
        if (ConvMenu is not null)
        {
            ToggleConvMenu(null);
            return true;
        }
        if (DetailId is not null && (PanelMenu || PanelCard is not null))
        {
            PanelMenu = false;
            PanelCard = null;
            Raise();
            return true;
        }
        if (DetailId is not null)
        {
            CloseDetail();
            return true;
        }
        if (Pop != TaskPop.None)
        {
            ClosePop();
            return true;
        }
        if (ReplyTo is not null && Tab == Tab.Chat && Push == Push.None)
        {
            CancelReply(); // the composer says "Esc cancels"
            return true;
        }
        if (TeamEditing is not null && Tab == Tab.Chat && Push == Push.None)
        {
            CancelEdit(); // the composer says "Esc cancels"
            return true;
        }
        if (TeamReplyTo is not null && Tab == Tab.Chat && Push == Push.None)
        {
            CancelTeamReply();
            return true;
        }
        if (Push == Push.None && Tab == Tab.Chat && ChatOpen is not null && TeamChatOn)
        {
            BackToChatList();
            return true;
        }
        if (Push != Push.None)
        {
            Back();
            return true;
        }
        return false;
    }

    // ---- Small menus: Chat options, the quick replies and emoji in the composer, a task's ⋯ ----------------------

    /// <summary>The ⋮ Chat options menu (the chat's background).</summary>
    public bool ChatMenuOpen { get; private set; }

    /// <summary>The ⚡ quick replies list over the composer.</summary>
    public bool QuickOpen { get; private set; }

    /// <summary>The emoji over the composer.</summary>
    public bool EmojiOpen { get; private set; }

    /// <summary>What the quick replies list says after a star it couldn't take ("The row holds 3").</summary>
    public string? QuickNote { get; private set; }

    /// <summary>The task whose ⋯ menu is open on the Tasks list.</summary>
    public int? RowMenu { get; private set; }

    public bool MenuOpen => ChatMenuOpen || QuickOpen || EmojiOpen || RowMenu is not null;

    private void CloseMenus()
    {
        ChatMenuOpen = QuickOpen = EmojiOpen = false;
        QuickNote = null;
        RowMenu = null;
    }

    public void ToggleChatMenu()
    {
        var open = !ChatMenuOpen;
        CloseMenus();
        ChatMenuOpen = open;
        Raise();
    }

    public void ToggleQuick()
    {
        var open = !QuickOpen;
        CloseMenus();
        QuickOpen = open;
        Raise();
    }

    public void ToggleEmoji()
    {
        var open = !EmojiOpen;
        CloseMenus();
        EmojiOpen = open;
        Raise();
    }

    /// <summary>A click outside a small menu (or a popup losing focus): every one closes.</summary>
    public void CloseMenu()
    {
        if (MenuOpen)
        {
            CloseMenus();
            Raise();
        }
    }

    /// <summary>The quick replies starred for the row over the composer.</summary>
    public IReadOnlyList<string> QuickFavourites => QuickReplies.Favourites(Settings);

    /// <summary>A star in the quick replies list: into the row (at most three) or out of it. Kept on this PC.</summary>
    public void StarQuick(string reply)
    {
        var favourites = QuickReplies.Toggle(QuickFavourites, reply, out var note);
        QuickNote = note;
        if (note is null)
        {
            Settings = Settings with { QuickFavourites = favourites };
            _settingsStore.Save(Settings);
        }
        Raise();
    }

    /// <summary>A quick reply sent: the lists close; what the member was typing stays in the composer.</summary>
    public bool SendQuick(string reply)
    {
        CloseMenus();
        if (string.IsNullOrWhiteSpace(reply))
        {
            Raise();
            return false;
        }
        var sent = Post(reply, clearDraft: false);
        Raise();
        return sent;
    }

    /// <summary>The chat background the member picked (Chat options), kept on this PC.</summary>
    public string ChatPattern => ChatPatterns.Of(Settings);

    public void SetChatPattern(string key)
    {
        CloseMenus();
        Settings = Settings with { ChatPattern = key };
        _settingsStore.Save(Settings);
        Raise();
    }

    /// <summary>⋯ on a task row: its menu (Mark done, Open details, …) opens under it; again, it closes.</summary>
    public void ToggleRowMenu(int id)
    {
        var open = RowMenu != id;
        CloseMenus();
        Pop = TaskPop.None;
        RowMenu = open ? id : null;
        Raise();
    }

    /// <summary>A line of a task's ⋯ menu: the menu closes, then it runs.</summary>
    public void FromRowMenu(Action run)
    {
        RowMenu = null;
        run();
        Raise();
    }

    /// <summary>Where a notice or reminder leads (CompNotify table): messages → Chat, tasks → Tasks, the rest → Home.</summary>
    public void Route(string go)
    {
        switch (go)
        {
            case "chat":
                Go(Tab.Chat);
                if (TeamChatOn)
                {
                    OpenConv("admin"); // an admin message opens its thread, not the list (as on Home's Needs you)
                }
                break;
            case "startday":
                Go(Tab.Home);
                if (Timer.CanStart)
                {
                    StartDay();
                }
                break;
            case "endbreak":
                Go(Tab.Home);
                if (Timer.State == WorkState.OnBreak)
                {
                    EndBreak();
                }
                break;
            case "endday":
                Go(Tab.Home);
                if (Timer.State == WorkState.Working)
                {
                    AskOut();
                }
                break;
            case "notifications":
                Go(Tab.Me);
                Open(Push.Notifications);
                break;
            default:
                if (go.StartsWith("task:", StringComparison.Ordinal) && int.TryParse(go[5..], out var id))
                {
                    OpenTaskPanel(id); // v1.4: a notice about a task opens its panel
                }
                else if (go.StartsWith("chat:", StringComparison.Ordinal))
                {
                    Go(Tab.Chat);
                    OpenConv(go[5..]);
                }
                else if (go != "open")
                {
                    Go(Tab.Home);
                }
                break;
        }
        OpenRequested?.Invoke();
    }

    public void OpenNotice(NoticeEntry entry)
    {
        MarkRead(entry);
        Route(entry.Go);
    }

    private void MarkRead(NoticeEntry entry)
    {
        if (!entry.FromFile)
        {
            History.MarkRead(e => e.Id == entry.Id);
        }
        else if (entry.Go == "chat")
        {
            Notes = _noteStore.MarkChatRead();
        }
        else
        {
            Notes = _noteStore.MarkNoticesRead();
        }
    }

    public void MarkAllRead()
    {
        History.MarkRead(_ => true);
        _noteStore.MarkChatRead();
        Notes = _noteStore.MarkNoticesRead();
        Raise();
    }

    /// <summary>Opening Chat (or the window on Chat) reads the owner's messages; the agent tells the backend.</summary>
    public void ReadChat()
    {
        if (Notes.Items.Any(i => i.IsChat && i.IsFromAdmin && !i.Read))
        {
            Notes = _noteStore.MarkChatRead();
        }
        History.MarkRead(e => e.Go == "chat");
    }

    /// <summary>The window came to the front.</summary>
    public void OnShown()
    {
        if (Tab == Tab.Chat && Push == Push.None && (!TeamChatOn || ChatOpen == "admin"))
        {
            ReadChat();
        }
        Raise();
    }

    /// <summary>The window was tucked away: close what was open, keep the day safe.</summary>
    public void OnHidden()
    {
        if (Recorder is not null)
        {
            CancelVoice(raise: false); // v1.7: the mic never stays open behind a hidden window (nothing is sent)
        }
        Sheet = Sheet.None;
        WorkMenuOpen = false;
        CommitPendingEnd();
        _timerStore.Save(Timer);
    }

    // ---- Connect --------------------------------------------------------------------

    public async Task ConnectAsync(string emailText, string memberIdText, Action<string> tidyMemberId)
    {
        var (email, memberId, problem) = Zinwe.Agent.Core.Backend.MemberIdInput.Validate(emailText, memberIdText);
        if (problem is not null)
        {
            SetConnectMessage(problem, error: true);
            return;
        }
        tidyMemberId(memberId);
        _messageBeforeSubmit = Status?.Message;
        _connectSubmittedAt = DateTimeOffset.UtcNow;
        ConnectBusy = true;
        SetConnectMessage(Strings.Connecting, error: false);

        var ack = await AgentPipeClient.SubmitEnrollmentAsync(email, memberId, TimeSpan.FromSeconds(5));
        if (ack is null || !ack.Accepted)
        {
            ConnectBusy = false;
            SetConnectMessage(ack?.Message ?? Strings.ConnectNotRunning, error: true);
            return;
        }
        Profile = Profile with { Email = email };
        Profile.Save();
        Reconnecting = false;
        await RefreshStatusAsync();
    }

    public void ClearConnectError()
    {
        if (!ConnectBusy && ConnectMessage.Length > 0)
        {
            SetConnectMessage("", error: false);
        }
    }

    private void SetConnectMessage(string text, bool error)
    {
        ConnectMessage = text;
        ConnectError = error;
        Raise();
    }

    /// <summary>The Connect screen's message for the status (the same rules as the v1 widget).</summary>
    private void UpdateConnectMessage()
    {
        if (Status is not { } status)
        {
            return;
        }
        var sinceSubmit = DateTimeOffset.UtcNow - _connectSubmittedAt;
        switch (status.State)
        {
            case AgentState.Enrolling:
                ConnectBusy = true;
                (ConnectMessage, ConnectError) = (sinceSubmit > TimeSpan.FromSeconds(25) ? Strings.ConnectStillTrying : Strings.Connecting, false);
                break;
            case AgentState.Rejected:
                ConnectBusy = false;
                if (sinceSubmit < TimeSpan.FromSeconds(3) && status.Message == _messageBeforeSubmit)
                {
                    (ConnectMessage, ConnectError) = (Strings.Connecting, false);
                }
                else if (status.Removed && _connectSubmittedAt == DateTimeOffset.MinValue)
                {
                    (ConnectMessage, ConnectError) = ("", false);
                }
                else
                {
                    (ConnectMessage, ConnectError) = (status.Message ?? Strings.ConnectRefusedFallback, true);
                }
                break;
            case AgentState.NotEnrolled:
                ConnectBusy = false;
                if (status.Message is not null && sinceSubmit >= TimeSpan.FromSeconds(1) && _connectSubmittedAt != DateTimeOffset.MinValue)
                {
                    (ConnectMessage, ConnectError) = (status.Message, true);
                }
                else if (sinceSubmit < TimeSpan.FromSeconds(6))
                {
                    (ConnectMessage, ConnectError) = (Strings.Connecting, false);
                }
                break;
            default:
                ConnectBusy = false;
                break;
        }
    }

    public void Reconnect()
    {
        Reconnecting = true;
        _connectSubmittedAt = DateTimeOffset.MinValue;
        ConnectMessage = "";
        Raise();
    }

    // ---- Consent ------------------------------------------------------------------------

    /// <summary>What the notice lists: after a decline, everything that can be on; else exactly what is on now.</summary>
    public MonitoringScope NoticeScope =>
        Consent == ConsentState.Declined || string.Equals(Status?.ServerConsentState, "declined", StringComparison.OrdinalIgnoreCase)
            ? MonitoringScope.Everything
            : Status?.Monitoring ?? MonitoringScope.Everything;

    public ConsentNoticeView Notice => ConsentText.Build(NoticeScope, Status?.CompanyName, Status?.OwnerName, ChatOn);

    public void Agree()
    {
        var firstAnswer = Stage == Stage.Consent;
        _consent.Accept(ConsentNotice.VersionFor(NoticeScope), Now);
        ConfirmWithdraw = false;
        Welcome = firstAnswer || Welcome;
        AnsweredConsent();
    }

    public void Decline()
    {
        _consent.Decline(Status?.NoticeVersion ?? ConsentNotice.FullVersion, Now);
        Welcome = true;
        AnsweredConsent();
    }

    /// <summary>Agree from Me › Policies & terms (no welcome screen).</summary>
    public void AgreeNow()
    {
        _consent.Accept(ConsentNotice.VersionFor(NoticeScope), Now);
        AnsweredConsent();
    }

    public void AskWithdraw(bool confirm)
    {
        ConfirmWithdraw = confirm;
        Raise();
    }

    public void Withdraw()
    {
        _consent.Decline(Status?.NoticeVersion ?? ConsentNotice.FullVersion, Now);
        ConfirmWithdraw = false;
        Raise();
    }

    /// <summary>"Not now": Zinwe minimizes; a sticky notice asks again.</summary>
    public void ConsentNotNow()
    {
        Notify("Zinwe has a question for you", "Please read what Zinwe records on this PC, then choose I agree or I don’t agree.",
            "open", "Open Zinwe", key: "consent");
    }

    private void AnsweredConsent()
    {
        History.MarkRead(e => e.Key == "consent");
        Raise();
    }

    public void StartApp()
    {
        Welcome = false;
        Go(Tab.Home);
    }

    public void SetPrivacyTab(string tab)
    {
        PrivacyTab = tab;
        Raise();
    }

    // ---- The work day ---------------------------------------------------------------------

    public bool HadLunch => DayLog.Today(Log, Now).Any(e => e.Label.Contains("Lunch", StringComparison.Ordinal));

    public IReadOnlyList<TimelineEvent> Timeline => DayLog.Today(Log, Now);

    /// <summary>When the day first started, on whichever PC (a day that moved here began elsewhere).</summary>
    public DateTimeOffset? DayStarted => DayLog.FirstStart(Timeline, Timer);

    public int BreaksToday => DayLog.BreaksToday(Timeline, Timer);

    public int OpenTasks => TaskList.Count(t => !TaskBoard.Finished(t));

    public void StartDay()
    {
        CommitPendingEnd();
        Transition((t, now) => t.Start(now), "start");
    }

    public void AskBreak()
    {
        OpenWorkSheet(Sheet.Break, WorkPrompt.Break.Likely(Now, HadLunch));
    }

    public void AskOut()
    {
        OpenWorkSheet(Sheet.Out, WorkPrompt.LogOut.Likely(Now, HadLunch));
    }

    private void OpenWorkSheet(Sheet sheet, string? likely)
    {
        Sheet = sheet;
        Reason = likely;
        ReasonNote = "";
        WorkMenuOpen = false;
        Raise();
        OpenRequested?.Invoke();
    }

    public WorkPrompt? Prompt => Sheet switch { Sheet.Break => WorkPrompt.Break, Sheet.Out => WorkPrompt.LogOut, _ => null };

    public void PickReason(string reason)
    {
        Reason = reason;
        Raise();
    }

    public void SetReasonNote(string note) => ReasonNote = note;

    public string? ReasonMissing => Prompt?.Missing(Reason, ReasonNote);

    public void ConfirmReason()
    {
        if (Prompt is not { } prompt || prompt.Missing(Reason, ReasonNote) is not null)
        {
            return;
        }
        var (reason, note) = (Reason, ReasonNote);
        Sheet = Sheet.None;
        if (prompt == WorkPrompt.Break)
        {
            Transition((t, now) => t.ToggleBreak(now, reason, note), "break");
            return;
        }
        // End day: shown at once, committed when the Undo goes away.
        CommitPendingEnd();
        var now = Now;
        var before = JsonSerializer.Serialize(Timer);
        Timer.RollOverIfNewDay(now);
        if (!Timer.End(now, reason, note))
        {
            Raise();
            return;
        }
        var worked = DayLog.HoursMinutes(Timer.LiveWorked(now));
        ShowSnack($"Day ended at {now.ToLocalTime():h:mm tt} · {worked} worked.", [("Undo", UndoEndDay)]);
        _pendingEnd = (before, now); // after ShowSnack, which commits any earlier pending end
        Raise();
    }

    private void UndoEndDay()
    {
        if (_pendingEnd is { } pending && JsonSerializer.Deserialize<WorkTimerState>(pending.Before) is { } before)
        {
            Timer = before;
            _pendingEnd = null;
        }
        Snack = null;
        Raise();
    }

    private void CommitPendingEnd()
    {
        if (_pendingEnd is not { } pending)
        {
            return;
        }
        _pendingEnd = null;
        _timerStore.Save(Timer);
        _timerStore.AppendLog("end", Timer, pending.At);
        Log = DayLog.Read();
    }

    public void EndBreak() => Transition((t, now) => t.ToggleBreak(now), "resume");

    // One timestamp for the change: the state's LastTransitionAtUtc and the log line the agent sends must match exactly.
    private void Transition(Func<WorkTimerState, DateTimeOffset, bool> action, string logAction)
    {
        CommitPendingEnd();
        var now = Now;
        Timer.RollOverIfNewDay(now);
        WorkMenuOpen = false;
        if (action(Timer, now))
        {
            _timerStore.Save(Timer);
            _timerStore.AppendLog(logAction, Timer, now);
            Log = DayLog.Read();
        }
        Raise();
    }

    /// <summary>What's running now: the break while on one, else the time worked today.</summary>
    public TimeSpan Running => WorkSummary.Hero(Timer, Now);

    public TimeSpan Worked => Timer.LiveWorked(Now);

    public IReadOnlyList<DayHours> Week => DayLog.LastWorkingDays(Log, Now, Worked);

    // ---- Tasks -------------------------------------------------------------------------------

    public MemberTask? Selected => SelTask is { } id ? TaskList.FirstOrDefault(t => t.Id == id) : null;

    public void OpenTask(int id)
    {
        if (TaskList.FirstOrDefault(t => t.Id == id) is { } task)
        {
            View = TaskBoard.ViewFor(task, Now);
            Filter = new(); // a picked day or status could hide it
        }
        OpenCard = id;
        ReadTask(id);
        Go(Tab.Tasks);
    }

    public void ToggleCard(int id)
    {
        OpenCard = OpenCard == id ? null : id;
        ReadTask(id);
        Raise();
    }

    /// <summary>Opening a task reads its notices too, so the Tasks badge and the history agree.</summary>
    private void ReadTask(int id)
    {
        History.MarkRead(e => e.Go == "task:" + id);
        var t = TaskList.FirstOrDefault(x => x.Id == id);
        if (t?.RemoteId is { } remoteId)
        {
            if (Notes.Items.Any(i => i.TaskId == remoteId && !i.Read))
            {
                Notes = _noteStore.MarkTaskRead(remoteId); // the chat line that brought it
            }
            if (t.IsNew)
            {
                Act(t, TaskActions.Seen); // the owner sees "Seen"
            }
            return;
        }
        if (t is { IsNew: true })
        {
            Tasks.Save(t with { IsNew = false });
        }
    }

    public void SetView(TaskView view)
    {
        View = view;
        Pop = TaskPop.None;
        RowMenu = null;
        OpenCard = null;
        Raise();
    }

    public void ToggleDoneToday()
    {
        ShowDoneToday = !ShowDoneToday;
        Raise();
    }

    // ---- Filters: All's calendar and Done's status menu (Tasks v2) ------------------------------------

    /// <summary>The day picked on All's calendar and the status picked on Done's menu (each applies to its own view).</summary>
    public TaskFilter Filter { get; private set; } = new();

    /// <summary>The pop-over open under the filters, if any.</summary>
    public TaskPop Pop { get; private set; } = TaskPop.None;

    /// <summary>The month All's calendar shows (its first day).</summary>
    public DateOnly CalendarMonth { get; private set; } = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    /// <summary>The calendar icon on All: open or close the month.</summary>
    public void ToggleCalendar()
    {
        RowMenu = null;
        if (Pop == TaskPop.Calendar)
        {
            Pop = TaskPop.None;
        }
        else
        {
            var at = Filter.Day ?? TaskBoard.Today(Now);
            CalendarMonth = new DateOnly(at.Year, at.Month, 1);
            Pop = TaskPop.Calendar;
        }
        Raise();
    }

    public void ShiftMonth(int months)
    {
        CalendarMonth = CalendarMonth.AddMonths(months);
        Raise();
    }

    /// <summary>A day on the calendar (or Today / Tomorrow; null = Any day): All lists the tasks due that day.</summary>
    public void PickDay(DateOnly? day)
    {
        Filter = Filter with { Day = day };
        View = TaskView.All;
        Pop = TaskPop.None;
        OpenCard = null;
        Raise();
    }

    /// <summary>Done's ⌄ (the Done filter's own menu button): opens its status menu (and the view); again, it closes.</summary>
    public void PressDone()
    {
        RowMenu = null;
        Pop = Pop == TaskPop.Status ? TaskPop.None : TaskPop.Status;
        if (View != TaskView.Done)
        {
            View = TaskView.Done;
            OpenCard = null;
        }
        Raise();
    }

    /// <summary>A line of Done's menu: a status (null = Everything done).</summary>
    public void PickStatus(TaskStatusKey? status)
    {
        Filter = Filter with { Status = status };
        View = TaskView.Done;
        Pop = TaskPop.None;
        OpenCard = null;
        Raise();
    }

    public void ClosePop()
    {
        if (Pop != TaskPop.None)
        {
            Pop = TaskPop.None;
            Raise();
        }
    }

    // ---- The details card (press and hold a task, or ⋯) ----------------------------------------------

    /// <summary>The task whose details card is open over the window.</summary>
    public int? DetailId { get; private set; }

    public MemberTask? Detail => DetailId is { } id ? TaskList.FirstOrDefault(t => t.Id == id) : null;

    public void OpenDetail(int id)
    {
        DetailId = id;
        Pop = TaskPop.None;
        CloseMenus();
        ReadTask(id);
        Raise();
    }

    public void CloseDetail()
    {
        if (DetailId is not null)
        {
            DetailId = null;
            Raise();
        }
    }

    /// <summary>A button on the details card: it closes, then runs.</summary>
    public void FromDetail(Action run)
    {
        DetailId = null;
        run();
        Raise();
    }

    /// <summary>"Ask {owner}" on the card: Chat opens with the task quoted (without chat, the Ask sheet).</summary>
    public void AskInChat(MemberTask t)
    {
        if (!ChatOn)
        {
            AskAbout(t);
            return;
        }
        ReplyTo = new Quote("them", "Task: " + t.Title, "task:" + t.Id);
        Go(Tab.Chat);
        FocusRequested?.Invoke("composer");
    }

    /// <summary>"Can't do it" on the card: the existing Can't do this sheet.</summary>
    public void CantFor(MemberTask t)
    {
        SelTask = t.Id;
        TaskReason = "";
        Snack = null;
        Sheet = Sheet.Cant;
        Raise();
    }

    /// <summary>
    /// "Tomorrow" on an own to-do's card: due tomorrow (same time, if it has one), with Undo. Like a tick or a delete,
    /// a move doesn't share a to-do that stays on this PC (only the Edit sheet, which says so, does).
    /// </summary>
    public void MoveToTomorrow(MemberTask t)
    {
        if (!t.Mine || TaskBoard.Ticked(t))
        {
            return;
        }
        var before = t;
        SaveOwn(MovedToTomorrow(t, Now) with { Queued = Offline || t.Queued });
        ShowSnack("Moved to tomorrow: " + t.Title, [("Undo", () =>
        {
            if (UndoMove(before, Tasks.LoadAll().FirstOrDefault(x => x.Id == before.Id)) is { } restored)
            {
                SaveOwn(restored); // a newer write than the move, so it wins everywhere
            }
            Snack = null;
            Raise();
        })]);
    }

    /// <summary>
    /// What Undo of "Tomorrow" writes back: the day it had, on the row as it is now (its server identity, so the restore
    /// supersedes the move there). Nothing when the row is gone, deleted, or ticked since: done is final.
    /// </summary>
    public static MemberTask? UndoMove(MemberTask before, MemberTask? current) =>
        current is null || current.DeletedAt is not null || TaskBoard.Ticked(current)
            ? null
            : current with
            {
                Due = before.Due, DueKey = before.DueKey, DueDate = before.DueDate, DueOn = before.DueOn, DueAt = before.DueAt,
            };

    /// <summary>An own to-do due tomorrow: the date moves, a time of day stays.</summary>
    public static MemberTask MovedToTomorrow(MemberTask t, DateTimeOffset now)
    {
        var day = TaskBoard.Today(now).AddDays(1);
        DateTimeOffset? at = TaskBoard.When(t).At is { } time
            ? new DateTimeOffset(day.ToDateTime(TimeOnly.FromDateTime(time.LocalDateTime), DateTimeKind.Local))
            : null;
        return t with { Due = "Tomorrow", DueKey = DueKey.Tomorrow, DueDate = null, DueOn = day, DueAt = at };
    }

    /// <summary>
    /// A change to a task: an own to-do (or a sample) is saved on this PC, and a shared one queued; an owner's task
    /// becomes the contract's action (<paramref name="action"/>), queued for the agent and shown at once.
    /// </summary>
    private OutboxReply? Change(MemberTask t, Func<MemberTask, MemberTask> fn, string? action = null, string? note = null)
    {
        OutboxReply? sent = null;
        if (t.RemoteId is not null)
        {
            if (action is not null)
            {
                sent = Act(t, action, note);
            }
        }
        else
        {
            SaveOwn(fn(t) with { IsNew = false, Queued = Offline || t.Queued });
        }
        History.MarkRead(e => e.Go == "task:" + t.Id);
        Sheet = Sheet.None;
        TaskReason = "";
        return sent;
    }

    /// <summary>The one quick action on a closed card (Confirm / Start / Mark done).</summary>
    public void QuickRun(MemberTask t)
    {
        if (TaskBoard.Quick(t) is not { } quick)
        {
            return;
        }
        if (quick.Primary)
        {
            DoneTask(t);
        }
        else if (t.RemoteId is not null && TaskBoard.NeedsConfirm(t))
        {
            ConfirmTask(t);
        }
        else
        {
            StartTask(t);
        }
    }

    /// <summary>An owner's task: "I'll do it" (accept), before starting.</summary>
    public void ConfirmTask(MemberTask t)
    {
        Change(t, x => x with { Status = MemberTaskStatus.Confirmed }, TaskActions.Accept);
        var confirmed = t with { Status = MemberTaskStatus.Confirmed, Confirm = false };
        ShowSnack($"Confirmed: {t.Title}", [("Start now", () => StartTask(confirmed)), ("OK", CloseSnack)]);
    }

    public void StartTask(MemberTask t)
    {
        Change(t, TaskBoard.Start, TaskActions.Start);
        FocusId = t.Id;
        Snack = null;
        Raise();
    }

    /// <summary>
    /// Done (F-16). The task stays where it is, ticked, for <see cref="TaskBoard.TickHold"/>, then moves to Done. An own
    /// to-do is saved at once; an owner's task is queued for the owner at once ("Waiting for {owner}'s OK" when it needs
    /// one). v1.6 (TASK-03, D1): no longer final. The snack says "Done · Undo" for 3 s and the task can be undone for 5
    /// minutes (<see cref="UndoDone"/>), own to-dos included; an owner's task on a backend without undo keeps the old
    /// snack (Add a note).
    /// </summary>
    /// <param name="before">An own to-do as it was before this tick (its last step ticked just now), when not <paramref name="t"/>.</param>
    public void DoneTask(MemberTask t, MemberTask? before = null)
    {
        if (_holds.ContainsKey(t.Id) || TaskBoard.Ticked(t))
        {
            return; // already ticked (a second tap on a card drawn before the first)
        }
        var item = Item(t.Id);
        var undoable = false;
        if (t.RemoteId is not null)
        {
            var queued = Change(t, x => TaskBoard.MarkDone(x, Now), TaskActions.Done);
            // As in RunTaskAct("finish"): a move to "waiting for the OK" gets "Done · Undo", and so does the member's part
            // of a team task that others still work on (DECISIONS L29: the server logs it "finished", undoable 5 min).
            undoable = item is not null && MarkDone(item, queued, StatusAfter(item));
        }
        else
        {
            _ownBefore[t.Id] = before ?? t;
            Change(t, x => TaskBoard.MarkDone(x, Now));
            undoable = t.Mine;
        }
        _holds[t.Id] = (Now, TaskBoard.StatusOf(t));
        if (FocusId == t.Id)
        {
            FocusId = null;
        }
        var id = t.Id;
        if (undoable)
        {
            UndoToast(id);
            return;
        }
        var text = (t.NeedsOk ? $"Sent to {OwnerFirst} to check: " : "Done: ") + t.Title;
        ShowSnack(text, [("Add a note", () => OpenNote(id))]);
    }

    /// <summary>
    /// The round tick on a task row: an open task is marked done; a ticked one is undone while its Undo window is open
    /// (v1.6), else opens Add a note; a cancelled one does nothing.
    /// </summary>
    public void ToggleTick(MemberTask t)
    {
        switch (TaskBoard.TickActionOf(t, Holding, Item(t.Id) is { } i && UndoLeft(i) > 0))
        {
            case TickAction.MarkDone:
                DoneTask(t);
                break;
            case TickAction.Undo:
                UndoDone(t.Id);
                break;
            case TickAction.AddNote:
                OpenNote(t.Id);
                break;
        }
    }

    public void ToggleStep(MemberTask t, int index)
    {
        var toggled = TaskBoard.ToggleStep(t, index);
        if (ReferenceEquals(toggled, t))
        {
            return; // locked, or no such step
        }
        var updated = toggled with { Queued = Offline || t.Queued };
        if (t.RemoteId is not null)
        {
            if (t.Status is MemberTaskStatus.New or MemberTaskStatus.Confirmed)
            {
                Act(t, TaskActions.Start); // ticking a step starts it, as on the board
            }
            if (t.Steps[index].Id is { } stepId)
            {
                Act(t, TaskActions.Note, stepId: stepId, stepDone: !t.Steps[index].Done);
            }
        }
        else
        {
            SaveOwn(updated);
        }
        if (t.Status is MemberTaskStatus.New or MemberTaskStatus.Confirmed)
        {
            FocusId = t.Id;
        }
        if (TaskBoard.AllStepsDone(updated) && !TaskBoard.Finished(updated) && updated.Status != MemberTaskStatus.Review)
        {
            ShowSnack($"All steps ticked. Mark “{t.Title}” done?",
                [("Mark done", () => DoneTask(updated)), ("Not yet", CloseSnack)]);
            return;
        }
        Raise();
    }

    public void CarryOn(MemberTask t)
    {
        Change(t, TaskBoard.CarryOn, TaskActions.Start);
        FocusId = t.Id;
        Raise();
    }

    public void AskAbout(MemberTask t)
    {
        SelTask = t.Id;
        TaskReason = "";
        Snack = null;
        Sheet = Sheet.Ask;
        Raise();
    }

    public void PickTaskReason(string reason)
    {
        TaskReason = TaskReason == reason ? "" : reason;
        Raise();
    }

    public void ToCant()
    {
        TaskReason = "";
        Sheet = Sheet.Cant;
        Raise();
    }

    public void BackToAsk()
    {
        TaskReason = "";
        Sheet = Sheet.Ask;
        Raise();
    }

    public void SendAsk(string note)
    {
        if (Selected is not { } t)
        {
            return;
        }
        var q = TaskBoard.Join(TaskReason, note);
        var reason = TaskReason;
        Change(t, x => TaskBoard.Ask(x, reason, note), TaskActions.Help, q);
        if (t.RemoteId is null)
        {
            SendTaskMessage($"About “{t.Title}”: {q}");
        }
        Raise();
    }

    public void SendCant(string note)
    {
        if (Selected is not { } t)
        {
            return;
        }
        var q = TaskBoard.Join(TaskReason, note);
        var reason = TaskReason;
        // The contract has no "can't": it's a request for help that says so (the owner sees the note).
        Change(t, x => TaskBoard.Cant(x, reason, note), TaskActions.Help, "Can’t do this: " + q);
        if (FocusId == t.Id)
        {
            FocusId = null;
        }
        if (t.RemoteId is null)
        {
            SendTaskMessage($"I can’t do “{t.Title}”: {q}");
        }
        ShowSnack($"Sent to {OwnerFirst}. They’ll reply in Chat.", [("OK", CloseSnack)]);
    }

    /// <summary>
    /// A task question goes to the owner as a chat line. With the sample tasks nothing is sent (the owner has no such
    /// task), so the real chat never carries made-up tasks.
    /// </summary>
    private void SendTaskMessage(string text)
    {
        if (!Tasks.IsSample)
        {
            TryAppendOutbox(text);
        }
    }

    public void OpenNote(int id)
    {
        SelTask = id;
        Snack = null;
        Sheet = Sheet.Note;
        Raise();
    }

    public void SaveNote(string text)
    {
        if (Selected is not { } t || string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        if (t.RemoteId is not null)
        {
            Act(t, TaskActions.Note, text.Trim());
        }
        else
        {
            Tasks.Save(TaskBoard.AddNote(t, text));
        }
        Sheet = Sheet.None;
        ShowSnack($"Note saved on “{t.Title}”.", [("OK", CloseSnack)]);
    }

    public void OpenNewTask(MemberTask? edit = null)
    {
        // The chips follow the real date now, not the words saved with the to-do.
        var day = edit is null ? null : TaskBoard.When(edit).Day;
        Form = edit is null
            ? new NewTaskForm(Due: View == TaskView.Upcoming ? "tomorrow" : "today") // Add from Upcoming: tomorrow
            : new NewTaskForm(edit.Title, edit.DueDate is not null ? "date" : TaskBoard.KeyOf(edit, Now) switch
            {
                DueKey.Today => "today",
                DueKey.Tomorrow => "tomorrow",
                _ when day is not null => "date",
                _ => "later",
            }, edit.DueDate ?? day, [.. edit.Steps.Select(s => s.Label)], edit.Id,
            TaskBoard.When(edit).At is { } at ? TimeOnly.FromDateTime(at.LocalDateTime) : null, edit.High, edit.Details);
        Snack = null;
        Sheet = Sheet.NewTask;
        Raise();
    }

    /// <summary>Typing in the form: keep it without re-rendering (the text box already shows it).</summary>
    public void SetFormQuiet(NewTaskForm form) => Form = form;

    public void SetForm(NewTaskForm form)
    {
        Form = form;
        Raise();
    }

    /// <summary>"Add task" / "Save changes". Returns false when the title or date is missing.</summary>
    public bool SaveForm()
    {
        var f = Form;
        var today = DateOnly.FromDateTime(Now.LocalDateTime);
        if (string.IsNullOrWhiteSpace(f.Title) || (f.Due == "date" && (f.Date is null || f.Date < today)))
        {
            return false;
        }
        var (due, key, date, on) = f.Due switch
        {
            "tomorrow" => ("Tomorrow", DueKey.Tomorrow, (DateOnly?)null, today.AddDays(1)),
            "later" => (NextFriday(today).ToString("ddd d MMM"), DueKey.Later, NextFriday(today), NextFriday(today)),
            "date" => DateDue(f.Date!.Value, today),
            _ => ("Today", DueKey.Today, (DateOnly?)null, today),
        };
        var title = f.Title.Trim();
        // "By (optional)": the time stays on this PC (the server keeps dates only).
        DateTimeOffset? dueAt = f.Time is { } time ? new DateTimeOffset(on.ToDateTime(time, DateTimeKind.Local)) : null;
        if (f.EditId is { } id && TaskList.FirstOrDefault(t => t.Id == id) is { } old)
        {
            var edited = old with
            {
                Title = title, Due = due, DueKey = key, DueDate = date, DueOn = on, Queued = Offline || old.Queued,
                DueAt = dueAt, High = f.High, Details = Clip(f.Details, 1000),
                Steps = [.. f.StepList.Select(l => new TaskStep(l, old.Steps.FirstOrDefault(s => s.Label == l)?.Done ?? false))],
            };
            if (old.ClientId is null || OwnTodos.Changed(old, edited) || old.DueAt != edited.DueAt)
            {
                SaveOwn(OwnTodos.AfterEdit(old, edited, TodoSharingOn, _todos?.MemberId));
            }
            QueueSheetFiles(TaskList.FirstOrDefault(t => t.Id == id) ?? old, f.FileList, f.DriveList); // v1.7 · TASK-07, v1.8 Drive
            OpenCard = id;
            Sheet = Sheet.None;
            ShowSnack("Saved: " + title, [("OK", CloseSnack)]);
            return true;
        }
        var next = Tasks.NextId();
        var added = new MemberTask
        {
            Id = next, Title = title, Due = due, DueKey = key, DueDate = date, DueOn = on, DueAt = dueAt, Mine = true, Status = MemberTaskStatus.New,
            SentAt = Now, Steps = [.. f.StepList.Select(l => new TaskStep(l, false))],
            High = f.High, Details = Clip(f.Details, 1000), SourceKind = f.Source?.Kind, SourceId = f.Source?.Id, // v1.7 · TASK-04
        };
        var saved = TodoSharingOn ? OwnTodos.Share(added, _todos?.MemberId) : added;
        SaveOwn(saved);
        QueueSheetFiles(saved, f.FileList, f.DriveList); // v1.7 · TASK-07: they wait for the task's server id (v1.8: Drive files too)
        if (!TaskBoard.InView(added, View, Now, null, Filter))
        {
            View = TaskBoard.ViewFor(added, Now); // show where it landed
        }
        OpenCard = next;
        Sheet = Sheet.None;
        ShowSnack("Added: " + title, [("OK", CloseSnack)]);
        return true;
    }

    private static DateOnly NextFriday(DateOnly today) => TaskBoard.FormDay("later", null, today);

    private static string Clip(string? text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }

    private static (string, DueKey, DateOnly?, DateOnly) DateDue(DateOnly date, DateOnly today)
    {
        var (label, key) = OwnTodos.DueOf(date, today);
        return (label, key, date, date);
    }

    public void DeleteOwn(MemberTask t)
    {
        OpenCard = null;
        if (t.ClientId is not null)
        {
            // A shared to-do stays as a hidden row until the server confirms, so a pull can't bring it back.
            SaveOwn(t with { DeletedAt = Now });
            ShowSnack("Deleted: " + t.Title, [("Undo", () =>
            {
                SaveOwn(t with { DeletedAt = null }); // a newer write than the delete, so it wins everywhere
                Snack = null;
                Raise();
            })]);
            return;
        }
        var at = Tasks.Load().ToList().FindIndex(x => x.Id == t.Id); // its place among the to-dos on this PC
        Tasks.Remove(t.Id);
        ShowSnack("Deleted: " + t.Title, [("Undo", () =>
        {
            Tasks.Insert(at, t);
            Snack = null;
            Raise();
        })]);
    }

    /// <summary>Home's "Needs you": new tasks, unread messages, tasks due today (without the focus card's task).</summary>
    public IReadOnlyList<(string Kind, string Title, string Sub, Action Run)> NeedsYou
    {
        get
        {
            // v1.4: the task rows come from the same tasks as the Tasks tab's Needs you (the focus card's one left out).
            var list = new List<(string, string, string, Action)>();
            var focus = FocusItem;
            foreach (var i in NeedsYouTasks.Where(i => i.Key != focus?.Key))
            {
                var key = i.Key;
                var line = TeamTaskEngine.CardLine(i.Task, i.Ctx);
                var due = TeamTaskEngine.Due(i.Task, i.Ctx).Short;
                list.Add(("task", i.Task.Title, line + (due.Length > 0 && !line.Contains(due, StringComparison.Ordinal) ? " · " + due : ""),
                    () => OpenTaskPanel(key)));
            }
            var unreadChat = ChatFeed.UnreadCount(Notes.Items);
            if (unreadChat > 0)
            {
                var last = Notes.Items.Where(i => i.IsChat && i.IsFromAdmin && i.TaskId is null).MaxBy(i => i.CreatedAtUtc);
                list.Add(("chat", $"{unreadChat} new message{(unreadChat == 1 ? "" : "s")} from {OwnerFirst}",
                    last is null ? "" : ChatFeed.Preview(last, OwnerFirst), () =>
                    {
                        Go(Tab.Chat);
                        if (TeamChatOn)
                        {
                            OpenConv("admin");
                        }
                    }));
            }
            if (TeamChatOn)
            {
                foreach (var c in Conversations.Where(c => c.Unread > 0).OrderByDescending(c => c.LastAt))
                {
                    var key = c.Key;
                    var who = c.Last is { } l ? (l.ByOwner ? OwnerFirstStart : l.ByName.Split(' ')[0]) : "";
                    list.Add(("chat", LastMentionsMe(c) && who.Length > 0 ? $"{who} mentioned you in {c.Name}" // v1.4.1
                        : $"{c.Unread} new message{(c.Unread == 1 ? "" : "s")} " + (c.IsGroup ? "in " : "from ") + c.Name,
                        c.Last is { } last ? (c.IsGroup && who.Length > 0 ? who + ": " : "") + (last.TaskId is not null ? "Task: " + TaskTitle(last.TaskId) : Zinwe.Agent.Core.Chat.ChatFiles.PreviewLine(last)) : "",
                        () => OpenConv(key)));
                }
            }
            return list.Take(5).ToList();
        }
    }

    // ---- Chat -------------------------------------------------------------------------------

    public IReadOnlyList<ThreadRow> Thread =>
        ChatThread.Build(Notes.Items, PendingReplies, TaskList, Quotes.Items, OwnerFirstStart, Now, Offline, PendingFileItems(OutboxReply.AdminKey));

    public void StartReply(ThreadRow row)
    {
        ReplyTo = new Quote(row.Mine ? "me" : "them", row.Snippet, row.Key);
        Raise();
        FocusRequested?.Invoke("composer");
    }

    public void CancelReply()
    {
        ReplyTo = null;
        Raise();
    }

    /// <summary>A reply the backend refused: post it again on the agent's next round.</summary>
    public void RetryReply(ThreadRow row)
    {
        _outbox.Retry(OutboxId(row));
        Raise();
    }

    /// <summary>A reply the backend refused: the member gives up on it (a file: its copy goes too).</summary>
    public void DeleteReply(ThreadRow row)
    {
        if (row.Upload is { } upload)
        {
            RemoveFile(upload);
            return;
        }
        _outbox.TryRemove(OutboxId(row));
        Raise();
    }

    private static string OutboxId(ThreadRow row) => row.Key["pending:".Length..];

    public void ToggleLog(int id)
    {
        OpenLog = OpenLog == id ? null : id;
        Raise();
    }

    public string? SendError { get; private set; }

    public bool Send(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        var sent = Post(raw, clearDraft: true);
        Raise();
        return sent;
    }

    // Queues a message (with the quote being replied to); the composer's draft is emptied only when it was the message.
    private bool Post(string raw, bool clearDraft)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            return false;
        }
        if (!TryAppendOutbox(text))
        {
            SendError = "Couldn’t send right now. Please try again.";
            return false;
        }
        if (ReplyTo is { } quote)
        {
            Quotes.Add(text, quote with { Who = quote.Who == "me" ? "You" : OwnerNameStart }, DateTimeOffset.UtcNow);
        }
        ReplyTo = null;
        if (clearDraft)
        {
            Draft = "";
        }
        SendError = null;
        return true;
    }

    private bool TryAppendOutbox(string text)
    {
        try
        {
            _outbox.Append(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- Me, settings, photo, feedback ---------------------------------------------------------

    public void SaveSettings(TraySettings settings)
    {
        Settings = settings;
        _settingsStore.Save(settings);
        HighContrastTheme.SetDark(settings.Dark);
        Raise();
    }

    public void TogglePause() =>
        SaveSettings(Settings with { PausedUntil = Paused ? null : Now.AddHours(1) });

    public void OpenSheet(Sheet sheet)
    {
        Sheet = sheet;
        CloseMenus();
        Snack = null;
        PhotoError = null;
        PhotoStatus = null;
        PhotoDraft = null;
        WorkMenuOpen = false;
        Raise();
    }

    public void CloseSheet()
    {
        Sheet = Sheet.None;
        Raise();
    }

    // ---- Report an issue (F-13) ------------------------------------------------------------------

    /// <summary>Set by the window: the window drawn to a PNG as it looks now (null when it can't be drawn).</summary>
    public Func<byte[]?>? CaptureWindow { get; set; }

    /// <summary>The window as it was when "Report an issue" opened: the form offers it as its screenshot.</summary>
    public byte[]? IssueShot { get; private set; }

    private string _issueScreen = "";

    /// <summary>True when the running service posts issue reports (an older one would never send them).</summary>
    public bool IssuesOn => Status?.Issues == true;

    // v1.6 HOME-01: which issue sheet is open (Report a problem, Ask a question, Request a feature).
    private string _issueMode = SupportMenu.Problem;

    /// <summary>The issue sheet's words and kind as it is open now.</summary>
    public IssueMode IssueSheet => SupportMenu.Mode(_issueMode, OwnerFirst);

    /// <summary>The form, with the window captured first, before the sheet covers it.</summary>
    public void OpenIssue()
    {
        _issueMode = SupportMenu.Problem;
        _issueScreen = IssueReport.Screen(Tab, Push);
        IssueShot = CaptureWindow?.Invoke();
        OpenSheet(Sheet.Issue);
    }

    // ---- Help and support on Home (v1.6 HOME-01) ---------------------------------------------------

    /// <summary>The five rows of the Help and support sheet.</summary>
    public IReadOnlyList<SupportRow> SupportRows => SupportMenu.Rows(OwnerFirst);

    /// <summary>Support (Home's header): the window is captured first, so a problem report carries Home as it was.</summary>
    public void OpenSupport()
    {
        _issueScreen = IssueReport.Screen(Tab, Push);
        IssueShot = CaptureWindow?.Invoke();
        OpenSheet(Sheet.Support);
    }

    /// <summary>One row of Help and support: the issue sheet in its mode, the help centre, or the owner's chat.</summary>
    public void SupportGo(string key)
    {
        switch (key)
        {
            case SupportMenu.Problem or SupportMenu.Ask or SupportMenu.Idea:
                _issueMode = key;
                OpenSheet(Sheet.Issue); // the screenshot taken when Support opened
                break;
            case SupportMenu.Help:
                CloseSheet();
                OpenHelpCentre(SupportMenu.HelpUrl);
                break;
            case SupportMenu.Billing:
                // Billing is the owner's: their chat, with the question started. Nothing goes to Zinwe.
                Draft = SupportMenu.BillingDraft(Avatars.First(Status?.OwnerName));
                Go(Tab.Chat);
                if (TeamChatOn)
                {
                    OpenConv("admin");
                }
                break;
        }
    }

    /// <summary>Opens a page in the member's browser (a test swaps it so no browser opens).</summary>
    internal Action<string> OpenHelpCentre { get; set; } = OpenLink;

    /// <summary>
    /// Queues the report in the outbox, with the screenshot the form kept (the window as it was, or one the member
    /// picked; null = none); the agent posts it to the Zinwe team (offline: later). Returns null when queued, else what
    /// to tell the member.
    /// </summary>
    public string? SendIssue(string description, byte[]? screenshot)
    {
        var mode = IssueSheet;
        if (string.IsNullOrWhiteSpace(description))
        {
            return mode.Empty;
        }
        if (!IssuesOn)
        {
            return Status is null ? "Zinwe isn’t running right now, so this can’t be sent. Try again in a moment."
                : "This version of Zinwe can’t send reports yet. Update Zinwe, then try again.";
        }
        try
        {
            if (_outbox.AppendIssue(IssueReport.Build(description, _issueScreen, screenshot, kind: mode.Kind)) is null)
            {
                return "Your report couldn’t be saved on this PC. Try again.";
            }
        }
        catch (Exception)
        {
            return "Your report couldn’t be saved on this PC. Try again.";
        }
        IssueShot = null;
        return null;
    }

    // ---- The member's picture (FR-44) ------------------------------------------------------------

    /// <summary>What the header, Me and the member's chat lines draw: a fresh pick at once, else the service's view.</summary>
    public PictureView MyPicture => _pick.Current(Status?.Picture);

    /// <summary>"Change picture" shows only with a service and backend that have team pictures.</summary>
    public bool PictureOn => Status?.Picture is { CanChange: true };

    /// <summary>The compressed photo shown in the sheet before it's used.</summary>
    public CompressedPhoto? PhotoDraft { get; private set; }

    /// <summary>While the pipe call for a pick is out.</summary>
    public bool PictureBusy { get; private set; }

    public Task PickAvatarAsync(string key) =>
        SendPictureAsync(new PictureChoice(PictureChoice.Avatar, key), new PictureView(PictureChoice.Avatar, key));

    public Task RemovePictureAsync() => SendPictureAsync(new PictureChoice(PictureChoice.Remove), PictureView.None);

    /// <summary>"Upload a photo": compress it here (256 × 256 JPEG, no metadata) and show it before it's used.</summary>
    public void PreparePhoto(string file)
    {
        PhotoStatus = null;
        try
        {
            PhotoDraft = PictureCompress.FromFile(file);
            PhotoError = null;
        }
        catch (PhotoRejectedException e)
        {
            PhotoDraft = null;
            PhotoError = e.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            PhotoDraft = null;
            PhotoError = "That photo couldn’t be opened. Try another one.";
        }
        Raise();
    }

    public void DiscardPhoto()
    {
        PhotoDraft = null;
        Raise();
    }

    /// <summary>"Use this photo": the draft goes to the service (offline: it waits there and is sent later).</summary>
    public Task UsePhotoAsync()
    {
        if (PhotoDraft is not { } draft)
        {
            return Task.CompletedTask;
        }
        PhotoDraft = null;
        return SendPictureAsync(new PictureChoice(PictureChoice.Photo, Jpeg: Convert.ToBase64String(draft.Jpeg)),
            new PictureView(PictureChoice.Photo, Jpeg: draft.Jpeg));
    }

    private async Task SendPictureAsync(PictureChoice choice, PictureView view)
    {
        if (!PictureOn)
        {
            PhotoError = "Pictures aren’t available on your company’s Zinwe yet.";
            Raise();
            return;
        }
        _pick.Pick(view, Status?.Picture);
        PhotoError = null;
        PhotoStatus = null;
        PictureBusy = true;
        Raise();
        var ack = await _sendPicture(choice);
        PictureBusy = false;
        if (ack is not { Accepted: true })
        {
            _pick.Drop();
            PhotoError = ack is null ? "Zinwe isn’t running, so your picture didn’t change. Try again in a moment."
                : ack.Message == PipeProtocol.NotSupportedMessage ? "This version of Zinwe can’t change pictures yet."
                : ack.Message;
            Raise();
            return;
        }
        PhotoStatus = Offline ? "Saved on this PC · sends when you’re back online"
            : choice.Action == PictureChoice.Remove ? "Picture removed · your initials show again"
            : "Saved · your admin sees it on your team card";
        await RefreshStatusAsync();
    }

    // ---- Update ---------------------------------------------------------------------------------

    public async Task StartUpdateAsync()
    {
        UpdateRefused = await _startUpdate();
        await RefreshStatusAsync();
    }

    public static void OpenLink(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No browser / blocked: nothing else to do.
        }
    }

    // ---- Snack ------------------------------------------------------------------------------------

    public void ShowSnack(string text, IReadOnlyList<(string, Action)> actions, TimeSpan? ttl = null, bool dot = false)
    {
        CommitIfSnackIsEndDay();
        Snack = new Snack(text, actions, Now, ttl, dot);
        Raise();
    }

    public void CloseSnack()
    {
        CommitIfSnackIsEndDay();
        Snack = null;
        Raise();
    }

    private void CommitIfSnackIsEndDay()
    {
        if (_pendingEnd is not null)
        {
            CommitPendingEnd();
        }
    }

    public void Dispose()
    {
        Recorder?.Dispose(); // v1.7: never leave the mic open
        Recorder = null;
        _tick.Stop();
        _statusTimer.Stop();
        CommitPendingEnd();
        _timerStore.Save(Timer);
    }
}

/// <summary>
/// SEAM 3 · Who the member is. The pipe status has no member name yet, so the tray keeps the email typed on Connect
/// (profile.json) and shows a name made from it ("emily.carter@…" → "Emily Carter"). Later: the member's name on the
/// status (an optional trailing AgentStatus field, so older trays keep reading it).
/// </summary>
public sealed record MemberProfile(string? Email = null)
{
    private static string FilePath => Path.Combine(WidgetPaths.Directory, "profile.json");

    public string DisplayName
    {
        get
        {
            var local = (Email ?? "").Split('@')[0];
            var parts = local.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? "You" : string.Join(' ', parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        }
    }

    public static MemberProfile Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<MemberProfile>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            WidgetPaths.EnsureDirectory();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch
        {
            // best effort
        }
    }
}
