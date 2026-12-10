using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Zinwe.Agent.Core.Live;

namespace Zinwe.Agent.Core.Backend;

// v1.7 · CHAT-02 / BE-01 · the live channel's two HTTP calls (contract core §3.1 ticket, §3.4 long-poll). Read leniently
// with JsonDocument (cursors are strings, a future server may send numbers); nothing here is in BackendJsonContext.
public sealed partial class BackendClient : ILiveServer
{
    public const string LiveTicketPath = "api/live/ticket/";

    private static readonly byte[] LiveTicketBody = """{"client":"windows"}"""u8.ToArray();

    public async Task<LiveTicketResult> LiveTicketAsync(string deviceToken, CancellationToken ct)
    {
        var body = new ByteArrayContent(LiveTicketBody);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var response = await SendAsDeviceAsync(HttpMethod.Post, LiveTicketPath, deviceToken, body, ct); // 401 throws
        var code = (int)response.StatusCode;
        switch (code)
        {
            case 404 or 405:
                return new LiveTicketResult(LiveTicketKind.Unsupported);
            case 403:
                return new LiveTicketResult(LiveTicketKind.Off, Reason: "forbidden");
            case 426:
                return new LiveTicketResult(LiveTicketKind.Update);
            case 429:
                return new LiveTicketResult(LiveTicketKind.Retry, Wait: await RetryAfterAsync(response, ct));
            case >= 400:
                return new LiveTicketResult(LiveTicketKind.Failed, Reason: code.ToString(CultureInfo.InvariantCulture));
        }
        using var doc = await ReadDocumentAsync(response, ct);
        if (doc is null)
        {
            return new LiveTicketResult(LiveTicketKind.Failed, Reason: "unreadable");
        }
        var root = doc.RootElement;
        if (!LiveJson.Bool(root, "enabled"))
        {
            var recheck = LiveJson.Int(root, "recheck_s") is { } s and > 0 ? TimeSpan.FromSeconds(Math.Clamp(s, 60, 86_400)) : (TimeSpan?)null;
            return new LiveTicketResult(LiveTicketKind.Off, Reason: LiveJson.Text(root, "reason") ?? "off", Wait: recheck);
        }
        if (LiveJson.Text(root, "ticket") is not { Length: > 0 } ticket)
        {
            return new LiveTicketResult(LiveTicketKind.Failed, Reason: "no ticket");
        }
        var transport = LiveJson.Text(root, "transport") ?? "ws";
        var ws = transport == "poll" ? null : LiveUrls.Socket(LiveJson.Text(root, "ws_url"), _http.BaseAddress);
        var poll = LiveUrls.Poll(LiveJson.Text(root, "poll_url"), _http.BaseAddress);
        if (ws is null && poll is null)
        {
            return new LiveTicketResult(LiveTicketKind.Failed, Reason: "no safe url");
        }
        return new LiveTicketResult(LiveTicketKind.Ok, new LiveTicket(
            ticket, ws is null ? "poll" : transport, ws, poll, LiveJson.Text(root, "head"), LiveJson.Text(root, "subject"),
            LiveJson.Int(root, "heartbeat_s") ?? 25, LiveJson.Int(root, "expires_in") ?? 60));
    }

    public async Task<LivePollResult> LivePollAsync(Uri pollUrl, string ticket, string? cursor, int waitSeconds, CancellationToken ct)
    {
        var query = $"after={Uri.EscapeDataString(cursor ?? "0")}&wait={Math.Clamp(waitSeconds, 0, 25).ToString(CultureInfo.InvariantCulture)}";
        var uri = new UriBuilder(pollUrl) { Query = string.IsNullOrEmpty(pollUrl.Query) ? query : pollUrl.Query.TrimStart('?') + "&" + query }.Uri;
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.Authorization = new AuthenticationHeaderValue("Live", ticket);
        using var response = await _http.SendAsync(message, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                return new LivePollResult(LivePollKind.BadTicket);
            case HttpStatusCode.Forbidden or HttpStatusCode.NotFound:
                return new LivePollResult(LivePollKind.Off);
            case (HttpStatusCode)426:
                return new LivePollResult(LivePollKind.Update);
            case HttpStatusCode.TooManyRequests:
                return new LivePollResult(LivePollKind.Retry, Wait: await RetryAfterAsync(response, ct));
        }
        if (!response.IsSuccessStatusCode)
        {
            return new LivePollResult(LivePollKind.Failed);
        }
        using var doc = await ReadDocumentAsync(response, ct);
        if (doc is null)
        {
            return new LivePollResult(LivePollKind.Failed);
        }
        var root = doc.RootElement;
        var next = LiveJson.Text(root, "next_ticket");
        var serverTime = LiveJson.Time(root, "server_time");
        if (LiveJson.Bool(root, "resync"))
        {
            return new LivePollResult(LivePollKind.Resync, [], LiveJson.Text(root, "cursor"), next, LiveJson.Text(root, "reason"), serverTime);
        }
        var events = new List<LiveEvent>();
        if (root.TryGetProperty("events", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            events.AddRange(list.EnumerateArray().Select(LiveJson.Event).OfType<LiveEvent>());
        }
        return new LivePollResult(LivePollKind.Ok, events, LiveJson.Text(root, "cursor"), next, null, serverTime);
    }

    /// <summary><c>retry_after</c> in the body, else the Retry-After header, else 30 s (capped at 10 minutes).</summary>
    private static async Task<TimeSpan> RetryAfterAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var doc = await ReadDocumentAsync(response, ct);
        var seconds = doc is null ? null : LiveJson.Int(doc.RootElement, "retry_after");
        seconds ??= response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalSeconds : null;
        return TimeSpan.FromSeconds(Math.Clamp(seconds ?? 30, 1, 600));
    }

    private static async Task<JsonDocument?> ReadDocumentAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (text.Length is 0 or > 4 * 1024 * 1024)
            {
                return null;
            }
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
