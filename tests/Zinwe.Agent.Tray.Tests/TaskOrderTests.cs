using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>v1.6 (TASK-01, D2 / L1): open before done, newest created first; the Done chip latest done first.</summary>
public sealed class TaskOrderTests
{
    private const long Me = 4;
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.FromHours(5.5));

    private static TaskContext Ctx(bool own = false) => new(Me, "Ananya", "Ananya", T0.AddHours(3), Own: own);

    private static TaskItem Owner(long id, DateTimeOffset? created, string status = "seen", DateTimeOffset? due = null,
        DateTimeOffset? changed = null, IReadOnlyList<DeviceTaskPerson>? people = null) =>
        new(OwnerTasks.IdOf(id), new DeviceTask(id, "Task " + id, DueAt: due, Status: status, CreatedAt: created, StatusChangedAt: changed, People: people),
            Ctx(), null);

    private static TaskItem Own(int id, DateTimeOffset sent, DateTimeOffset? done = null)
    {
        var local = new MemberTask { Id = id, Title = "To-do " + id, Mine = true, SentAt = sent, DoneAt = done,
            Status = done is null ? MemberTaskStatus.New : MemberTaskStatus.Done };
        return new TaskItem(id, TrayModel.OwnToDevice(local), Ctx(own: true), local);
    }

    private static IEnumerable<string> Titles(IEnumerable<TaskItem> items) => items.Select(i => i.Task.Title);

    [Fact]
    public void Newest_created_comes_first_across_owner_tasks_and_own_to_dos()
    {
        var sent10 = Owner(31, T0);
        var todo1005 = Own(2, T0.AddMinutes(5));
        var sent1010 = Owner(32, T0.AddMinutes(10));
        Assert.Equal(["Task 32", "To-do 2", "Task 31"], Titles(TaskOrder.Open([sent10, todo1005, sent1010])));
    }

    [Fact]
    public void Due_time_no_longer_orders_the_list()
    {
        var dueSoonOld = Owner(40, T0.AddDays(-3), due: T0.AddHours(1));
        var noDateNew = Owner(41, T0); // no due date: no longer at the bottom
        Assert.Equal(["Task 41", "Task 40"], Titles(TaskOrder.Open([dueSoonOld, noDateNew])));
    }

    [Fact]
    public void Ties_go_to_the_later_id_and_a_missing_created_time_falls_back()
    {
        // Same send time: the later server id first.
        Assert.Equal(["Task 51", "Task 50"], Titles(TaskOrder.Open([Owner(50, T0), Owner(51, T0)])));
        // An old backend without created_at: those go below the dated ones, later id first.
        Assert.Equal(["Task 60", "Task 62", "Task 61"], Titles(TaskOrder.Open([Owner(61, null), Owner(60, T0), Owner(62, null)])));
        // An own to-do with no server time uses when it was made on this PC.
        var todo = Own(3, T0.AddMinutes(1));
        Assert.Equal(T0.AddMinutes(1), TaskOrder.CreatedOf(todo));
    }

    [Fact]
    public void Open_comes_before_done_inside_a_section()
    {
        var waitingForOk = Owner(70, T0.AddMinutes(30), status: "review"); // newest, but the member's part is done
        var myPartDone = Owner(71, T0.AddMinutes(20), status: "progress",
            people: [new(Me, "Priya Nair", "done", DoneAt: T0.AddMinutes(25)), new(6, "Emily Carter", "progress")]);
        var open = Owner(72, T0);
        Assert.True(TaskOrder.MemberDone(waitingForOk));
        Assert.True(TaskOrder.MemberDone(myPartDone));
        Assert.False(TaskOrder.MemberDone(open));
        Assert.Equal(["Task 72", "Task 70", "Task 71"], Titles(TaskOrder.Open([waitingForOk, myPartDone, open])));
    }

    [Fact]
    public void The_Done_chip_puts_the_latest_done_first()
    {
        // Contract tasks.md §6.1 rule 3: for a member, "done" is when they finished their part (people[].done_at), not
        // when the owner gave the OK. Done 9:00 and OK'd 15:00 goes below done 14:00 and OK'd 14:05.
        var doneEarlyOkLate = Owner(80, T0.AddDays(-5), status: "approved", changed: T0.AddHours(5),
            people: [new(Me, "Priya Nair", "done", DoneAt: T0.AddHours(-1))]);
        var doneLateOkSoon = Owner(81, T0.AddDays(-1), status: "approved", changed: T0.AddHours(4).AddMinutes(5),
            people: [new(Me, "Priya Nair", "done", DoneAt: T0.AddHours(4))]);
        var tickedBetween = Own(5, T0.AddDays(-2), done: T0.AddMinutes(90));
        Assert.Equal(["Task 81", "To-do 5", "Task 80"], Titles(TaskOrder.Done([doneEarlyOkLate, tickedBetween, doneLateOkSoon])));
        Assert.Equal(T0.AddHours(-1), TaskOrder.DoneOf(doneEarlyOkLate));
        Assert.Equal(T0.AddMinutes(90), TaskOrder.DoneOf(tickedBetween));
    }

    [Fact]
    public void A_task_the_member_never_finished_sorts_by_its_status_time()
    {
        // Cancelled by the owner before the member's done: no done_at, so the cancel time.
        var cancelled = Owner(85, T0, status: "cancelled", changed: T0.AddHours(3),
            people: [new(Me, "Priya Nair", "progress")]);
        var done = Owner(86, T0, status: "approved", changed: T0.AddHours(4), people: [new(Me, "Priya Nair", "done", DoneAt: T0.AddHours(2))]);
        Assert.Equal(T0.AddHours(3), TaskOrder.DoneOf(cancelled));
        Assert.Equal(["Task 85", "Task 86"], Titles(TaskOrder.Done([done, cancelled])));
    }

    [Fact]
    public void An_owner_task_without_a_status_time_uses_the_members_done_time()
    {
        var t = Owner(90, T0, status: "approved", people: [new(Me, "Priya Nair", "done", DoneAt: T0.AddMinutes(7))]);
        Assert.Equal(T0.AddMinutes(7), TaskOrder.DoneOf(t));
    }
}
