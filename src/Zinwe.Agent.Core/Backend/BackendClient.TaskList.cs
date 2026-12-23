using System.Globalization;
using System.Net;
using System.Text.Json;
using Zinwe.Agent.Core.Chat;
using Live = Zinwe.Agent.Core.Live;

namespace Zinwe.Agent.Core.Backend;

/// <summary>
/// v1.7 · one row of <c>GET /api/tasks/</c>: a Task JSON or a removal tombstone (C33/L46:
/// <c>{id, rev, kind, removed: true, reason, updated_at}</c>). <paramref name="Extras"/> is set for a task with a
/// <c>client_id</c> (own tasks); <paramref name="Deleted"/> = a personal task deleted (delta answers only).
/// <paramref name="Attachments"/> = the task's files (TASK-07), null when the backend sends none.
/// </summary>
public sealed record TaskListRow(long Id, long? Rev, bool Removed, bool Deleted, OwnTaskExtras? Extras,
    IReadOnlyList<ChatFile>? Attachments);

/// <summary>
/// v1.7 · a whole cursor walk of <c>GET /api/tasks/</c>. <paramref name="ServerTime"/> = the value to send back as
/// <c>changed_since</c> next time (the same on every page, L48c). <paramref name="SinceTooOld"/> = the server refused the
/// <c>changed_since</c> (older than 90 days, L48b): drop it and load everything.
/// </summary>
public sealed record TaskListAnswer(IReadOnlyList<TaskListRow> Rows, DateTimeOffset? ServerTime, bool SinceTooOld = false);

public sealed partial class BackendClient
{
    /// <summary>
    /// GET /api/tasks/?scope=…&amp;status=all, every page (at most <see cref="OwnTaskPages"/>). With
    /// <paramref name="since"/> it asks only for what changed since then (<c>changed_since</c>, tombstones included,
    /// L22/L48). Null when there is no task API here (403 / 404 / 405). Throws on network errors, 429, 5xx and an
    /// unreadable answer.
    /// </summary>
    public async Task<TaskListAnswer?> GetTaskListAsync(string deviceToken, string scope, DateTimeOffset? since, CancellationToken ct)
    {
        var rows = new List<TaskListRow>();
        DateTimeOffset? serverTime = null;
        string? cursor = null;
        for (var page = 0; page < OwnTaskPages; page++)
        {
            var path = TasksRoot + "?scope=" + Uri.EscapeDataString(scope) + "&status=all&limit=300"
                + (since is { } s ? "&changed_since=" + Uri.EscapeDataString(s.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture)) : "")
                + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var response = await SendAsDeviceAsync(HttpMethod.Get, path, deviceToken, null, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
            {
                return null;
            }
            if (since is not null && response.StatusCode == HttpStatusCode.BadRequest)
            {
                return new TaskListAnswer([], null, SinceTooOld: true);
            }
            response.EnsureSuccessStatusCode();
            using var doc = await ReadOwnTaskDocumentAsync(response, ct)
                ?? throw new HttpRequestException("The backend returned an unexpected task list.");
            var root = doc.RootElement;
            var results = root.ValueKind == JsonValueKind.Array ? root
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Array ? r
                : default;
            if (results.ValueKind == JsonValueKind.Array)
            {
                rows.AddRange(results.EnumerateArray().Select(TaskListRowJson).OfType<TaskListRow>());
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                break;
            }
            serverTime ??= Live.LiveJson.Time(root, "server_time");
            cursor = Live.LiveJson.Text(root, "next_cursor");
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }
        return new TaskListAnswer(rows, serverTime);
    }

    /// <summary>One row: a Task JSON or a tombstone. Null without an id.</summary>
    internal static TaskListRow? TaskListRowJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Live.LiveJson.Long(e, "id") is not { } id)
        {
            return null;
        }
        var removed = Live.LiveJson.Bool(e, "removed");
        IReadOnlyList<ChatFile>? files = null;
        if (!removed && e.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array)
        {
            files = [.. a.EnumerateArray().Select(ChatFiles.FromJson).OfType<ChatFile>()];
        }
        return new TaskListRow(id, Live.LiveJson.Long(e, "rev"), removed, Live.LiveJson.Bool(e, "deleted"),
            removed ? null : OwnTaskJson(e), files);
    }

    /// <summary>
    /// v1.7 (TASK-07) · POST /api/tasks/&lt;id&gt;/attachments/ {file_id}: a file this PC registered goes on the task.
    /// Done, Refused (with the server's sentence), Off (403/404/405: no task files here) or Gone (the task is gone).
    /// Throws on network errors, 429 and 5xx.
    /// </summary>
    /// <remarks>v1.8: <paramref name="byRef"/> sends <c>{file_ref}</c> (a Drive file used again) instead.</remarks>
    public async Task<(OwnTaskOutcome Outcome, string? Error)> AttachTaskFileAsync(string deviceToken, long taskId, string fileId,
        CancellationToken ct, bool byRef = false)
    {
        var body = new StringContent("{\"" + (byRef ? "file_ref" : "file_id") + "\": \"" + JsonEncodedText.Encode(fileId) + "\"}",
            System.Text.Encoding.UTF8, "application/json");
        using var response = await SendAsDeviceAsync(
            HttpMethod.Post, $"{TasksRoot}{taskId.ToString(CultureInfo.InvariantCulture)}/attachments/", deviceToken, body, ct);
        return await AttachAnswerAsync(response, ct);
    }

    /// <summary>v1.7 (TASK-07) · DELETE /api/tasks/&lt;id&gt;/attachments/&lt;file_id&gt;/: the file leaves the task.</summary>
    public async Task<(OwnTaskOutcome Outcome, string? Error)> DetachTaskFileAsync(string deviceToken, long taskId, string fileId,
        CancellationToken ct)
    {
        using var response = await SendAsDeviceAsync(
            HttpMethod.Delete, $"{TasksRoot}{taskId.ToString(CultureInfo.InvariantCulture)}/attachments/{Uri.EscapeDataString(fileId)}/",
            deviceToken, null, ct);
        return await AttachAnswerAsync(response, ct);
    }

    private static async Task<(OwnTaskOutcome, string?)> AttachAnswerAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var code = (int)response.StatusCode;
        if (code is 403 or 405)
        {
            return (OwnTaskOutcome.Off, await FirstErrorAsync(response, ct));
        }
        if (code == 404)
        {
            return (OwnTaskOutcome.Gone, null);
        }
        if (code is >= 400 and < 500 and not 429)
        {
            return (OwnTaskOutcome.Refused, await FirstErrorAsync(response, ct));
        }
        response.EnsureSuccessStatusCode();
        return (OwnTaskOutcome.Done, null);
    }

    /// <summary>The first sentence of a DRF error body ({"field": ["…"]} or {"detail": "…"}), or null.</summary>
    private static async Task<string?> FirstErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var doc = await ReadOwnTaskDocumentAsync(response, ct);
        if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }
        foreach (var p in root.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } s && p.Name != "code")
            {
                return s;
            }
            if (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0
                && p.Value[0].ValueKind == JsonValueKind.String && p.Value[0].GetString() is { Length: > 0 } first)
            {
                return first;
            }
        }
        return null;
    }
}
