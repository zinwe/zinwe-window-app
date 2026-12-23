using System.Globalization;
using System.Net;
using System.Text.Json;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Core.Backend;

/// <summary>What became of a Drive call for one file (v18 §3.6, §3.12).</summary>
public enum DriveCallOutcome
{
    /// <summary>It worked (for a session: <see cref="DriveCallResult.Session"/> is set).</summary>
    Done,
    /// <summary>The file is on Drive already (409 already_on_drive): nothing left to upload.</summary>
    AlreadyOnDrive,
    /// <summary>The company's Drive isn't connected now (409 drive_not_connected / drive_broken): the file stays on the PC.</summary>
    NotConnected,
    /// <summary>Five sessions were used (409 too_many_tries): the upload stops as failed.</summary>
    TooManyTries,
    /// <summary>The file isn't shared any more, or not this PC's to move (404 / 410 / 409 not_movable).</summary>
    Gone,
    /// <summary>The server checked the Drive file and it isn't the one registered (400 drive_file_mismatch).</summary>
    Mismatch,
    /// <summary>A backend without these routes (405), or another final 4xx.</summary>
    Refused,
}

/// <summary>The answer of a Drive call: the outcome, the new session (for <c>drive/session/</c>), the file (for done), and the code.</summary>
public sealed record DriveCallResult(DriveCallOutcome Outcome, DriveSession? Session = null, ChatFile? File = null, string? Code = null);

// v1.8 · the Drive calls of the device (v18 §3.6, §3.8). Same rules as the rest: another 4xx (not 429) is final, network,
// 429, 503 drive_unreachable and other 5xx throw so the caller backs off and tries again. Session URLs are never logged.
public sealed partial class BackendClient
{
    /// <summary>POST {P}&lt;id&gt;/drive/session/: a new Google session for the registrant or the holder (a move job).</summary>
    public async Task<DriveCallResult> NewDriveSessionAsync(string deviceToken, string fileId, CancellationToken ct)
    {
        if (!ChatFiles.IsValidId(fileId))
        {
            return new DriveCallResult(DriveCallOutcome.Gone);
        }
        using var response = await SendAsDeviceAsync(HttpMethod.Post, ChatFilesPath + fileId + "/drive/session/", deviceToken, null, ct);
        if (await DriveRefusalAsync(response, ct) is { } refused)
        {
            return refused;
        }
        var body = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(body);
            return DriveSession.FromJson(doc.RootElement, DateTimeOffset.UtcNow) is { } session
                ? new DriveCallResult(DriveCallOutcome.Done, session)
                : throw new HttpRequestException("The backend returned an unexpected Drive session.");
        }
        catch (JsonException)
        {
            throw new HttpRequestException("The backend returned an unexpected Drive session.");
        }
    }

    /// <summary>POST {P}&lt;id&gt;/drive/done/ {drive_file_id}: the upload finished. Idempotent on the server.</summary>
    public async Task<DriveCallResult> DriveDoneAsync(string deviceToken, string fileId, string driveFileId, CancellationToken ct)
    {
        if (!ChatFiles.IsValidId(fileId) || !ValidDriveFileId(driveFileId))
        {
            return new DriveCallResult(DriveCallOutcome.Mismatch);
        }
        using var response = await SendAsDeviceAsync(HttpMethod.Post, ChatFilesPath + fileId + "/drive/done/", deviceToken,
            JsonBody(new DriveDoneRequest(driveFileId), BackendJsonContext.Default.DriveDoneRequest), ct);
        if (await DriveRefusalAsync(response, ct) is { } refused)
        {
            return refused;
        }
        return new DriveCallResult(DriveCallOutcome.Done, File: ChatFiles.FromJson(await response.Content.ReadAsStringAsync(ct)));
    }

    /// <summary>POST {P}&lt;id&gt;/drive/failed/ {reason}: network, quota, cancelled or other.</summary>
    public async Task<DriveCallResult> DriveFailedAsync(string deviceToken, string fileId, string reason, CancellationToken ct)
    {
        if (!ChatFiles.IsValidId(fileId))
        {
            return new DriveCallResult(DriveCallOutcome.Gone);
        }
        reason = reason is "network" or "quota" or "cancelled" ? reason : "other";
        using var response = await SendAsDeviceAsync(HttpMethod.Post, ChatFilesPath + fileId + "/drive/failed/", deviceToken,
            JsonBody(new DriveFailedRequest(reason), BackendJsonContext.Default.DriveFailedRequest), ct);
        return await DriveRefusalAsync(response, ct) ?? new DriveCallResult(DriveCallOutcome.Done);
    }

    /// <summary>
    /// GET {P}search/?q=&amp;kind=&amp;limit=: Drive files the member may use again. Empty when Drive isn't connected; null on a
    /// backend without the route (404/405) or another refusal. Throws on network errors, 429 and 5xx.
    /// </summary>
    public async Task<IReadOnlyList<DriveSearchResult>?> SearchDriveFilesAsync(string deviceToken, string query, string? kind, int limit,
        CancellationToken ct)
    {
        var q = (query ?? "").Trim();
        if (q.Length > 100)
        {
            q = q[..100];
        }
        var path = ChatFilesPath + "search/?q=" + Uri.EscapeDataString(q)
            + (kind is ChatFile.DocumentKind or ChatFile.ImageKind or ChatFile.VideoKind or ChatFile.AudioKind or ChatFile.FileKind ? "&kind=" + kind : "")
            + "&limit=" + Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture);
        using var response = await SendAsDeviceAsync(HttpMethod.Get, path, deviceToken, null, ct);
        var code = (int)response.StatusCode;
        if (code is >= 400 and < 500 and not 429)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        return DriveFiles.SearchFromJson(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// v1.8 · POST /api/tasks/&lt;id&gt;/attachments/ {file_ref}: a Drive file shared before goes on the task (v18 §3.8, C36).
    /// </summary>
    public async Task<(OwnTaskOutcome Outcome, string? Error)> AttachTaskFileRefAsync(string deviceToken, long taskId, string fileRef,
        CancellationToken ct) => await AttachTaskFileAsync(deviceToken, taskId, fileRef, ct, byRef: true);

    /// <summary>A Drive file id as the server checks it: <c>^[A-Za-z0-9_-]{10,128}$</c>.</summary>
    public static bool ValidDriveFileId(string? id) =>
        id is { Length: >= 10 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>The <c>upload</c> block of a registration answer, or null.</summary>
    internal static DriveSession? UploadOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("upload", out var u)
                ? DriveSession.FromJson(u, DateTimeOffset.UtcNow)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>{"code", "detail"}</c> of a v1.8 refusal; (null, null) when it has no code.</summary>
    internal static async Task<(string? Code, string? Detail)> ReadCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var e = doc.RootElement;
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                && c.GetString() is { Length: > 0 and <= 64 } code)
            {
                return (code, e.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
            }
        }
        catch (JsonException)
        {
            // not JSON
        }
        return (null, null);
    }

    /// <summary>Null on success; the final refusal; throws on network-like answers (429, 503 drive_unreachable, 5xx).</summary>
    private static async Task<DriveCallResult?> DriveRefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            return null;
        }
        if (status is 429 or >= 500)
        {
            response.EnsureSuccessStatusCode(); // throws: try again later
        }
        var (code, _) = await ReadCodeAsync(response, ct);
        var outcome = code switch
        {
            "already_on_drive" => DriveCallOutcome.AlreadyOnDrive,
            "drive_not_connected" or "drive_broken" => DriveCallOutcome.NotConnected,
            "too_many_tries" => DriveCallOutcome.TooManyTries,
            "drive_file_mismatch" => DriveCallOutcome.Mismatch,
            "not_movable" or "not_shared" => DriveCallOutcome.Gone,
            _ when response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone => DriveCallOutcome.Gone,
            _ => DriveCallOutcome.Refused,
        };
        return new DriveCallResult(outcome, Code: code);
    }
}
