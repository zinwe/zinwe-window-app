using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.6 (TASK-03, HOME-01) · the device API's new parts: a task's <c>rev</c> and <c>my_undo</c>, activity ids, the "undo"
/// action with <c>undo_of</c> through the outbox, a refused undo (409) kept for the widget, and the issue's kind.
/// </summary>
public sealed class TaskUndoApiTests : IDisposable
{
    // A v1.6 backend's task right after the member finished it (contracts/tasks.md section 5).
    private const string ReviewJson = """
        {"id": 41, "title": "Book the meeting room", "status": "review", "rev": 7,
         "created_at": "2026-12-05T09:00:00+05:30", "status_changed_at": "2026-12-05T10:00:00+05:30",
         "my_undo": {"activity_id": 9921, "action": "finished", "until": "2026-12-05T04:35:00Z", "seconds_left": 252},
         "activity": [{"id": 9920, "at": "2026-12-05T09:00:00+05:30", "by": "owner", "action": "created", "note": "",
                       "undo_until": null, "undone_at": null},
                      {"id": 9921, "at": "2026-12-05T10:00:00+05:30", "by": "member", "action": "finished", "note": "",
                       "member_id": 7, "undo_until": "2026-12-05T10:05:00+05:30", "undone_at": null}]}
        """;

    private readonly TempDir _dir = new();
    private readonly FakeBackend _backend = new();
    private readonly DateTimeOffset _now = new(2026, 12, 5, 4, 31, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private TaskSync Sync(MessageOutbox outbox) => new(_backend.Client(), outbox, NullLogger<TaskSync>.Instance, null, () => _now);

    [Fact]
    public async Task A_v16_task_reads_its_rev_my_undo_and_activity_ids()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, $"[{ReviewJson}]");

        var t = Assert.Single((await _backend.Client().GetTasksAsync("tok", CancellationToken.None))!);

        Assert.Equal(7, t.Rev);
        Assert.Equal(new DeviceTaskUndo(9921, "finished", new DateTimeOffset(2026, 12, 5, 4, 35, 0, TimeSpan.Zero), 252), t.MyUndo);
        Assert.Equal([9920L, 9921L], t.Activity!.Select(a => a.Id!.Value));
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 10, 5, 0, TimeSpan.FromHours(5.5)), t.Activity![1].UndoUntil);
        Assert.Null(t.Activity![1].UndoneAt);
    }

    [Fact]
    public async Task An_older_backend_has_no_rev_and_no_my_undo()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """[{"id": 5, "title": "Old", "status": "review"}]""");

        var t = Assert.Single((await _backend.Client().GetTasksAsync("tok", CancellationToken.None))!);

        Assert.Null(t.Rev);
        Assert.Null(t.MyUndo);
    }

    [Fact]
    public void Undo_is_a_known_action_and_goes_to_any_backend_as_is()
    {
        Assert.True(TaskActions.IsKnown(TaskActions.Undo));
        Assert.Equal("undo", TaskActions.Undo);
        Assert.Equal(TimeSpan.FromMinutes(5), TaskActions.UndoWindow);
        Assert.Equal((TaskActions.Undo, (string?)null, (long?)null, (bool?)null), TaskActions.ForBackend(TaskActions.Undo, null, null, teamTasks: true));
    }

    [Fact]
    public async Task An_undo_names_the_activity_it_takes_back_and_reads_the_task_it_answers()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, ReviewJson.Replace("\"review\"", "\"progress\""));
        var client = _backend.Client();

        var result = await client.SendTaskActionAsync("tok", 41, TaskActions.Undo, undoOf: 9921);
        await client.SendTaskActionAsync("tok", 41, TaskActions.Undo);

        Assert.Equal(TaskActionOutcome.Done, result.Outcome);
        Assert.Equal("progress", result.Task!.Status);
        Assert.Null(result.Refusal);
        Assert.Equal("""{"action":"undo","undo_of":9921}""", _backend.Requests[0].Body);
        Assert.Equal("""{"action":"undo"}""", _backend.Requests[1].Body); // without it: the latest undoable one
        Assert.All(_backend.Requests, r => Assert.Equal("/api/devices/tasks/41/action/", r.Path));
    }

    [Theory]
    [InlineData("undo_locked", "This task is locked. Ask Ananya to reopen it.")]
    [InlineData("undo_conflict", "Ananya has already changed it.")]
    public async Task A_refused_undo_says_why_and_brings_the_task_as_it_is_now(string code, string detail)
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.Conflict,
            $$"""{"code": "{{code}}", "detail": "{{detail}}", "task": {{ReviewJson.Replace("\"review\"", "\"approved\"")}}}""");

        var result = await _backend.Client().SendTaskActionAsync("tok", 41, TaskActions.Undo, undoOf: 9921);

        Assert.Equal(TaskActionOutcome.Refused, result.Outcome);
        Assert.Null(result.Task);
        Assert.Equal((code, detail), (result.Refusal!.Code, result.Refusal.Detail));
        Assert.Equal("approved", result.Refusal.Task!.Status);
    }

    [Fact]
    public async Task A_409_without_a_code_is_a_plain_refusal()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.Conflict, "<html>proxy</html>");

        var result = await _backend.Client().SendTaskActionAsync("tok", 41, TaskActions.Undo);

        Assert.Equal((TaskActionOutcome.Refused, (TaskActionRefusal?)null), (result.Outcome, result.Refusal));
    }

    [Fact]
    public void An_undo_keeps_its_undo_of_in_the_outbox_file()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.AppendTaskAction(41, TaskActions.Undo, undoOf: 9921);
        outbox.AppendTaskAction(41, TaskActions.Undo);

        var read = new MessageOutbox(_dir.Path).PendingTaskActions(); // from the file, as the service reads it
        Assert.Equal([9921L, null], read.Select(a => a.UndoOf));
        Assert.All(read, a => Assert.Equal(TaskActions.Undo, a.Action));
    }

    [Fact]
    public async Task Sync_posts_an_undo_with_its_undo_of_and_shows_the_answer()
    {
        var outbox = new MessageOutbox(_dir.Path);
        outbox.AppendTaskAction(41, TaskActions.Undo, undoOf: 9921);
        _backend.Respond = r => r.Method == HttpMethod.Get
            ? FakeBackend.Json(HttpStatusCode.OK, $"[{ReviewJson.Replace("\"review\"", "\"progress\"")}]")
            : FakeBackend.Json(HttpStatusCode.OK, ReviewJson.Replace("\"review\"", "\"progress\""));
        var sync = Sync(outbox);

        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Equal("""{"action":"undo","undo_of":9921}""", _backend.Requests[0].Body);
        Assert.Empty(outbox.PendingTaskActions());
        Assert.Empty(outbox.RefusedTaskActions());
        Assert.Equal("progress", sync.Snapshot.Tasks!.Single().Status);
    }

    [Fact]
    public async Task A_refused_undo_stays_marked_for_the_widget_is_never_sent_again_and_the_task_is_refreshed()
    {
        var outbox = new MessageOutbox(_dir.Path);
        var undo = outbox.AppendTaskAction(41, TaskActions.Undo, undoOf: 9921);
        outbox.AppendTaskAction(42, TaskActions.Start);
        var gets = 0;
        _backend.Respond = r =>
            r.Method == HttpMethod.Get && !r.Path.StartsWith("/api/tasks/", StringComparison.Ordinal) ? (++gets == 1 ? FakeBackend.Json(HttpStatusCode.OK, $"[{ReviewJson}]") : throw new HttpRequestException("offline"))
            : r.Path.Contains("/41/", StringComparison.Ordinal)
                ? FakeBackend.Json(HttpStatusCode.Conflict,
                    $$"""{"code": "undo_locked", "detail": "This task is locked. Ask Ananya to reopen it.", "task": {{ReviewJson.Replace("\"my_undo\": {", "\"was\": {")}}}""")
                : FakeBackend.Json(HttpStatusCode.OK, "{}");
        var sync = Sync(outbox);
        var before = sync.Version;

        // First round: the undo is refused, the next action still goes; the GET then fails, so the 409's task is what shows.
        await sync.SyncAsync("tok", CancellationToken.None);
        await sync.SyncAsync("tok", CancellationToken.None);

        Assert.Equal(2, gets);
        Assert.Equal(1, _backend.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.Contains("/41/", StringComparison.Ordinal)));
        Assert.Empty(outbox.PendingTaskActions());
        Assert.False(sync.HasPendingActions);
        var refused = Assert.Single(new MessageOutbox(_dir.Path).RefusedTaskActions());
        Assert.Equal((undo.Id, "This task is locked. Ask Ananya to reopen it."), (refused.Id, refused.Error));
        Assert.True(sync.Version > before);

        // The widget told the member and took it away.
        Assert.True(outbox.TryRemove(refused.Id));
        Assert.Empty(outbox.RefusedTaskActions());
    }

    [Fact]
    public void A_refused_undo_does_not_keep_the_service_loop_busy()
    {
        var outbox = new MessageOutbox(_dir.Path);
        var undo = outbox.AppendTaskAction(41, TaskActions.Undo);
        Assert.True(outbox.HasPendingOtherThanPicture);

        outbox.MarkTaskActionRefused(undo.Id, "Locked");

        Assert.False(outbox.HasPendingOtherThanPicture);
        Assert.Empty(outbox.PendingTaskActions());
    }

    [Fact]
    public void The_pipe_carries_rev_and_my_undo_to_the_widget()
    {
        var task = JsonSerializer.Deserialize<DeviceTask>(ReviewJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        })!;
        var reply = new TasksReply(true, TaskBackend.On, [task], DateTimeOffset.UnixEpoch, 3);

        var back = PipeProtocol.DeserializeTasks(PipeProtocol.Serialize(reply))!;

        Assert.Equal(7, back.Tasks!.Single().Rev);
        Assert.Equal(9921, back.Tasks!.Single().MyUndo!.ActivityId);
        Assert.Equal(252, back.Tasks!.Single().MyUndo!.SecondsLeft);
    }

    // ---- HOME-01: the issue's kind -------------------------------------------------------------------

    [Fact]
    public void An_issue_carries_its_kind_only_when_it_has_one()
    {
        var context = new MemberIssueContext("1.6.0", "Windows 11", "Home");
        var plain = JsonSerializer.Serialize(new MemberIssueRequest("It broke", "Zinwe window", context), BackendJsonContext.Default.MemberIssueRequest);
        var question = JsonSerializer.Serialize(new MemberIssueRequest("How do I…?", "Zinwe window", context, Kind: MemberIssueRequest.KindQuestion),
            BackendJsonContext.Default.MemberIssueRequest);

        Assert.DoesNotContain("kind", plain, StringComparison.Ordinal); // an older backend files it as a problem
        Assert.Contains("\"kind\":\"question\"", question, StringComparison.Ordinal);
        Assert.Equal(("problem", "question", "idea"), (MemberIssueRequest.KindProblem, MemberIssueRequest.KindQuestion, MemberIssueRequest.KindIdea));
    }

    [Fact]
    public async Task SendIssue_posts_the_kind()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.Created, "{\"id\": 3}");
        var issue = new MemberIssueRequest("Can I add a feature?", "Zinwe window", new MemberIssueContext("1.6.0", "Windows 11", "Home"),
            Kind: MemberIssueRequest.KindIdea);

        Assert.True(await _backend.Client().SendIssueAsync("tok", issue, CancellationToken.None));

        Assert.Equal("idea", JsonDocument.Parse(_backend.Requests.Single().Body).RootElement.GetProperty("kind").GetString());
    }
}
