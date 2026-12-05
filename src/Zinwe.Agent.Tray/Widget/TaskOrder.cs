using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// v1.6 (TASK-01, decisions D2 / L1) · the order of the Tasks tab and Home's "Needs you" rows. Inside each section
/// (Needs you · Waiting): open before done, then newest created first. The Done chip: latest done first. Due time no
/// longer orders the list (the Late / Today markers stay on the cards); Home's focus card keeps its own rule. Pure.
/// </summary>
public static class TaskOrder
{
    /// <summary>When the task was made: the owner's send time, else (an old backend, an own to-do) the to-do's.</summary>
    public static DateTimeOffset CreatedOf(TaskItem i) => i.Task.CreatedAt ?? i.Local?.SentAt ?? DateTimeOffset.MinValue;

    /// <summary>
    /// When the task was done for this member (contract tasks.md §6.1 rule 3, the same as <c>order=newest</c>): an
    /// owner's task when this member finished their part (<c>people[].done_at</c>), else when its last status came (the
    /// OK, or the cancel); an own to-do when it was ticked.
    /// </summary>
    public static DateTimeOffset DoneOf(TaskItem i) =>
        (i.Own ? i.Local?.DoneAt ?? i.Task.StatusChangedAt : MyPart(i)?.DoneAt ?? i.Task.StatusChangedAt ?? i.Local?.DoneAt)
        ?? DateTimeOffset.MinValue;

    /// <summary>
    /// The member's part is done but the task isn't finished: waiting for the owner's OK (review), or a team task where
    /// they are done and others are not. Sorts below the open ones of its section.
    /// </summary>
    public static bool MemberDone(TaskItem i) =>
        !TeamTaskEngine.IsFinished(i.Task)
        && (TeamTaskEngine.StatusOf(i.Task) == "review" || string.Equals(MyPart(i)?.State, "done", StringComparison.OrdinalIgnoreCase));

    /// <summary>Ties: the later id first (the server's id for an owner's task, the to-do's for an own one).</summary>
    private static long IdOf(TaskItem i) => i.Own ? i.Local?.Id ?? i.Key : i.Task.Id;

    /// <summary>A section's rows: open before done, newest created first, then the later id.</summary>
    public static IReadOnlyList<TaskItem> Open(IEnumerable<TaskItem> items) =>
        [.. items.OrderBy(i => MemberDone(i)).ThenByDescending(CreatedOf).ThenByDescending(IdOf)];

    /// <summary>The Done chip: latest done first, then newest created, then the later id.</summary>
    public static IReadOnlyList<TaskItem> Done(IEnumerable<TaskItem> items) =>
        [.. items.OrderByDescending(DoneOf).ThenByDescending(CreatedOf).ThenByDescending(IdOf)];

    private static Zinwe.Agent.Core.Backend.DeviceTaskPerson? MyPart(TaskItem i) =>
        TeamTaskEngine.Me(i.Task, i.Ctx) is { } me ? i.Task.People?.FirstOrDefault(p => p.MemberId == me) : null;
}
