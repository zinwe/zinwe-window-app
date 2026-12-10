using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
        string? visibility = "private", string? updatedAt = null) => $$"""
        {"id": 812, "rev": 1, "kind": "personal", "visibility": {{Quoted(visibility)}}, "title": "Send the GST invoice", "note": "{{note}}",
         "due": {"date": "2026-12-12", "time": {{Quoted(time)}}}, "priority": "{{priority}}",
         "client_id": "{{Id}}", "status": "todo", "updated_at": {{Quoted(updatedAt)}}}
        """;

    private static string Quoted(string? text) => text is null ? "null" : "\"" + text + "\"";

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

    // ---- Fix round (wave 4 review): privacy, refused creates, failures, load, clocks -------------------------------

    private static JsonElement PatchBody(SeenRequest r) => JsonDocument.Parse(r.Body).RootElement.Clone();

    [Fact]
    public async Task A_moved_tasks_edit_never_blanks_the_details_written_on_the_web()
    {
        // The tray sends no details for an owner_can_read task (Note null); the PATCH must leave the server's alone.
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(priority: DeviceTodo.Normal) with { Note = null });
        Serve(tasks: $"[{TaskJson(note: "Written on the phone", visibility: DeviceTodo.OwnerCanRead)}]");

        await Sync(outbox).SyncAsync("tok", CancellationToken.None);

        var body = PatchBody(_backend.Requests.Single(r => r.Method == HttpMethod.Patch));
        Assert.False(body.TryGetProperty("note", out _));
        Assert.Equal("normal", body.GetProperty("priority").GetString());
    }

    [Theory]
    [InlineData(DeviceTodo.OwnerCanRead)]
    [InlineData(null)] // the server didn't say: never assumed private
    public async Task Details_go_up_only_to_a_task_the_server_says_is_private(string? visibility)
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(note: "Kept on the PC since 1.6"));
        Serve(tasks: $"[{TaskJson(priority: "normal", note: "", visibility: visibility)}]");

        await Sync(outbox).SyncAsync("tok", CancellationToken.None);

        var body = PatchBody(_backend.Requests.Single(r => r.Method == HttpMethod.Patch)); // the priority still goes
        Assert.False(body.TryGetProperty("note", out _));
        Assert.Equal("high", body.GetProperty("priority").GetString());
    }

    [Fact]
    public async Task Only_a_details_change_on_a_moved_task_sends_no_patch()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(note: "Other words"));
        Serve(tasks: $"[{TaskJson(visibility: DeviceTodo.OwnerCanRead)}]");
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_backend.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task A_create_refused_for_its_chat_line_is_made_again_without_the_line()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(sourceKind: "chat_line", sourceId: 5531));
        var made = false;
        _backend.Respond = r => (r.Method.Method, r.Path) switch
        {
            ("POST", TasksPath) when r.Body.Contains("\"source\":{", StringComparison.Ordinal) =>
                FakeBackend.Json(HttpStatusCode.BadRequest, """{"source": ["That message wasn't found."]}"""),
            ("POST", TasksPath) => Made(),
            ("GET", TasksPath) => FakeBackend.Json(HttpStatusCode.OK, $$"""{"results": [{{(made ? TaskJson() : "")}}], "next_cursor": null}"""),
            ("GET", TodosPath) => FakeBackend.Json(HttpStatusCode.OK, List),
            _ => FakeBackend.Json(HttpStatusCode.OK, Row),
        };
        HttpResponseMessage Made()
        {
            made = true;
            return FakeBackend.Json(HttpStatusCode.Created, TaskJson());
        }
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        var posts = _backend.Requests.Where(r => r.Method == HttpMethod.Post).ToList();
        Assert.Equal(2, posts.Count);
        Assert.False(PatchBody(posts[1]).TryGetProperty("source", out var source) && source.ValueKind != JsonValueKind.Null);
        Assert.Equal(("high", "Use the new template."), (PatchBody(posts[1]).GetProperty("priority").GetString(), PatchBody(posts[1]).GetProperty("note").GetString()));
        Assert.DoesNotContain(_backend.Requests, r => r.Method == HttpMethod.Patch); // the create carried everything
        Assert.Equal((DeviceTodo.High, "Use the new template."), (sync.Snapshot.Todos!.Single().Priority, sync.Snapshot.Todos!.Single().Note));
    }

    [Fact]
    public async Task A_refused_create_still_gets_its_priority_and_details_by_patch_after_the_put()
    {
        // The legacy PUT makes the task with the server's defaults; the next list knows it, and the parts follow.
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo());
        var put = false;
        _backend.Respond = r => (r.Method.Method, r.Path) switch
        {
            ("POST", TasksPath) => FakeBackend.Json(HttpStatusCode.BadRequest, """{"title": ["No."]}"""),
            ("GET", TasksPath) => FakeBackend.Json(HttpStatusCode.OK,
                $$"""{"results": [{{(put ? TaskJson(priority: "normal", time: null, note: "") : "")}}], "next_cursor": null}"""),
            ("PUT", _) => Put(),
            ("PATCH", _) => FakeBackend.Json(HttpStatusCode.OK, TaskJson()),
            ("GET", TodosPath) => FakeBackend.Json(HttpStatusCode.OK, List),
            _ => FakeBackend.Json(HttpStatusCode.OK, "{}"),
        };
        HttpResponseMessage Put()
        {
            put = true;
            return FakeBackend.Json(HttpStatusCode.OK, Row);
        }
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        var body = PatchBody(_backend.Requests.Single(r => r.Method == HttpMethod.Patch));
        Assert.Equal(("high", "Use the new template.", "16:00"), (body.GetProperty("priority").GetString(), body.GetProperty("note").GetString(),
            body.GetProperty("due").GetProperty("time").GetString()));
        var d = sync.Snapshot.Todos!.Single();
        Assert.Equal((DeviceTodo.High, "Use the new template.", "16:00"), (d.Priority, d.Note, d.DueTime)); // never the defaults
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task A_failing_task_api_never_holds_up_the_legacy_put_and_rests_a_minute(string failing)
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo());
        _backend.Respond = r => (r.Method.Method, r.Path) switch
        {
            ("GET", TasksPath) when failing == "GET" => FakeBackend.Json(HttpStatusCode.InternalServerError, "{}"),
            ("POST", TasksPath) => FakeBackend.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            ("GET", TasksPath) => FakeBackend.Json(HttpStatusCode.OK, """{"results": [], "next_cursor": null}"""),
            ("GET", TodosPath) => FakeBackend.Json(HttpStatusCode.OK, List),
            _ => FakeBackend.Json(HttpStatusCode.OK, Row),
        };
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Contains($"PUT {TodosPath}{Id}/", Seen());
        Assert.Contains($"GET {TodosPath}", Seen());
        Assert.Empty(outbox.PendingTodos()); // the outbox drained: no 1-second retry loop
        Assert.Single(sync.Snapshot.Todos!);

        // Resting: the next rounds inside the minute make no task API call; after it, the owed parts go.
        var calls = _backend.Requests.Count(r => r.Path == TasksPath);
        _now += TimeSpan.FromSeconds(15);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(calls, _backend.Requests.Count(r => r.Path == TasksPath));
        Assert.Equal($"GET {TodosPath}", Seen().Last());
    }

    [Fact]
    public async Task The_task_api_list_is_read_after_a_send_a_live_wake_or_every_5_minutes_not_on_every_sync()
    {
        var outbox = new MessageOutbox(_dir.Path);
        Serve(tasks: $"[{TaskJson()}]");
        var sync = Sync(outbox);
        int Lists() => _backend.Requests.Count(r => r.Method == HttpMethod.Get && r.Path == TasksPath);

        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(1, Lists()); // the first round asks whether it is there
        for (var i = 0; i < 4; i++)
        {
            _now += TimeSpan.FromSeconds(15);
            await sync.SyncAsync("tok", CancellationToken.None);
        }
        Assert.Equal(1, Lists()); // nothing sent, no wake: the legacy list only
        Assert.Equal(5, _backend.Requests.Count(r => r.Path == TodosPath));

        await sync.SyncAsync("tok", CancellationToken.None, woken: true); // a task.upsert for a personal task
        Assert.Equal(2, Lists());

        _now += TimeSpan.FromMinutes(5);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(3, Lists());

        outbox.ReplaceTodo(Todo() with { UpdatedAt = Stamp.AddMinutes(1) });
        _now += TimeSpan.FromSeconds(15);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(4, Lists()); // after a send
    }

    [Fact]
    public async Task Every_page_of_the_task_api_is_read_so_an_old_tasks_visibility_is_known()
    {
        _backend.Respond = r =>
        {
            var q = r.Query ?? "";
            var page = q.Contains("cursor=p", StringComparison.Ordinal) ? int.Parse(q[(q.IndexOf("cursor=p", StringComparison.Ordinal) + 8)..], System.Globalization.CultureInfo.InvariantCulture) : 0;
            var next = page < 4 ? $"\"p{page + 1}\"" : "null";
            var task = TaskJson(visibility: page == 4 ? DeviceTodo.OwnerCanRead : DeviceTodo.Private).Replace(Id, $"{Id[..^1]}{page}", StringComparison.Ordinal);
            return FakeBackend.Json(HttpStatusCode.OK, $$"""{"results": [{{task}}], "next_cursor": {{next}}}""");
        };
        var all = await _backend.Client().GetOwnTaskExtrasAsync("tok", CancellationToken.None);
        Assert.Equal(5, all!.Count);
        Assert.Equal(DeviceTodo.OwnerCanRead, all[^1].Visibility);
        Assert.Equal(5, _backend.Requests.Count);
    }

    [Fact]
    public async Task A_pc_clock_behind_the_server_never_loses_an_edit_to_its_own_create_or_patch()
    {
        // The PC runs 1 hour behind. The server stamps our POST with its clock (10:00:05); our PUT says 09:00 and loses
        // to our own create; it goes again just after it and stands. A later edit (PC 09:01) is stamped the same way.
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(priority: DeviceTodo.Normal, time: null, note: ""));
        var server = DateTimeOffset.MinValue;
        var created = new DateTimeOffset(2026, 12, 10, 10, 0, 5, TimeSpan.Zero);
        var puts = new List<DateTimeOffset>();
        string RowAt(DateTimeOffset at) => Row.Replace("2026-12-10T09:00:00.123000Z", at.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        _backend.Respond = r => (r.Method.Method, r.Path) switch
        {
            ("POST", TasksPath) => Post(),
            ("GET", TasksPath) => FakeBackend.Json(HttpStatusCode.OK, $$"""{"results": [{{(server > DateTimeOffset.MinValue ? TaskJson(priority: "normal", time: null, note: "", updatedAt: "2026-12-10T10:00:05.000300Z") : "")}}], "next_cursor": null}"""),
            ("PUT", _) => Put(r),
            ("GET", TodosPath) => FakeBackend.Json(HttpStatusCode.OK, $$"""{"member_id": 7, "todos": [{{RowAt(server)}}]}"""),
            _ => FakeBackend.Json(HttpStatusCode.OK, "{}"),
        };
        HttpResponseMessage Post()
        {
            server = created; // client_updated_at = the server's now
            return FakeBackend.Json(HttpStatusCode.Created, TaskJson(priority: "normal", time: null, note: "", updatedAt: "2026-12-10T10:00:05.000300Z"));
        }
        HttpResponseMessage Put(SeenRequest r)
        {
            var at = JsonDocument.Parse(r.Body).RootElement.GetProperty("updated_at").GetDateTimeOffset();
            puts.Add(at);
            if (at > server)
            {
                server = at; // last write wins by the member's clock
            }
            return FakeBackend.Json(HttpStatusCode.OK, RowAt(server));
        }
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal([Stamp, created.AddMilliseconds(1)], puts);
        Assert.Equal(created.AddMilliseconds(1), server);

        // A later edit on this PC (its clock still behind): it stands too.
        outbox.ReplaceTodo(Todo(priority: DeviceTodo.Normal, time: null, note: "") with { Title = "Send the GST invoice today", UpdatedAt = Stamp.AddMinutes(1) });
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(created.AddMilliseconds(2), server);
        Assert.Equal("Send the GST invoice today", JsonDocument.Parse(_backend.Requests.Last(r => r.Method == HttpMethod.Put).Body).RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_newer_copy_from_another_device_still_beats_an_older_edit_here()
    {
        // Last write wins stays: a phone edit (not ours) stamped later than our PUT is never overwritten.
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo());
        Serve(tasks: $"[{TaskJson(updatedAt: "2026-12-10T09:30:00Z")}]", row: Row.Replace("09:00:00.123000Z", "09:30:00Z", StringComparison.Ordinal));
        await Sync(outbox).SyncAsync("tok", CancellationToken.None);
        Assert.Single(_backend.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task No_log_line_carries_the_device_token()
    {
        var logs = new ListLoggerFactory();
        var outbox = new MessageOutbox(_dir.Path);
        outbox.ReplaceTodo(Todo(sourceKind: "chat_line", sourceId: 1));
        _backend.Respond = r => (r.Method.Method, r.Path) switch
        {
            ("POST", TasksPath) => FakeBackend.Json(HttpStatusCode.BadRequest, "{}"),
            ("GET", TasksPath) => FakeBackend.Json(HttpStatusCode.BadGateway, "{}"),
            ("PUT", _) => FakeBackend.Json(HttpStatusCode.BadRequest, "{}"),
            _ => FakeBackend.Json(HttpStatusCode.OK, List),
        };
        var sync = new TodoSync(_backend.Client(), outbox, new Logger<TodoSync>(logs), null, () => _now);
        await sync.SyncAsync("tok-secret-123", CancellationToken.None);
        Assert.NotEmpty(logs.Entries);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("tok-secret-123", StringComparison.Ordinal));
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
