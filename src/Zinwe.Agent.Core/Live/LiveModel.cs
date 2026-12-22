using System.Globalization;
using System.Text.Json;

namespace Zinwe.Agent.Core.Live;

// v1.7 · CHAT-02 / BE-01 · the live channel (contract core §3). Plain records and pure rules, so the client stays testable.

/// <summary>Where the live channel stands. <see cref="Synced"/> and <see cref="Polling"/> deliver events.</summary>
public enum LiveState
{
    Idle,
    Connecting,
    Synced,
    Polling,
    Down,
    Off,
    Unsupported,
    Stopped,
}

/// <summary>One event (§3.6 envelope). <see cref="Cursor"/> is null for a long-poll event (the batch carries it).</summary>
public sealed record LiveEvent(string Id, string Type, DateTimeOffset At, JsonElement Data, bool Fetch = false, string? Cursor = null);

/// <summary>A good ticket answer (§3.1).</summary>
public sealed record LiveTicket(
    string Ticket,
    string Transport,
    Uri? WsUrl,
    Uri? PollUrl,
    string? Head,
    string? Subject,
    int HeartbeatSeconds = 25,
    int ExpiresIn = 60)
{
    public bool PollOnly => Transport == "poll" || WsUrl is null;
}

public enum LiveTicketKind
{
    Ok,
    /// <summary>200 <c>enabled:false</c> or 403: live is off here; ask again after <see cref="LiveTicketResult.Wait"/>.</summary>
    Off,
    /// <summary>404 / 405: a backend older than 1.7 (no live channel). Today's polling stays.</summary>
    Unsupported,
    /// <summary>426: this app is too old for the live channel.</summary>
    Update,
    /// <summary>429: try again after <see cref="LiveTicketResult.Wait"/>.</summary>
    Retry,
    /// <summary>5xx, an unreadable answer, or no usable URL: back off.</summary>
    Failed,
}

public sealed record LiveTicketResult(LiveTicketKind Kind, LiveTicket? Ticket = null, string? Reason = null, TimeSpan? Wait = null);

public enum LivePollKind
{
    Ok,
    Resync,
    BadTicket,
    Off,
    Update,
    Retry,
    Failed,
}

public sealed record LivePollResult(
    LivePollKind Kind,
    IReadOnlyList<LiveEvent>? Events = null,
    string? Cursor = null,
    string? NextTicket = null,
    string? Reason = null,
    DateTimeOffset? ServerTime = null,
    TimeSpan? Wait = null);

/// <summary>The ticket and long-poll calls (implemented by <see cref="Backend.BackendClient"/>).</summary>
public interface ILiveServer
{
    /// <summary>POST /api/live/ticket/ with the Device token. Throws DeviceRejectedException on 401, transport errors as usual.</summary>
    Task<LiveTicketResult> LiveTicketAsync(string deviceToken, CancellationToken ct);

    /// <summary>GET poll_url?after=&amp;wait= with <c>Authorization: Live &lt;ticket&gt;</c>.</summary>
    Task<LivePollResult> LivePollAsync(Uri pollUrl, string ticket, string? cursor, int waitSeconds, CancellationToken ct);
}

/// <summary>Where events go: the service's existing syncs.</summary>
public interface ILiveSink
{
    void Apply(LiveEvent e);

    /// <summary><c>resync</c>: the cursor could not be served. Reload everything over REST.</summary>
    void Resync();
}

/// <summary>All the times of §3.13 / §7.3, as one object so tests can shrink them.</summary>
public sealed class LiveTimings
{
    /// <summary>No frame for this long: send a ping.</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>No frame this long after the ping: reconnect.</summary>
    public TimeSpan PongWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A socket open that long resets the backoff.</summary>
    public TimeSpan ResetAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The slow polls keep their stretch this long after the socket drops (§7.3: "down for more than 20 s").</summary>
    public TimeSpan StretchGrace { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>From the socket opening to <c>ready</c> (or the first frame).</summary>
    public TimeSpan ReadyWait { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ConnectWait { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>3 failed socket opens inside this window: long-poll.</summary>
    public TimeSpan FailWindow { get; init; } = TimeSpan.FromMinutes(2);

    public int FailLimit { get; init; } = 3;

    /// <summary>While long-polling after failures, try the socket again this often.</summary>
    public TimeSpan SocketRetry { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Polls at least this far apart (§3.4).</summary>
    public TimeSpan PollGap { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Under the HttpClient's 30 s timeout.</summary>
    public int PollWaitSeconds { get; init; } = 20;

    public TimeSpan OffRecheck { get; init; } = TimeSpan.FromMinutes(15);

    public TimeSpan UnsupportedRecheck { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan UpdateRecheck { get; init; } = TimeSpan.FromHours(6);

    /// <summary>4409 (replaced): no timer reconnect on the web; a service has no "visible again", so it waits this long or a nudge.</summary>
    public TimeSpan ReplacedRecheck { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// L74(1): the tray window being shown ends a 4409 wait (the Windows "visible again"), at most once per this gap, so
    /// two of the member's PCs both open never take the socket from each other again and again.
    /// </summary>
    public TimeSpan ShownGap { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>1012 (server restart): reconnect within this jitter.</summary>
    public TimeSpan RestartJitter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Network changes closer together than this count once (VPN, Hyper-V and flapping Wi-Fi fire bursts).</summary>
    public TimeSpan NudgeGap { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The cursor file is rewritten at most this often while events stream in (synced, hb, resync and the end of a run always write it).</summary>
    public TimeSpan StoreGap { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>... or after this many events, whichever comes first.</summary>
    public int StoreEvery { get; init; } = 50;
}

/// <summary>A frame over <see cref="ClientLiveSocket.MaxFrameBytes"/>: the socket is dropped, and it counts as a failed open.</summary>
public sealed class LiveFrameTooBigException(string message) : IOException(message);

/// <summary>§3.13 backoff: 1, 2, 4, 8, 16, 30 s cap, ±30% jitter; 4429 starts at 30 s.</summary>
public static class LiveBackoff
{
    public static readonly TimeSpan Cap = TimeSpan.FromSeconds(30);

    /// <param name="attempt">0 for the first wait.</param>
    /// <param name="random">0..1.</param>
    public static TimeSpan Next(int attempt, double random, bool tooMany = false)
    {
        var seconds = tooMany ? Cap.TotalSeconds : Math.Min(Cap.TotalSeconds, Math.Pow(2, Math.Clamp(attempt, 0, 10)));
        return TimeSpan.FromSeconds(seconds * (0.7 + (0.6 * Math.Clamp(random, 0, 1))));
    }
}

/// <summary>The rules for URLs a ticket hands out: never a clear-text socket or poll except on loopback (local dev).</summary>
public static class LiveUrls
{
    public static Uri? Socket(string? raw, Uri? backend)
    {
        var uri = Resolve(raw, backend);
        if (uri is null)
        {
            return null;
        }
        if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        {
            uri = new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
        }
        return uri.Scheme == "wss" || (uri.Scheme == "ws" && uri.IsLoopback) ? uri : null;
    }

    public static Uri? Poll(string? raw, Uri? backend)
    {
        var uri = Resolve(raw, backend);
        return uri is not null && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ? uri : null;
    }

    private static Uri? Resolve(string? raw, Uri? backend)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute) && absolute.Scheme is "ws" or "wss" or "http" or "https")
        {
            return absolute;
        }
        return backend is not null && raw.StartsWith('/') && Uri.TryCreate(backend, raw, out var relative) ? relative : null;
    }
}

/// <summary>Lenient readers for live JSON (cursors and ids come as strings; old or future servers may send numbers).</summary>
public static class LiveJson
{
    public static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    public static long? Long(JsonElement e, string name)
    {
        var text = Text(e, name);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    public static int? Int(JsonElement e, string name) => Long(e, name) is { } n ? (int)Math.Clamp(n, int.MinValue, int.MaxValue) : null;

    public static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public static DateTimeOffset? Time(JsonElement e, string name) =>
        Text(e, name) is { } t && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>An <c>ev</c> frame or a long-poll event. Null when it has no id or type.</summary>
    public static LiveEvent? Event(JsonElement e)
    {
        if (Text(e, "id") is not { Length: > 0 } id || Text(e, "type") is not { Length: > 0 } type)
        {
            return null;
        }
        var data = e.TryGetProperty("data", out var d) ? d.Clone() : default;
        return new LiveEvent(id, type, Time(e, "at") ?? DateTimeOffset.MinValue, data, Bool(e, "fetch"), Text(e, "cursor"));
    }
}
