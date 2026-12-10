using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.7 · TASK-04 / BE-02 · own tasks over <c>/api/tasks/</c> (contract tasks §6.5, §7, §10; C31–C33): a new one is made
/// with POST (who.me, client_id = the to-do's id, priority, due time, checklist, details, Make task's line), its state
/// keeps going by the legacy PUT (last write wins on a 1.7 backend too), the parts that PUT can't carry follow by PATCH
/// only when our write is the one that stands, and an older backend (404) keeps the 1.6 calls.
/// </summary>
public sealed class OwnTasksApiTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string TodosPath = "/api/devices/todos/";
    private const string TasksPath = "/api/tasks/";
    private static readonly DateTimeOffset Stamp = new(2026, 12, 10, 9, 0, 0, 123, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeBackend _backend = new();
    private DateTimeOffset _now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private TodoSync Sync(MessageOutbox outbox) => new(_backend.Client(), outbox, NullLogger<TodoSync>.Instance, null, () => _now);

    private static DeviceTodo Todo(string priority = DeviceTodo.High, string? time = "16:00", string note = "Use the new template.",
        string? sourceKind = null, long? sourceId = null) =>
        new(Id, "Send the GST invoice", new DateOnly(2026, 12, 12), [new DeviceTodoStep("Find the PO", false)], DeviceTodo.Open,
            UpdatedAt: Stamp, Priority: priority, DueTime: time, Note: note, SourceKind: sourceKind, SourceId: sourceId);

    private static string TaskJson(string priority = "high", string? time = "16:00:00", string note = "Use the new template.",
        string visibility = "private") => $$"""
        {"id": 812, "rev": 1, "kind": "personal", "visibility": "{{visibility}}", "title": "Send the GST invoice", "note": "{{note}}",
         "due": {"date": "2026-12-12", "time": {{(time is null ? "null" : "\"" + time + "\"")}}}, "priority": "{{priority}}",
         "client_id": "{{Id}}", "status": "todo"}
        """;

    private static readonly string Row = $$"""
        {"id": 812, "client_id": "{{Id}}", "member_id": 7, "title": "Send the GST invoice", "due_date": "2026-12-12",
         "steps": [{"title": "Find the PO", "done": false}], "status": "open", "updated_at": "2026-12-10T09:00:00.123000Z", "deleted": false}
        """;

    private static readonly string List = $$"""{"member_id": 7, "todos": [{{Row}}]}""";

    private IEnumerable<string> Seen() => _backend.Requests.Select(r => $"{r.Method.Method} {r.Path}");

    private void Serve(string tasks = "[]", HttpStatusCode post = HttpStatusCode.Created, string? row = null)
    {
        var made = false;
        _backend.Respond = r => (r.Method.Method, r.Path, made = made || (r.Method == HttpMethod.Post && post == HttpStatusCode.Created)) switch
        {
            ("GET", TasksPath, true) => FakeBackend.Json(HttpStatusCode.OK, $$"""{"results": [{{TaskJson()}}], "next_cursor": null}"""),
            ("GET", TasksPath, _) => tasks == "404" ? FakeBackend.Json(HttpStatusCode.NotFound, "{}")
                : FakeBackend.Json(HttpStatusCode.OK, $$"""{"results": {{tasks}}, "next_cursor": null, "server_time": "2026-12-10T10:00:00Z"}"""),
            ("POST", TasksPath, _) => FakeBackend.Json(post, post == HttpStatusCode.Created ? TaskJson() : """{"source": ["That message wasn't found."]}"""),
            ("PATCH", _, _) => FakeBackend.Json(HttpStatusCode.OK, TaskJson(priority: "normal", time: null, note: "")),
            ("GET", TodosPath, _) => FakeBackend.Json(HttpStatusCode.OK, List),
            ("PUT", _, _) => FakeBackend.Json(HttpStatusCode.OK, row ?? Row),
            _ => FakeBackend.Json(HttpStatusCode.OK, "{}"),
        };
    }

    [Fact]
    public async Task A_new_task_is_made_over_the_task_api_then_its_state_goes_the_legacy_way()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(sourceKind: "chat_line", sourceId: 5531));
        Serve();
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Equal([$"GET {TasksPath}", $"POST {TasksPath}", $"PUT {TodosPath}{Id}/", $"GET {TodosPath}", $"GET {TasksPath}"], Seen());
        var post = _backend.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Equal("Device", post.AuthScheme);
        using var body = JsonDocument.Parse(post.Body);
        var b = body.RootElement;
        Assert.True(b.GetProperty("who").GetProperty("me").GetBoolean());
        Assert.Equal((Id, "windows", "high", "Use the new template."), (b.GetProperty("client_id").GetString(),
            b.GetProperty("created_via").GetString(), b.GetProperty("priority").GetString(), b.GetProperty("note").GetString()));
        Assert.Equal(("2026-12-12", "16:00"), (b.GetProperty("due").GetProperty("date").GetString(), b.GetProperty("due").GetProperty("time").GetString()));
        Assert.Equal("Find the PO", b.GetProperty("checklist")[0].GetProperty("title").GetString());
        Assert.False(b.GetProperty("checklist")[0].TryGetProperty("done", out _)); // no ticks on create
        Assert.Equal(("chat_line", 5531), (b.GetProperty("source").GetProperty("kind").GetString(), b.GetProperty("source").GetProperty("id").GetInt32()));
        Assert.Empty(outbox.PendingTodos());

        var s = sync.Snapshot;
        Assert.Equal(TaskBackend.On, s.TasksApi);
        var d = s.Todos!.Single();
        Assert.Equal((DeviceTodo.High, "16:00", "Use the new template.", DeviceTodo.Private), (d.Priority, d.DueTime, d.Note, d.Visibility));
    }

    [Fact]
    public async Task An_older_backend_gets_the_legacy_calls_only_and_is_asked_again_hourly()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo());
        Serve(tasks: "404");
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Equal([$"GET {TasksPath}", $"PUT {TodosPath}{Id}/", $"GET {TodosPath}"], Seen());
        Assert.Equal(TaskBackend.Off, sync.Snapshot.TasksApi);
        Assert.Null(sync.Snapshot.Todos!.Single().Priority); // the tray keeps its own

        _now += TimeSpan.FromMinutes(30);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(1, _backend.Requests.Count(r => r.Path == TasksPath));
        _now += TimeSpan.FromMinutes(31);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(2, _backend.Requests.Count(r => r.Path == TasksPath));
    }

    [Fact]
    public async Task An_edit_that_stands_sends_priority_time_and_details_by_patch()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(priority: DeviceTodo.Normal, time: null, note: ""));
        Serve(tasks: $"[{TaskJson()}]");
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.DoesNotContain(_backend.Requests, r => r.Method == HttpMethod.Post); // known already: no create
        var patch = _backend.Requests.Single(r => r.Method == HttpMethod.Patch);
        Assert.Equal("/api/tasks/812/", patch.Path);
        using var body = JsonDocument.Parse(patch.Body);
        Assert.Equal(("normal", "", JsonValueKind.Null), (body.RootElement.GetProperty("priority").GetString(),
            body.RootElement.GetProperty("note").GetString(), body.RootElement.GetProperty("due").GetProperty("time").ValueKind));
    }

    [Fact]
    public async Task An_edit_that_lost_to_a_newer_one_sends_no_patch()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(priority: DeviceTodo.Normal));
        Serve(tasks: $"[{TaskJson()}]", row: Row.Replace("09:00:00.123000Z", "09:30:00Z", StringComparison.Ordinal));
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_backend.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task Nothing_changed_beyond_the_legacy_fields_sends_no_patch()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo());
        Serve(tasks: $"[{TaskJson()}]");
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.Equal([$"GET {TasksPath}", $"PUT {TodosPath}{Id}/", $"GET {TodosPath}", $"GET {TasksPath}"], Seen());
    }

    [Fact]
    public async Task A_create_the_server_refuses_still_goes_the_legacy_way()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(sourceKind: "admin_line", sourceId: 99));
        Serve(post: HttpStatusCode.BadRequest);
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.Contains($"PUT {TodosPath}{Id}/", Seen());
        Assert.Empty(outbox.PendingTodos());
    }

    [Fact]
    public async Task A_1_6_trays_item_and_a_delete_never_touch_the_task_api()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo() with { Priority = null });
        outbox.ReplaceTodo(Todo() with { ClientId = "ffffffffffffffff", Deleted = true });
        Serve();
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_backend.Requests, r => r.Method == HttpMethod.Post || r.Method == HttpMethod.Patch);
        Assert.Contains("DELETE /api/devices/todos/ffffffffffffffff/", Seen());
    }

    [Fact]
    public void Task_json_reads_due_time_as_hh_mm_and_needs_both_ids()
    {
        using var doc = JsonDocument.Parse(TaskJson());
        var x = BackendClient.OwnTaskJson(doc.RootElement)!;
        Assert.Equal((812L, Id, "high", "16:00", DeviceTodo.Private), (x.Id, x.ClientId, x.Priority, x.DueTime, x.Visibility));
        using var noClient = JsonDocument.Parse("""{"id": 9, "client_id": null}""");
        Assert.Null(BackendClient.OwnTaskJson(noClient.RootElement));
    }
}
