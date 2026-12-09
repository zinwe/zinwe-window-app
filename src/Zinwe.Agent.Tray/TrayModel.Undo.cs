using System.Diagnostics;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray;

/// <summary>
/// v1.6 (TASK-03, decision D1) · Undo replaces "done is final". A done goes to the server at once; the snack says
/// "Done · Undo" for 3 s, and the task shows "Undo m:ss" for 5 minutes (<see cref="UndoWindows"/>), then it locks.
/// Undo takes back a done still in the outbox (nothing is sent), else queues "undo" with the server's activity id. A
/// refused undo (past the 5 minutes, or the owner acted since) comes back marked in the outbox: the snack then says
/// what the server said, and the task shows as the server has it. Own to-dos: open again, the change synced as usual.
/// </summary>
public sealed partial class TrayModel
{
    private static readonly Stopwatch UndoClock = Stopwatch.StartNew();

    private readonly UndoWindows _undo = new(() => UndoClock.Elapsed, () => DateTimeOffset.Now);

    // For each queued undo (by its outbox id): the task as it was before the done it takes back (OwnerTasks.Overlay).
    private readonly Dictionary<string, DeviceTask> _undoBefore = new(StringComparer.Ordinal);

    // Own to-dos ticked in this run of the tray, as they were before the tick (status and steps come back on Undo).
    private readonly Dictionary<int, MemberTask> _ownBefore = [];

    // The tasks showing an Undo at the last tick: when that set changes (one locks), the views redraw.
    private string _undoShown = "";

    // Dones taken back from the outbox with nothing sent (by task id): when, and the task before the done. The service
    // may have read that done just before it was taken back and posted it anyway; if the server then shows it, the
    // undo goes up on its own (CatchLateDones), so the task never flips back to "waiting for the OK".
    private readonly Dictionary<long, (TimeSpan At, DeviceTask? Before)> _takenBack = [];

    /// <summary>The clocks a test drives (monotonic, wall).</summary>
    internal void UseUndoClockForTests(Func<TimeSpan> monotonic, Func<DateTimeOffset> wall)
    {
        _undo.Monotonic = monotonic;
        _undo.Wall = wall;
    }

    /// <summary>A test's own outbox (never the member's).</summary>
    internal void UseOutboxForTests(string dir) => _outbox = new MessageOutbox(dir);

    /// <summary>Seconds left to undo this task's done (0 = no Undo: open, locked, or a backend without undo).</summary>
    public int UndoLeft(TaskItem i)
    {
        if (i.Own)
        {
            return i.Local is { } own ? _undo.LeftOwn(own) : 0;
        }
        var mark = _undo.MarkOf(i.Task.Id);
        var onServer = mark?.OutboxId is not { } oid || _actions.All(a => a.Id != oid);
        return _undo.LeftOwner(i.Task, onServer);
    }

    /// <summary><see cref="UndoLeft(TaskItem)"/> by the tray's task key (the Undo button asks every second).</summary>
    public int UndoLeft(int key) => Item(key) is { } i ? UndoLeft(i) : 0;

    /// <summary>The words that go with an Undo on this task (its help text).</summary>
    public string UndoHint(TaskItem i) => UndoWindows.Hint(OwnerFirst, i.Own);

    /// <summary>The snack after a done: "Done · Undo", for 3 s.</summary>
    private void UndoToast(int key) =>
        ShowSnack("Done", [("Undo", () => UndoDone(key))], ttl: TimeSpan.FromSeconds(3), dot: true);

    /// <summary>
    /// An owner's task was just finished on this PC: its Undo window starts now. <paramref name="statusAfter"/> = the
    /// status with the queued done applied: "review" (it waits for the OK), or still at work when the member finished
    /// only their part of a team task (DECISIONS L29: "Undo m:ss" for that "finished" too). False: no Undo (a backend
    /// without undo, or the task is closed): the caller keeps the old words.
    /// </summary>
    private bool MarkDone(TaskItem before, OutboxReply? queued, string? statusAfter)
    {
        if (before.Own || queued is null || before.Task.Rev is null || statusAfter is null)
        {
            return false; // a backend without undo: the old words, no Undo
        }
        var part = statusAfter != "review";
        if (!UndoWindows.Fits(statusAfter, part))
        {
            return false; // approved or cancelled meanwhile: nothing the server would undo
        }
        _undo.Done(before.Task.Id, queued.Id, before.Task, part);
        return true;
    }

    /// <summary>Undo (the snack, the task's "Undo m:ss"): take the done back while the window is open.</summary>
    public void UndoDone(int key)
    {
        if (Item(key) is not { } item)
        {
            CloseSnack();
            return;
        }
        if (UndoLeft(item) <= 0)
        {
            ShowSnack(UndoWindows.Locked(OwnerFirstStart, item.Own), [("OK", CloseSnack)]);
            return;
        }
        if (item.Own && item.Local is { } own)
        {
            UndoOwn(own);
            return;
        }
        var id = item.Task.Id;
        var mark = _undo.MarkOf(id);
        _undo.Forget(id);
        if (mark?.OutboxId is { } oid && TryTakeBack(oid))
        {
            // Not sent yet: it never leaves this PC (unless the service had just read it: CatchLateDones).
            _actions.RemoveAll(a => a.Id == oid);
            _takenBack[id] = (_undo.Monotonic(), mark.Before);
            PendingInOutbox = [.. SafePendingActions().Where(a => a.TaskId is not null).Select(a => a.TaskId!.Value)];
        }
        else
        {
            try
            {
                var undo = _outbox.AppendTaskAction(id, TaskActions.Undo, undoOf: item.Task.MyUndo?.ActivityId);
                if (mark?.Before is { } before)
                {
                    _undoBefore[undo.Id] = before;
                }
                _actions.Add(undo);
                PendingInOutbox.Add(id);
            }
            catch (Exception)
            {
                ShowSnack("Couldn’t undo just now. Try again.", [("OK", CloseSnack)]);
                return;
            }
        }
        Snack = null;
        Raise();
    }

    private bool TryTakeBack(string outboxId)
    {
        try
        {
            return _outbox.TryRemove(outboxId);
        }
        catch (Exception)
        {
            return false; // the file is busy: send the undo instead
        }
    }

    /// <summary>An own to-do back to open: as it was before the tick when this run saw it, else with its steps as they are.</summary>
    private void UndoOwn(MemberTask t)
    {
        var before = _ownBefore.GetValueOrDefault(t.Id);
        _ownBefore.Remove(t.Id);
        var status = before is { } b && !TaskBoard.Ticked(b) ? b.Status
            : t.Steps.Any(s => s.Done) && !TaskBoard.AllStepsDone(t) ? MemberTaskStatus.Progress : MemberTaskStatus.New;
        var steps = before?.Steps ?? t.Steps;
        if (before is null && TaskBoard.AllStepsDone(t))
        {
            steps = [.. t.Steps.Select((s, i) => i == t.Steps.Count - 1 ? s with { Done = false } : s)]; // the last tick back
            status = steps.Any(s => s.Done) ? MemberTaskStatus.Progress : MemberTaskStatus.New;
        }
        SaveOwn(t with { Status = status, Steps = steps, DoneAt = null, IsNew = false, Queued = Offline || t.Queued });
        _holds.Remove(t.Id);
        Snack = null;
        Raise();
    }

    /// <summary>The service marks an undo the server refused: say what it said, and drop it (the task shows as it is now).</summary>
    internal void TakeRefusedUndos()
    {
        IReadOnlyList<OutboxReply> refused;
        try
        {
            refused = _outbox.RefusedTaskActions();
        }
        catch (Exception)
        {
            return;
        }
        foreach (var r in refused)
        {
            if (!TryTakeBack(r.Id))
            {
                continue; // another copy of the tray took it
            }
            _actions.RemoveAll(a => a.Id == r.Id);
            _undoBefore.Remove(r.Id);
            ShowSnack(r.Error is { Length: > 0 } said ? said : UndoWindows.Locked(OwnerFirstStart, own: false), [("OK", CloseSnack)]);
        }
    }

    /// <summary>A new task list from the service: the server's undo times count down from when it was fetched.</summary>
    private void UndoSnapshot(TasksReply reply)
    {
        _undo.Snapshot(reply.SyncedAt);
        CatchLateDones();
        foreach (var gone in _undoBefore.Keys.Where(k => _actions.All(a => a.Id != k)).ToList())
        {
            _undoBefore.Remove(gone); // the undo is on the server now
        }
    }

    /// <summary>
    /// A done taken back from the outbox that reached the server all the same (the service had read it a moment before):
    /// the list shows the task waiting for the OK with this member's own done still undoable. Queue its undo now, as the
    /// member asked, with the task shown as before the done. Kept for the 5-minute window, then dropped.
    /// </summary>
    internal void CatchLateDones()
    {
        if (_takenBack.Count == 0)
        {
            return;
        }
        foreach (var (id, back) in _takenBack.ToList())
        {
            var task = _remote?.Tasks?.FirstOrDefault(t => t.Id == id);
            if (_undo.Monotonic() - back.At >= UndoWindows.Window || task is null)
            {
                _takenBack.Remove(id); // too late to undo, or the task left the list
                continue;
            }
            if (task.Rev is null || task.MyUndo is not { SecondsLeft: > 0 } late || !UndoWindows.ServerFits(task, late))
            {
                continue; // the done is not there (yet). (Any new action on the task drops the entry: Act, ActRemote.)
            }
            _takenBack.Remove(id);
            try
            {
                var undo = _outbox.AppendTaskAction(id, TaskActions.Undo, undoOf: late.ActivityId);
                if (back.Before is { } before)
                {
                    _undoBefore[undo.Id] = before;
                }
                _actions.Add(undo);
                PendingInOutbox.Add(id);
            }
            catch (Exception)
            {
                // The file was busy: the task shows as the server has it, with its own Undo.
            }
        }
    }

    /// <summary>Every second: true when a task's Undo just appeared or locked (the views then redraw once).</summary>
    private bool UndoTick()
    {
        var any = _undo.AnyMarks || (_remote?.Tasks?.Any(t => t.MyUndo is not null) ?? false) || _ownBefore.Count > 0
            || _undoShown.Length > 0 || Tasks.Load().Any(t => t.Mine && t.DoneAt is { } at && _undo.Wall() - at < UndoWindows.Window);
        if (!any)
        {
            return false;
        }
        var shown = string.Join(",", TaskItems.Where(i => UndoLeft(i) > 0).Select(i => i.Key));
        if (shown == _undoShown)
        {
            return false;
        }
        _undoShown = shown;
        return true;
    }
}
