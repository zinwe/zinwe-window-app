using System.Globalization;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// v1.6 (TASK-03, decision D1) · how long the member may still undo a done: "Done · Undo" for 3 s, then "Undo m:ss" on
/// the task for 5 minutes, then it locks. Pure but for its two clocks, so it's unit-tested with fake ones.
/// <list type="bullet">
/// <item>An owner's task: only on a backend that has undo (<see cref="DeviceTask.Rev"/> set), and only while it waits
///   for the owner's OK (a move to "review", as on the OK'd boards). While this PC's done is not on the server yet, the
///   window runs from the tick on this PC's monotonic clock (<see cref="Done"/>); once it is, the server's
///   <see cref="DeviceTask.MyUndo"/> says, counted down from when that answer arrived, never from its <c>until</c>
///   against this PC's clock. Both known: the shorter one.</item>
/// <item>An own to-do: its done time + 5 minutes on this PC's clock, the same clock the server's to-do lock reads.</item>
/// </list>
/// </summary>
public sealed class UndoWindows(Func<TimeSpan> monotonic, Func<DateTimeOffset> wall)
{
    /// <summary>One done made on this PC: when (monotonic), the outbox item that carries it, and the task before it.</summary>
    public sealed record Mark(TimeSpan At, string? OutboxId, DeviceTask? Before);

    private readonly Dictionary<long, Mark> _marks = [];
    private TimeSpan _snapshotAt;
    private double _snapshotAge;

    public static TimeSpan Window => TaskActions.UndoWindow;

    /// <summary>The clocks a test drives.</summary>
    internal Func<TimeSpan> Monotonic { get; set; } = monotonic;

    internal Func<DateTimeOffset> Wall { get; set; } = wall;

    /// <summary>True while any done made on this PC may still be undone (the window redraws each second).</summary>
    public bool AnyMarks => _marks.Count > 0;

    /// <summary>The member just finished an owner's task on this PC (<paramref name="outboxId"/>: the queued action).</summary>
    public void Done(long remoteId, string? outboxId, DeviceTask? before) => _marks[remoteId] = new(Monotonic(), outboxId, before);

    public Mark? MarkOf(long remoteId) => _marks.GetValueOrDefault(remoteId);

    /// <summary>Undone, or the task left the list: its window is over.</summary>
    public void Forget(long remoteId) => _marks.Remove(remoteId);

    /// <summary>
    /// A new task list arrived from the service; <paramref name="syncedAt"/> is when the service fetched it (this PC's
    /// clock): the <c>seconds_left</c> in it count down from then.
    /// </summary>
    public void Snapshot(DateTimeOffset? syncedAt)
    {
        _snapshotAt = Monotonic();
        _snapshotAge = syncedAt is { } at ? Math.Clamp((Wall() - at).TotalSeconds, 0, Window.TotalSeconds) : 0;
        foreach (var (id, mark) in _marks.ToList())
        {
            if (Monotonic() - mark.At >= Window)
            {
                _marks.Remove(id); // over: nothing left to count
            }
        }
    }

    /// <summary>
    /// Seconds left to undo an owner's task (0 = no Undo). <paramref name="t"/> is the task as the member sees it (their
    /// queued actions applied); <paramref name="doneOnServer"/> = the server has this PC's done (or there is none).
    /// </summary>
    public int LeftOwner(DeviceTask t, bool doneOnServer)
    {
        if (t.Rev is null || TeamTaskEngine.StatusOf(t) != "review")
        {
            return 0; // a backend without undo, or not (or no longer) waiting for the OK
        }
        double? local = _marks.TryGetValue(t.Id, out var mark) ? Window.TotalSeconds - (Monotonic() - mark.At).TotalSeconds : null;
        if (!doneOnServer)
        {
            return Whole(local ?? 0);
        }
        // Only the member's own "done" (the move to review) can come back here. A "finished" row on a review task means
        // the member finished only their part and a teammate's done then settled it: the server keeps "status" in that
        // row's snapshot, so its undo is always refused (409 undo_conflict). No button that can never work.
        if (t.MyUndo is not { SecondsLeft: > 0, Action: "done" } undo)
        {
            return 0; // the server says there is nothing to undo
        }
        var server = undo.SecondsLeft - _snapshotAge - (Monotonic() - _snapshotAt).TotalSeconds;
        return Whole(local is { } l ? Math.Min(l, server) : server);
    }

    /// <summary>Seconds left to undo an own to-do (0 = locked, or not done).</summary>
    public int LeftOwn(MemberTask t) =>
        TaskBoard.Finished(t) && t.Status != MemberTaskStatus.Cancelled && t.DoneAt is { } at ? Whole((at + Window - Wall()).TotalSeconds) : 0;

    private static int Whole(double seconds) => seconds <= 0 ? 0 : (int)Math.Ceiling(Math.Min(seconds, Window.TotalSeconds));

    /// <summary>"Undo 4:12".</summary>
    public static string Label(int seconds) =>
        "Undo " + (seconds / 60).ToString(CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);

    /// <summary>What Narrator reads: "Undo, 4 minutes 12 seconds left".</summary>
    public static string Aria(int seconds)
    {
        var (m, s) = (seconds / 60, seconds % 60);
        var parts = new List<string>();
        if (m > 0)
        {
            parts.Add(m + (m == 1 ? " minute" : " minutes"));
        }
        if (s > 0 || m == 0)
        {
            parts.Add(s + (s == 1 ? " second" : " seconds"));
        }
        return "Undo, " + string.Join(" ", parts) + " left";
    }

    /// <summary>The line under the Undo button (its help text): after the window, only the owner can reopen it.</summary>
    public static string Hint(string owner, bool own) => own
        ? "You can undo this for 5 minutes. After that, it stays done."
        : $"You can undo this for 5 minutes. After that, ask {owner} to reopen it.";

    /// <summary>The words when an Undo comes too late on this PC (the server's own sentence wins when it sends one).</summary>
    public static string Locked(string owner, bool own) => own
        ? "This to-do is locked. Done stays done after 5 minutes."
        : $"This task is locked. Ask {owner} to reopen it.";
}
