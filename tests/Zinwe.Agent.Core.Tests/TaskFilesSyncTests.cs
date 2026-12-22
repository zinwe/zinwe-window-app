using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.7 · TASK-07 + L74(3): a task's files come from <c>/api/tasks/</c> (the legacy routes carry none), read in full once
/// and then only what changed since the answer's <c>server_time</c> (C31/C33: <c>changed_since</c>, tombstones, rev
/// dedupe, 400 after 90 days = load everything again).
/// </summary>
public sealed class TaskFilesSyncTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string TasksPath = "/api/tasks/";

    private readonly TempDir _dir = new();
    private readonly FakeBackend _backend = new();
    private DateTimeOffset _now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private static string File(string id, string name, bool mine = false) => $$"""
        {"id": "{{id}}", "name": "{{name}}", "size": 250880, "mime": "application/pdf", "kind": "document",
         "sender": {"name": "Ananya Rao", "first_name": "Ananya"}, "mine": {{(mine ? "true" : "false")}}, "available": true,
         "state": "ok", "created_at": "2026-12-10T09:00:00Z", "added_by": "owner", "by_member_id": null}
        """;

    private static string Own(long rev, params string[] files) => $$"""
        {"id": 812, "rev": {{rev}}, "kind": "personal", "client_id": "{{Id}}", "priority": "high", "note": "",
         "due": null, "visibility": "private", "attachments": [{{string.Join(",", files)}}]}
        """;

    private static string Page(string rows, string time = "2026-12-10T10:00:00Z") =>
        $$"""{"results": [{{rows}}], "next_cursor": null, "server_time": "{{time}}"}""";

    private static readonly string TodoList = $$"""
        {"member_id": 7, "todos": [{"id": 812, "client_id": "{{Id}}", "title": "Send the GST invoice", "due_date": null,
         "steps": [], "status": "open", "updated_at": "2026-12-10T09:00:00Z", "deleted": false}]}
        """;

    private TodoSync Todos() => new(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TodoSync>.Instance, null, () => _now);

    private List<SeenRequest> TaskGets() => [.. _backend.Requests.Where(r => r.Method == HttpMethod.Get && r.Path == TasksPath)];

    [Fact]
    public async Task Own_task_files_load_in_full_then_only_what_changed_since_the_server_time()
    {
        var answers = new Queue<HttpResponseMessage>([
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(3, File("f1", "PO.pdf")))),
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(4, File("f1", "PO.pdf"), File("f2", "Quote.pdf", mine: true)), "2026-12-10T10:05:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(2), "2026-12-10T10:10:00Z")), // older rev: ignored
        ]);
        _backend.Respond = r => r.Path == TasksPath ? answers.Dequeue() : FakeBackend.Json(HttpStatusCode.OK, TodoList);
        var sync = Todos();

        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal("PO.pdf", sync.Snapshot.Todos!.Single().Attachments!.Single().Name);
        Assert.Equal((812L, (long?)null), (sync.ServerIdOf(Id), sync.ServerIdOf("other"))); // files for an own task go to this id

        _now += TodoSync.ExtrasEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        var files = sync.Snapshot.Todos!.Single().Attachments!;
        Assert.Equal(["PO.pdf", "Quote.pdf"], files.Select(f => f.Name));
        Assert.True(files[1].Mine);
        Assert.Equal("Ananya", files[0].SenderFirst);

        _now += TodoSync.ExtrasEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(2, sync.Snapshot.Todos!.Single().Attachments!.Count);

        var gets = TaskGets();
        Assert.Equal("?scope=personal&status=all&limit=300", gets[0].Query);
        Assert.Equal("?scope=personal&status=all&limit=300&changed_since=2026-12-10T10%3A00%3A00.000000Z", gets[1].Query);
        Assert.EndsWith("changed_since=2026-12-10T10%3A05%3A00.000000Z", gets[2].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_changed_since_loads_everything_again_and_a_tombstone_drops_the_task()
    {
        var answers = new Queue<HttpResponseMessage>([
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(3, File("f1", "PO.pdf")))),
            FakeBackend.Json(HttpStatusCode.BadRequest, """{"changed_since": ["Too old: load everything again."]}"""),
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(5, File("f3", "New.pdf")), "2026-12-10T10:06:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page("""{"id": 812, "rev": 6, "kind": "personal", "removed": true, "reason": "deleted", "updated_at": "2026-12-10T10:09:00Z"}""")),
        ]);
        _backend.Respond = r => r.Path == TasksPath ? answers.Dequeue() : FakeBackend.Json(HttpStatusCode.OK, TodoList);
        var sync = Todos();

        await sync.SyncAsync("tok", CancellationToken.None);
        _now += TodoSync.ExtrasEvery;
        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Equal("New.pdf", sync.Snapshot.Todos!.Single().Attachments!.Single().Name);
        var gets = TaskGets();
        Assert.Contains("changed_since=", gets[1].Query, StringComparison.Ordinal);
        Assert.DoesNotContain("changed_since=", gets[2].Query, StringComparison.Ordinal);

        _now += TodoSync.ExtrasEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Null(sync.Snapshot.Todos!.Single().Attachments); // the task API no longer has it: the legacy row shows as is
        Assert.Contains("changed_since=2026-12-10T10%3A06%3A00", TaskGets()[3].Query, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_keeps_unchanged_tasks_drops_deleted_ones_and_ignores_older_revs()
    {
        static TaskListRow Row(long id, long rev, string clientId, bool removed = false, bool deleted = false) =>
            new(id, rev, removed, deleted, removed ? null : new OwnTaskExtras(id, clientId, "normal", null, "r" + rev, "private", null, Rev: rev), null);

        var held = TodoSync.MergeExtras(null, [Row(1, 4, "a"), Row(2, 1, "b"), Row(3, 1, "c")]);
        var next = TodoSync.MergeExtras(held, [Row(1, 3, "a"), Row(2, 2, "b", deleted: true), Row(3, 2, "", removed: true), Row(4, 1, "d")]);

        Assert.Equal(["a", "d"], next.Keys.Order());
        Assert.Equal("r4", next["a"].Note); // rev 3 < 4: old news
        Assert.Equal(3, held.Count); // the held map is never changed in place
    }

    [Fact]
    public async Task Assigned_task_files_ride_on_the_legacy_list_and_survive_an_action_answer()
    {
        const string legacy = """
            [{"id": 41, "title": "Book the meeting room", "status": "sent", "updated_at": "2026-12-10T09:00:00Z"}]
            """;
        var assigned = Page("""{"id": 41, "rev": 2, "kind": "assigned", "attachments": [""" + File("f9", "Plan.pdf") + "]}");
        var taskGets = 0;
        _backend.Respond = r => r.Path == TasksPath
            ? (++taskGets == 1 ? FakeBackend.Json(HttpStatusCode.OK, assigned) : FakeBackend.Json(HttpStatusCode.OK, Page("", "2026-12-10T10:01:00Z")))
            : r.Method == HttpMethod.Post
                ? FakeBackend.Json(HttpStatusCode.OK, """{"id": 41, "title": "Book the meeting room", "status": "progress"}""")
                : FakeBackend.Json(HttpStatusCode.OK, legacy);
        var outbox = new MessageOutbox(_dir.Path);
        var sync = new TaskSync(_backend.Client(), outbox, NullLogger<TaskSync>.Instance, null, () => _now);

        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal("Plan.pdf", sync.Snapshot.Tasks!.Single().Attachments!.Single().Name);

        // Same list, nothing wanted, before FilesEvery: no second files call.
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(1, taskGets);

        // A file went on a task here: the next round asks only for what changed, and keeps what it knew.
        sync.FilesChanged();
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(2, taskGets);
        Assert.Contains("scope=assigned", TaskGets()[1].Query, StringComparison.Ordinal);
        Assert.Contains("changed_since=", TaskGets()[1].Query, StringComparison.Ordinal);
        Assert.Equal("Plan.pdf", sync.Snapshot.Tasks!.Single().Attachments!.Single().Name);
    }

    [Fact]
    public async Task An_older_backend_without_the_task_api_keeps_the_legacy_list_and_asks_again_hourly()
    {
        const string legacy = """[{"id": 41, "title": "Book the meeting room", "status": "sent"}]""";
        _backend.Respond = r => r.Path == TasksPath ? FakeBackend.Json(HttpStatusCode.NotFound, "{}") : FakeBackend.Json(HttpStatusCode.OK, legacy);
        var sync = new TaskSync(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TaskSync>.Instance, null, () => _now);

        await sync.SyncAsync("tok", CancellationToken.None);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Single(TaskGets());
        Assert.Null(sync.Snapshot.Tasks!.Single().Attachments);

        _now += TodoSync.ApiRecheck;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(2, TaskGets().Count);
    }
    // ---- Review win-n4n6 (wave 10) finding 3: a delta walk alone never heals a missed row ----------------------------------

    [Fact]
    public async Task Own_tasks_read_while_the_plan_had_tasks_off_heal_by_a_full_read_once_the_list_has_an_unknown_task()
    {
        // Plan off: the task API answers results: [] with a server_time (views_tasks.py), so a delta walk would never
        // hear of the task again. The legacy list still has it: after MissingRecheck the whole list is read once more.
        var answers = new Queue<HttpResponseMessage>([
            FakeBackend.Json(HttpStatusCode.OK, Page("")),
            FakeBackend.Json(HttpStatusCode.OK, Page("", "2026-12-10T10:05:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page(Own(3, File("f1", "PO.pdf")), "2026-12-10T10:35:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page("", "2026-12-10T10:40:00Z")),
        ]);
        _backend.Respond = r => r.Path == TasksPath ? answers.Dequeue() : FakeBackend.Json(HttpStatusCode.OK, TodoList);
        var sync = Todos();

        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Null(sync.Snapshot.Todos!.Single().Attachments);
        _now += TodoSync.ExtrasEvery; // 10:05: too soon for another full read, a delta as before
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Contains("changed_since=", TaskGets()[1].Query, StringComparison.Ordinal);

        _now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) + TodoSync.MissingRecheck; // the plan is back on
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain("changed_since=", TaskGets()[2].Query, StringComparison.Ordinal);
        Assert.Equal("PO.pdf", sync.Snapshot.Todos!.Single().Attachments!.Single().Name);

        _now += TodoSync.ExtrasEvery; // known now: back to deltas
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Contains("changed_since=", TaskGets()[3].Query, StringComparison.Ordinal);
        Assert.Equal("PO.pdf", sync.Snapshot.Todos!.Single().Attachments!.Single().Name);
    }

    [Fact]
    public async Task Own_tasks_are_read_in_full_once_a_day_even_when_every_row_is_known()
    {
        var gets = 0;
        _backend.Respond = r => r.Path == TasksPath
            ? FakeBackend.Json(HttpStatusCode.OK, Page(Own(3 + gets++, File("f1", "PO.pdf"))))
            : FakeBackend.Json(HttpStatusCode.OK, TodoList);
        var sync = Todos();
        await sync.SyncAsync("tok", CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            _now += TodoSync.ExtrasEvery;
            await sync.SyncAsync("tok", CancellationToken.None);
        }
        Assert.All(TaskGets().Skip(1), g => Assert.Contains("changed_since=", g.Query, StringComparison.Ordinal));

        _now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) + TodoSync.FullEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain("changed_since=", TaskGets()[^1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Assigned_task_files_missed_while_off_heal_by_a_full_read_and_daily_anyway()
    {
        const string legacy = """
            [{"id": 41, "title": "Book the meeting room", "status": "sent", "updated_at": "2026-12-10T09:00:00Z"}]
            """;
        var answers = new Queue<HttpResponseMessage>([
            FakeBackend.Json(HttpStatusCode.OK, Page("")), // plan off: nothing, but a server_time
            FakeBackend.Json(HttpStatusCode.OK, Page("", "2026-12-10T10:05:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page("""{"id": 41, "rev": 2, "kind": "assigned", "attachments": [""" + File("f9", "Plan.pdf") + "]}", "2026-12-10T10:30:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page("", "2026-12-10T10:35:00Z")),
            FakeBackend.Json(HttpStatusCode.OK, Page("""{"id": 41, "rev": 2, "kind": "assigned", "attachments": [""" + File("f9", "Plan.pdf") + "]}", "2026-12-11T10:30:00Z")),
        ]);
        _backend.Respond = r => r.Path == TasksPath ? answers.Dequeue() : FakeBackend.Json(HttpStatusCode.OK, legacy);
        var sync = new TaskSync(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TaskSync>.Instance, null, () => _now);
        var start = _now;

        await sync.SyncAsync("tok", CancellationToken.None);
        _now += TaskSync.FilesEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Contains("changed_since=", TaskGets()[1].Query, StringComparison.Ordinal);
        Assert.Null(sync.Snapshot.Tasks!.Single().Attachments);

        _now = start + TodoSync.MissingRecheck; // task 41 is in the list, not in the files map: read everything
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain("changed_since=", TaskGets()[2].Query, StringComparison.Ordinal);
        Assert.Equal("Plan.pdf", sync.Snapshot.Tasks!.Single().Attachments!.Single().Name);

        _now += TaskSync.FilesEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Contains("changed_since=", TaskGets()[3].Query, StringComparison.Ordinal);

        _now = start + TodoSync.MissingRecheck + TodoSync.FullEvery;
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain("changed_since=", TaskGets()[4].Query, StringComparison.Ordinal);
    }
}
