using System.Globalization;
using System.IO;
using System.Text.Json;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// The owner's tasks from the server (FR-20 v2) as the Tasks tab shows them. Pure, so it's unit-tested:
/// <list type="bullet">
/// <item><see cref="ToMemberTask"/> maps the wire task (status, due, priority, steps, help note, activity);</item>
/// <item><see cref="Overlay"/> applies the member's actions that the agent hasn't confirmed yet, so a tap shows at
///   once (optimistic) and the next sync confirms - or quietly puts back - what the server really holds.</item>
/// </list>
/// </summary>
public static class OwnerTasks
{
    /// <summary>Owner's tasks use negative ids in the tray, so they never collide with the own to-dos' 1, 2, 3 ….</summary>
    public static int IdOf(long remoteId) => remoteId is > 0 and <= int.MaxValue ? -(int)remoteId : int.MinValue + 1;

    /// <summary>The server status → the member's status, and whether it's still unopened (NEW).</summary>
    public static (MemberTaskStatus Status, bool IsNew) StatusOf(string? status) => (status ?? "").ToLowerInvariant() switch
    {
        "sent" => (MemberTaskStatus.New, true),
        "seen" => (MemberTaskStatus.New, false),
        "accepted" => (MemberTaskStatus.Confirmed, false),
        "progress" => (MemberTaskStatus.Progress, false),
        "help" => (MemberTaskStatus.Help, false),
        "cantdo" => (MemberTaskStatus.Cant, false),
        "review" => (MemberTaskStatus.Review, false),
        "approved" => (MemberTaskStatus.Approved, false),
        "cancelled" or "canceled" => (MemberTaskStatus.Cancelled, false),
        _ => (MemberTaskStatus.New, false),
    };

    public static MemberTask ToMemberTask(DeviceTask d, string ownerFirst, DateTimeOffset now, bool queued = false)
    {
        var (status, isNew) = StatusOf(d.Status);
        var (due, key, date) = DueOf(d.DueAt, now);
        var activity = d.Activity ?? [];
        var notes = activity
            .Where(a => !string.IsNullOrWhiteSpace(a.Note) && CarriesWords(a.Action))
            .Select(a => new TaskNote(IsMember(a.By) ? "You" : ownerFirst, a.Note!.Trim()))
            .ToList();
        if (status == MemberTaskStatus.Help && !string.IsNullOrWhiteSpace(d.HelpNote) && !notes.Any(n => n.Text == d.HelpNote.Trim()))
        {
            notes.Add(new TaskNote("You", d.HelpNote.Trim()));
        }
        return new MemberTask
        {
            Id = IdOf(d.Id),
            RemoteId = d.Id,
            Title = d.Title,
            Details = (d.Note ?? "").Trim(),
            Due = due,
            DueKey = key,
            DueAt = d.DueAt,
            DueDate = date,
            High = string.Equals(d.Priority, "high", StringComparison.OrdinalIgnoreCase),
            // The contract's flow: the member confirms (accept) before starting; done waits for the owner's OK.
            Confirm = (d.Status ?? "") is "sent" or "seen",
            NeedsOk = true,
            IsNew = isNew,
            Status = status,
            Steps = [.. (d.Steps ?? []).Select(s => new TaskStep(s.Title, s.Done, s.Id))],
            Notes = notes,
            Activity = [.. activity.OrderBy(a => a.At).Select(a => new TaskActivityLine(a.At, Describe(a, ownerFirst)))],
            SentAt = d.CreatedAt ?? d.UpdatedAt ?? now,
            Queued = queued,
            DoneAt = status is MemberTaskStatus.Review or MemberTaskStatus.Approved or MemberTaskStatus.Cancelled
                ? activity.Where(a => IsClosing(a.Action)).Select(a => (DateTimeOffset?)a.At).Max() ?? d.StatusChangedAt ?? d.UpdatedAt
                : null,
        };
    }

    /// <summary>History lines that tick a task off: the member's done, the owner's approval or cancel.</summary>
    private static bool IsClosing(string? action) => (action ?? "").ToLowerInvariant() is
        "done" or "review" or "approved" or "approve" or "cancelled" or "cancel";

    /// <summary>"Today, 4:00 PM", "Tomorrow", "Fri 30 Oct", "No due date" + the key the filters and sorting use.</summary>
    public static (string Label, DueKey Key, DateOnly? Date) DueOf(DateTimeOffset? dueAt, DateTimeOffset now)
    {
        if (dueAt is not { } at)
        {
            return ("No due date", DueKey.Later, null);
        }
        var local = at.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var day = local.Date;
        // A due date without a time (midnight, or the end of the day) reads without one.
        var time = local.TimeOfDay is { TotalMinutes: 0 } || local.TimeOfDay >= new TimeSpan(23, 59, 0)
            ? "" : ", " + local.ToString("h:mm tt", CultureInfo.CurrentCulture);
        if (day < today)
        {
            return (local.ToString("ddd d MMM", CultureInfo.CurrentCulture), DueKey.Overdue, DateOnly.FromDateTime(day));
        }
        if (day == today)
        {
            return ("Today" + time, DueKey.Today, DateOnly.FromDateTime(day));
        }
        if (day == today.AddDays(1))
        {
            return ("Tomorrow" + time, DueKey.Tomorrow, DateOnly.FromDateTime(day));
        }
        return (local.ToString("ddd d MMM", CultureInfo.CurrentCulture), DueKey.Later, DateOnly.FromDateTime(day));
    }

    /// <summary>
    /// Activity whose note is words someone wrote (a question, a note, the owner's comment) - shown as a note on the
    /// card. Step ticks carry the step's title and "edited" the changed fields: those are history, not notes.
    /// </summary>
    private static bool CarriesWords(string? action) => (action ?? "").ToLowerInvariant() is
        "help" or "note" or "done" or "approved" or "approve" or "reopened" or "reopen" or "cancelled" or "cancel" or "nudged" or "nudge";

    /// <summary>One history line in plain words (activity names from the backend, 15-api-reference "Tasks (FR-20 v2)").</summary>
    public static string Describe(DeviceTaskActivity a, string ownerFirst)
    {
        var member = IsMember(a.By);
        var who = member ? "You" : ownerFirst;
        var step = string.IsNullOrWhiteSpace(a.Note) ? "a step" : "“" + a.Note.Trim() + "”";
        return (a.Action ?? "").ToLowerInvariant() switch
        {
            "created" or "create" or "sent" => $"{ownerFirst} sent it",
            "seen" => "You opened it",
            "accept" or "accepted" => "You confirmed it",
            "start" or "started" or "progress" => member ? WhoMember(a, "started it") : $"{ownerFirst} moved it to in progress",
            "help" => member ? WhoMember(a, "asked for help") : $"{ownerFirst} asked for help",
            "cantdo" => WhoMember(a, "said they can’t do it").Replace("You said they", "You said you", StringComparison.Ordinal),
            "tick" or "ticked" => $"{WhoMember(a, "")}ticked {step}".Replace("  ", " ", StringComparison.Ordinal),
            "untick" or "unticked" => $"{WhoMember(a, "")}unticked {step}".Replace("  ", " ", StringComparison.Ordinal),
            "finish" or "finished" => WhoMember(a, "finished their part").Replace("You finished their", "You finished your", StringComparison.Ordinal),
            "took" or "take" => WhoMember(a, "took it"),
            "reply" or "replied" => $"{ownerFirst} replied",
            "reassign" or "reassigned" or "moved" => $"{ownerFirst} moved it",
            "due_moved" => $"{ownerFirst} moved the due date",
            "restored" or "restore" => $"{ownerFirst} restored it",
            "done" or "review" => "You marked it done",
            "step_done" => member ? $"{WhoMember(a, "")}ticked {step}" : $"{who} ticked {step}",
            "step_undone" => $"{who} unticked {step}",
            "note" => $"{who} added a note",
            "approve" or "approved" => $"{ownerFirst} approved it",
            "reopen" or "reopened" => $"{ownerFirst} reopened it",
            "cancel" or "cancelled" => $"{ownerFirst} cancelled it",
            "nudge" or "nudged" => $"{ownerFirst} sent a reminder",
            // v1.6 (TASK-03): an undo, its note the move it took back.
            "undo" or "undone" => member ? WhoMember(a, "undid Done") : $"{ownerFirst} undid {Undid(a.Note)}",
            "edit" or "edited" or "update" or "updated" => $"{ownerFirst} changed it",
            var other when other.Length > 0 => $"{who}: {other.Replace('_', ' ')}",
            _ => member ? "You updated it" : $"{ownerFirst} updated it",
        };
    }

    private static string Undid(string? action) => (action ?? "").ToLowerInvariant() switch
    {
        "approved" or "approve" => "the OK",
        "reopened" or "reopen" => "the reopen",
        "cancelled" or "cancel" => "the cancel",
        _ => "a change",
    };

    /// <summary>"You started it" / "Karan started it" for a member's line (v1.4 names which member when the backend says).</summary>
    private static string WhoMember(DeviceTaskActivity a, string what)
    {
        var who = a.MemberName is { Length: > 0 } n && a.MemberId is not null && !IsMeLine(a) ? n.Split(' ')[0] : "You";
        return what.Length == 0 ? who + " " : who + " " + what;
    }

    /// <summary>The tray sets this to the member's id so v1.4 lines by teammates read with their name.</summary>
    public static long? MeId { get; set; }

    private static bool IsMeLine(DeviceTaskActivity a) => MeId is { } me && a.MemberId == me;

    /// <summary>The activity name the backend records for a member action (so a queued line and the server's match).</summary>
    public static string ActivityName(OutboxReply a) => a.Action switch
    {
        TaskActions.Accept => "accepted",
        TaskActions.Start => "started",
        TaskActions.Tick => "step_done",
        TaskActions.Untick => "step_undone",
        TaskActions.Finish => "finished",
        TaskActions.Undo => "undone",
        TaskActions.Note when a.StepId is not null => a.StepDone == false ? "step_undone" : "step_done",
        _ => a.Action ?? "",
    };

    private static bool IsMember(string? by) => string.Equals(by, "member", StringComparison.OrdinalIgnoreCase);

    // ---- The member's actions, shown before the server confirms them ------------------------------------------

    /// <summary>
    /// The server's tasks with the member's not-yet-confirmed actions applied, in the order they were made.
    /// <paramref name="befores"/> (v1.6): for a queued undo (by its outbox id), the task as it was before the done it
    /// takes back, so the undo shows at once exactly as the server will restore it.
    /// </summary>
    public static IReadOnlyList<DeviceTask> Overlay(IReadOnlyList<DeviceTask> tasks, IEnumerable<OutboxReply> actions,
        IReadOnlyDictionary<string, DeviceTask>? befores = null)
    {
        var byTask = actions.Where(a => a.IsTaskAction && a.TaskId is not null)
            .OrderBy(a => a.CreatedAtUtc)
            .GroupBy(a => a.TaskId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        if (byTask.Count == 0)
        {
            return tasks;
        }
        return [.. tasks.Select(t => byTask.TryGetValue(t.Id, out var list) ? list.Aggregate(t, (x, a) => Apply(x, a, befores)) : t)];
    }

    /// <summary>One member action on a task, as the server will apply it (contract FR-20 v2).</summary>
    public static DeviceTask Apply(DeviceTask t, OutboxReply a) => Apply(t, a, null);

    /// <summary>One member action on a task; a v1.6 undo puts back <paramref name="befores"/>' copy when there is one.</summary>
    public static DeviceTask Apply(DeviceTask t, OutboxReply a, IReadOnlyDictionary<string, DeviceTask>? befores)
    {
        var note = string.IsNullOrWhiteSpace(a.Body) ? null : a.Body.Trim();
        var status = t.Status;
        var steps = t.Steps;
        var helpNote = t.HelpNote;
        switch (a.Action)
        {
            case TaskActions.Seen:
                status = status == "sent" ? "seen" : status;
                break;
            case TaskActions.Accept:
                status = status is "sent" or "seen" ? "accepted" : status;
                break;
            case TaskActions.Start:
                status = status is "approved" or "cancelled" ? status : "progress";
                break;
            case TaskActions.Help:
                status = status is "approved" or "cancelled" ? status : "help";
                helpNote = note ?? helpNote;
                break;
            case TaskActions.Done when t.People is not { Count: > 1 }:
                status = status is "approved" or "cancelled" ? status : "review";
                break;
            case TaskActions.Note when a.StepId is { } stepId:
                steps = [.. (steps ?? []).Select(s => s.Id == stepId ? s with { Done = a.StepDone ?? !s.Done } : s)];
                break;
            // v1.4 team tasks
            case TaskActions.Tick when a.StepId is { } tick:
                steps = [.. (steps ?? []).Select(s => s.Id == tick ? s with { Done = true, DoneById = MeId ?? s.DoneById, DoneAt = a.CreatedAtUtc } : s)];
                status = status is "sent" or "seen" or "accepted" ? "progress" : status;
                if ((steps ?? []).Count > 0 && steps!.All(s => s.Done) && status is not ("approved" or "cancelled"))
                {
                    status = "review";
                }
                break;
            case TaskActions.Untick when a.StepId is { } untick:
                steps = [.. (steps ?? []).Select(s => s.Id == untick ? s with { Done = false, DoneById = null, DoneAt = null } : s)];
                status = status == "review" ? "progress" : status;
                break;
            case TaskActions.Cantdo:
                status = status is "approved" or "cancelled" ? status : "cantdo";
                t = t with { CantdoNote = note ?? t.CantdoNote, People = Mark(t.People, "cantdo") };
                break;
            // v1.6 (TASK-03): the member's done taken back. With the task as it was before it: that, exactly (status,
            // steps, people); without (the tray restarted since): back to work, their part open again.
            case TaskActions.Undo:
                if (befores is not null && befores.TryGetValue(a.Id, out var b))
                {
                    status = b.Status;
                    steps = b.Steps;
                    helpNote = b.HelpNote;
                    t = t with { People = b.People, Me = b.Me, CantdoNote = b.CantdoNote, StatusChangedAt = b.StatusChangedAt };
                }
                else if (status == "review")
                {
                    status = "progress";
                    t = t with { People = Mark(t.People, "progress") };
                }
                else if (MeId is { } undoer && t.People?.FirstOrDefault(p => p.MemberId == undoer) is { State: "done" })
                {
                    t = t with { People = Mark(t.People, "progress") }; // L29: their finished part, open again
                }
                t = t with { MyUndo = null };
                break;
            // A "done" on a team task is the server's "finish" (work_tasks: action in ("finish", "done")): this member's
            // part; the task waits for the OK only when everyone is done.
            case TaskActions.Done when t.People is { Count: > 1 }:
            case TaskActions.Finish:
                var people = Mark(t.People, "done");
                t = t with { People = people };
                if (status is not ("approved" or "cancelled") && (people is null || people.All(p => p.State == "done")))
                {
                    status = "review";
                }
                break;
        }
        if (a.Action == TaskActions.Start && t.People is { Count: > 1 } everyone && string.Equals(t.Mode, "any", StringComparison.OrdinalIgnoreCase)
            && MeId is { } meId && everyone.Any(p => p.MemberId == meId))
        {
            // "Any one of them": the first to start takes it, the others no longer see it.
            t = t with { People = [.. everyone.Where(p => p.MemberId == meId)], Mode = "all" };
        }
        if (a.Action == TaskActions.Start && t.Me is { Restart: true } me14)
        {
            t = t with { Me = me14 with { Restart = false } }; // "Start again" pressed
        }
        if (a.Action is TaskActions.Start or TaskActions.Help && t.People is not null)
        {
            t = t with { People = Mark(t.People, a.Action == TaskActions.Help ? "help" : "progress") };
        }
        var activity = t.Activity ?? [];
        // Once the server has the line (same action and note, made around then), don't show it twice.
        if (!ServerHas(t, a) && a.Action != TaskActions.Seen)
        {
            activity = [.. activity, new DeviceTaskActivity(a.CreatedAtUtc, "member", ActivityName(a), NoteOf(t, a))];
        }
        return t with { Status = status, Steps = steps, HelpNote = helpNote, Activity = activity };
    }

    /// <summary>This member's line on a v1.4 task set to <paramref name="state"/> (the others as they are).</summary>
    private static IReadOnlyList<DeviceTaskPerson>? Mark(IReadOnlyList<DeviceTaskPerson>? people, string state) =>
        people is null || MeId is not { } me ? people : [.. people.Select(p => p.MemberId == me ? p with { State = state } : p)];

    /// <summary>How far the server's clock and this PC's may differ when matching a queued action to its history line.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After this long past the action (by the snapshot's own clock) an action the snapshot still doesn't show is let go:
    /// the backend refused it, or the owner's later move replaced it. Long enough for several sync rounds.
    /// </summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(3);

    /// <summary>The note the server records with an action: a step tick notes the step's title.</summary>
    private static string? NoteOf(DeviceTask t, OutboxReply a) =>
        a.StepId is { } sid ? (t.Steps ?? []).FirstOrDefault(x => x.Id == sid)?.Title ?? Trimmed(a.Body) : Trimmed(a.Body);

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The task's history already has this action: same name and note, made around then.</summary>
    public static bool ServerHas(DeviceTask t, OutboxReply a)
    {
        if (a.Action == TaskActions.Undo)
        {
            // The server notes the move it undid ("finished"), which the tray doesn't know: the name and time are enough.
            return (t.Activity ?? []).Any(x => IsMember(x.By) && x.Action == "undone" && x.At >= a.CreatedAtUtc - Skew
                && (MeId is not { } me || x.MemberId is null || x.MemberId == me));
        }
        var name = ActivityName(a);
        var note = NoteOf(t, a) ?? "";
        return (t.Activity ?? []).Any(x => IsMember(x.By) && x.Action == name && (x.Note ?? "") == note && x.At >= a.CreatedAtUtc - Skew);
    }

    /// <summary>
    /// The snapshot already shows what the action did: its history line is there, the status has reached (or gone past)
    /// where the action takes it, or the owner moved the task on after it. Only then may the tray stop applying it.
    /// </summary>
    public static bool Reflected(DeviceTask t, OutboxReply a)
    {
        if (ServerHas(t, a))
        {
            return true;
        }
        if ((t.Activity ?? []).Any(x => !IsMember(x.By) && x.At >= a.CreatedAtUtc - Skew && x.Action is not ("created" or "create" or "sent")))
        {
            return true; // the owner acted since: their move is the truth now
        }
        return a.Action switch
        {
            TaskActions.Seen => t.Status != "sent",
            TaskActions.Accept => t.Status is not ("sent" or "seen"),
            TaskActions.Start => t.Status is not ("sent" or "seen" or "accepted") && !Zinwe.Agent.Core.Tasks.TeamTaskEngine.Reopened(t,
                new Zinwe.Agent.Core.Tasks.TaskContext(MeId, "", "", a.CreatedAtUtc)),
            TaskActions.Help => t.Status is "help" or "approved" or "cancelled",
            TaskActions.Cantdo => t.Status is "cantdo" or "approved" or "cancelled",
            TaskActions.Done or TaskActions.Finish => t.Status is "review" or "approved" or "cancelled"
                || (MeId is { } me && t.People?.FirstOrDefault(p => p.MemberId == me) is { } mine && (mine.State == "done" || mine.DoneAt is not null)),
            TaskActions.Tick or TaskActions.Untick when a.StepId is { } sid => (t.Steps ?? []).FirstOrDefault(s => s.Id == sid) is not { } st
                || st.Done == (a.Action == TaskActions.Tick),
            TaskActions.Note when a.StepId is { } stepId => (t.Steps ?? []).FirstOrDefault(s => s.Id == stepId) is not { } step
                || a.StepDone is { } done && step.Done == done,
            _ => false,
        };
    }

    /// <summary>
    /// Which of the member's actions the tray keeps applying over <paramref name="snapshot"/> (FR-20 v2, F-16). An action
    /// stays until the snapshot shows it: while it waits in the outbox, and after the agent posted it but before a
    /// snapshot that reflects it arrived. Going by the snapshot's time alone let a tick flip back for a round when the
    /// agent's answer carried no task, or the list was fetched before the action landed. Dropped when its task left the
    /// list, or <see cref="GiveUpAfter"/> passed without it showing (refused).
    /// </summary>
    public static IReadOnlyList<OutboxReply> Retire(IReadOnlyList<OutboxReply> actions, IReadOnlySet<string> waiting, TasksReply? snapshot)
    {
        if (snapshot?.Tasks is not { } tasks)
        {
            return actions;
        }
        var byId = tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        return [.. actions.Where(a =>
            waiting.Contains(a.Id)
            || (a.TaskId is { } id && byId.TryGetValue(id, out var task) && !Reflected(task, a)
                && !(snapshot.SyncedAt is { } at && at - a.CreatedAtUtc > GiveUpAfter)))];
    }
}

/// <summary>
/// Task notices for the history and the Tasks badge (FR-20 v2): a new task from the owner, and what the owner did
/// since the member last looked (approved, reopened, cancelled, a reminder, a change). Pure; the marks it returns are
/// kept in task-seen.json so a restart doesn't repeat them.
/// </summary>
public static class TaskNotices
{
    public sealed record Notice(string Title, string Body, string Go, string Key, DateTimeOffset At);

    /// <param name="marks">Per task id, the time of the newest owner change already noticed; null = first run
    /// (then only tasks nobody opened yet are announced, not the whole history).</param>
    public static (IReadOnlyList<Notice> Notices, Dictionary<long, DateTimeOffset> Marks) Diff(
        IReadOnlyDictionary<long, DateTimeOffset>? marks, IReadOnlyList<DeviceTask> tasks, string ownerFirst, DateTimeOffset now)
    {
        var notices = new List<Notice>();
        var next = new Dictionary<long, DateTimeOffset>();
        foreach (var t in tasks)
        {
            var lastOwner = (t.Activity ?? []).Where(a => !string.Equals(a.By, "member", StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.At).LastOrDefault();
            var mark = lastOwner?.At ?? t.CreatedAt ?? now;
            next[t.Id] = mark;
            var go = "task:" + OwnerTasks.IdOf(t.Id).ToString(CultureInfo.InvariantCulture);
            var (due, _, _) = OwnerTasks.DueOf(t.DueAt, now);
            if (marks is null || !marks.TryGetValue(t.Id, out var seen))
            {
                // New to this PC: announce it unless it's already finished (or, on the first run, already opened).
                var open = t.Status is not ("approved" or "cancelled");
                if (open && (marks is not null || t.Status == "sent"))
                {
                    notices.Add(new Notice($"New task from {ownerFirst}", $"{t.Title} · due {Lower(due)}", go,
                        $"task-new:{t.Id}", t.CreatedAt ?? now));
                }
                continue;
            }
            if (lastOwner is not null && lastOwner.At > seen && IsAnnounced(lastOwner.Action))
            {
                notices.Add(new Notice(OwnerLine(lastOwner.Action, ownerFirst), t.Title, go,
                    $"task-owner:{t.Id}:{lastOwner.At.UtcTicks}", lastOwner.At));
            }
        }
        // Keep marks of tasks that dropped out of the list for a while (no repeat if they come back).
        if (marks is not null)
        {
            foreach (var (id, at) in marks)
            {
                next.TryAdd(id, at);
            }
        }
        return (notices, next);
    }

    private static string Lower(string due) => due == "No due date" ? "no date" : due;

    private static bool IsAnnounced(string? action) => (action ?? "").ToLowerInvariant() is not ("created" or "create" or "sent");


    /// <param name="ownerFirst">"Ananya", or "your admin" when the name isn't known (capitalised where it starts a line).</param>
    public static string OwnerLine(string? action, string ownerFirst) => Capital((action ?? "").ToLowerInvariant() switch
    {
        "approve" or "approved" => $"{ownerFirst} approved your task",
        "reopen" or "reopened" => $"{ownerFirst} reopened a task",
        "cancel" or "cancelled" => $"{ownerFirst} cancelled a task",
        "nudge" or "nudged" => $"Reminder from {ownerFirst}",
        "note" => $"{ownerFirst} added a note",
        "edit" or "edited" or "update" or "updated" => $"{ownerFirst} changed a task",
        _ => $"{ownerFirst} updated a task",
    });

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>task-seen.json: the marks <see cref="TaskNotices.Diff"/> works from (best effort, like the other widget files).</summary>
public sealed class TaskSeenStore(string? directory = null)
{
    private readonly string _path = Path.Combine(directory ?? WidgetPaths.Directory, "task-seen.json");

    /// <summary>Null when there's no file yet (the first run).</summary>
    public Dictionary<long, DateTimeOffset>? Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<long, DateTimeOffset>>(File.ReadAllText(_path)) : null;
        }
        catch
        {
            return null;
        }
    }

    public void Save(Dictionary<long, DateTimeOffset> marks)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(marks));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Best effort: at worst a notice shows again.
        }
    }
}
