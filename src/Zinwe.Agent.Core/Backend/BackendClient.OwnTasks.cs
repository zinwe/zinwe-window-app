using System.Globalization;
using System.Net;
using System.Text.Json;
using Live = Zinwe.Agent.Core.Live;

namespace Zinwe.Agent.Core.Backend;

/// <summary>v1.7 · what <c>/api/tasks/</c> holds for one own task beyond the legacy to-do JSON.</summary>
/// <param name="DueTime">"HH:mm" or null.</param>
/// <param name="UpdatedAt">The task's <c>updated_at</c> (the server's clock, at or after its <c>client_updated_at</c>).</param>
/// <param name="Attachments">TASK-07: the task's files (null = the backend sent none).</param>
/// <param name="Rev">The task's <c>rev</c> (only goes up; a delta row with a lower one is old news).</param>
public sealed record OwnTaskExtras(long Id, string ClientId, string Priority, string? DueTime, string Note, string? Visibility, DateOnly? DueDate,
    DateTimeOffset? UpdatedAt = null, IReadOnlyList<Chat.ChatFile>? Attachments = null, long? Rev = null);

/// <summary>How a v1.7 own-task call went.</summary>
public enum OwnTaskOutcome
{
    /// <summary>Stored (201 made, or 200: this <c>client_id</c> was made already).</summary>
    Done,
    /// <summary>400 and similar: this body won't be taken. The legacy path still carries the to-do.</summary>
    Refused,
    /// <summary>403 / 404 / 405: no <c>/api/tasks/</c> here (a backend older than 1.7, or a plan without tasks).</summary>
    Off,
    /// <summary>404 on one task: it is gone (deleted elsewhere).</summary>
    Gone,
}

// v1.7 · TASK-04 / BE-02 · the member's own tasks over the one task API (contract tasks §6.5, §7). The legacy
// /api/devices/todos/ calls stay: on a 1.7 backend they write the same personal task (last write wins by the member's
// clock), and on an older backend they are all there is.
public sealed partial class BackendClient
{
    public const string TasksRoot = "api/tasks/";

    /// <summary>
    /// POST /api/tasks/. Throws on network errors, 429 and 5xx (the caller still sends the legacy PUT). <c>Created</c> is
    /// true on 201 only: a 200 is a <c>client_id</c> the server knew already, and nothing of this body was written.
    /// </summary>
    public async Task<(OwnTaskOutcome Outcome, OwnTaskExtras? Task, bool Created)> CreateOwnTaskAsync(string deviceToken,
        TaskCreateRequest request, CancellationToken ct)
    {
        using var response = await SendAsDeviceAsync(
            HttpMethod.Post, TasksRoot, deviceToken, JsonBody(request, BackendJsonContext.Default.TaskCreateRequest), ct);
        var (outcome, task) = await OwnTaskAnswerAsync(response, gone: false, ct);
        return (outcome, task, outcome == OwnTaskOutcome.Done && response.StatusCode == HttpStatusCode.Created);
    }

    /// <summary>
    /// PATCH /api/tasks/&lt;id&gt;/ with priority, due and (only when set) note. Same error rules as <see cref="CreateOwnTaskAsync"/>.
    /// </summary>
    public async Task<(OwnTaskOutcome Outcome, OwnTaskExtras? Task)> PatchOwnTaskAsync(string deviceToken, long id, TaskExtrasPatch patch,
        CancellationToken ct)
    {
        using var response = await SendAsDeviceAsync(
            HttpMethod.Patch, $"{TasksRoot}{id.ToString(CultureInfo.InvariantCulture)}/", deviceToken,
            JsonBody(patch, BackendJsonContext.Default.TaskExtrasPatch), ct);
        return await OwnTaskAnswerAsync(response, gone: true, ct);
    }

    /// <summary>Pages of 300 read by <see cref="GetOwnTaskExtrasAsync"/> at most (6000 own tasks).</summary>
    public const int OwnTaskPages = 20;

    /// <summary>
    /// GET /api/tasks/?scope=personal&amp;status=all, every page until <c>next_cursor</c> is empty (at most
    /// <see cref="OwnTaskPages"/>): the v1.7 parts of each own task, by <c>client_id</c>. Every page is read, so an old
    /// to-do's visibility is known too (a task left out would look private to the tray). Null when there is no task API
    /// here (403 / 404 / 405). Throws on network errors, 429, 5xx and an unreadable answer.
    /// </summary>
    public async Task<IReadOnlyList<OwnTaskExtras>?> GetOwnTaskExtrasAsync(string deviceToken, CancellationToken ct)
    {
        var all = new List<OwnTaskExtras>();
        string? cursor = null;
        for (var page = 0; page < OwnTaskPages; page++)
        {
            var path = TasksRoot + "?scope=personal&status=all&limit=300" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            using var response = await SendAsDeviceAsync(HttpMethod.Get, path, deviceToken, null, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
            {
                return null;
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
                all.AddRange(results.EnumerateArray().Select(OwnTaskJson).OfType<OwnTaskExtras>());
            }
            cursor = root.ValueKind == JsonValueKind.Object ? Live.LiveJson.Text(root, "next_cursor") : null;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }
        return all;
    }

    private static async Task<(OwnTaskOutcome, OwnTaskExtras?)> OwnTaskAnswerAsync(HttpResponseMessage response, bool gone, CancellationToken ct)
    {
        var code = (int)response.StatusCode;
        if (gone && code == 404)
        {
            return (OwnTaskOutcome.Gone, null);
        }
        if (code is 403 or 404 or 405)
        {
            return (OwnTaskOutcome.Off, null);
        }
        if (code is >= 400 and < 500 and not 429)
        {
            return (OwnTaskOutcome.Refused, null);
        }
        response.EnsureSuccessStatusCode();
        using var doc = await ReadOwnTaskDocumentAsync(response, ct);
        return (OwnTaskOutcome.Done, doc is null ? null : OwnTaskJson(doc.RootElement));
    }

    /// <summary>One Task JSON (tasks §5): id, client_id, priority, due {date, time}, note, visibility. Null without both ids.</summary>
    internal static OwnTaskExtras? OwnTaskJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Live.LiveJson.Long(e, "id") is not { } id
            || Live.LiveJson.Text(e, "client_id") is not { Length: > 0 } clientId)
        {
            return null;
        }
        string? time = null;
        DateOnly? date = null;
        if (e.TryGetProperty("due", out var due) && due.ValueKind == JsonValueKind.Object)
        {
            time = Live.LiveJson.Text(due, "time") is { Length: >= 5 } t ? t[..5] : null;
            date = DateOnly.TryParse(Live.LiveJson.Text(due, "date"), CultureInfo.InvariantCulture, out var d) ? d : null;
        }
        IReadOnlyList<Chat.ChatFile>? files = null;
        if (e.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array)
        {
            files = [.. a.EnumerateArray().Select(Chat.ChatFiles.FromJson).OfType<Chat.ChatFile>()];
        }
        return new OwnTaskExtras(id, clientId, Live.LiveJson.Text(e, "priority") == DeviceTodo.High ? DeviceTodo.High : DeviceTodo.Normal,
            time, Live.LiveJson.Text(e, "note") ?? "", Live.LiveJson.Text(e, "visibility"), date, Live.LiveJson.Time(e, "updated_at"),
            files, Live.LiveJson.Long(e, "rev"));
    }

    private static async Task<JsonDocument?> ReadOwnTaskDocumentAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length is 0 or > 8 * 1024 * 1024 ? null : JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="SendTodoAsync"/>, plus the server row's <c>updated_at</c> (the member's clock of the copy that won),
    /// so the caller knows whether this write is the one that stands.
    /// </summary>
    public async Task<(TodoWriteOutcome Outcome, DateTimeOffset? RowUpdatedAt)> SendTodoRowAsync(string deviceToken, DeviceTodo todo,
        CancellationToken ct = default)
    {
        var path = $"api/devices/todos/{Uri.EscapeDataString(todo.ClientId)}/";
        using var response = todo.Deleted
            ? await SendAsDeviceAsync(
                HttpMethod.Delete, path, deviceToken,
                JsonBody(new TodoDeleteRequest(todo.UpdatedAt), BackendJsonContext.Default.TodoDeleteRequest), ct)
            : await SendAsDeviceAsync(
                HttpMethod.Put, path, deviceToken,
                JsonBody(new TodoSaveRequest(todo.Title, todo.DueDate, todo.Steps ?? [], todo.Status, todo.UpdatedAt),
                    BackendJsonContext.Default.TodoSaveRequest), ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
        {
            return (TodoWriteOutcome.Off, null);
        }
        var code = (int)response.StatusCode;
        if (code is >= 400 and < 500 and not 429)
        {
            return (TodoWriteOutcome.Refused, null);
        }
        response.EnsureSuccessStatusCode();
        using var doc = await ReadOwnTaskDocumentAsync(response, ct);
        return (TodoWriteOutcome.Done, doc is null ? null : Live.LiveJson.Time(doc.RootElement, "updated_at"));
    }
}
