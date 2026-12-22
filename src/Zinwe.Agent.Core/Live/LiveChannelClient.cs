using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;

namespace Zinwe.Agent.Core.Live;

/// <summary>
/// v1.7 · CHAT-02 / BE-01 · the service's live channel (contract core §3, C41/C42). One loop per connected identity:
/// <list type="number">
/// <item>a ticket with the Device token (§3.1); off / older backend / 426 = today's polling, asked again later;</item>
/// <item>a WebSocket with the ticket in the first frame (§3.3), resumed from the stored cursor; or the long-poll (§3.4)
///   when the ticket says so or 3 socket opens failed inside 2 minutes (the socket is tried again every 10 minutes);</item>
/// <item>each event is handed to the <see cref="ILiveSink"/> (deduped by id, the last 500), then its <c>cursor</c> is stored;</item>
/// <item>close codes and backoff as §3.13.</item>
/// </list>
/// The events only make the existing syncs pull sooner (and apply small chat lines at once): REST stays the truth, and
/// <see cref="Stretch"/> is how the service knows it may poll slowly (§7.3).
/// </summary>
public sealed class LiveChannelClient
{
    public const int SeenKeep = 500;

    private readonly ILiveServer _server;
    private readonly Func<ILiveSocket> _sockets;
    private readonly LiveCursorStore _store;
    private readonly ILiveSink _sink;
    private readonly ILogger _logger;
    private readonly LiveTimings _times;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly Func<double> _random;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly List<DateTimeOffset> _failures = [];

    private CancellationTokenSource _nudge = new();
    private LiveState _state = LiveState.Idle;
    private DateTimeOffset? _downAt;
    private DateTimeOffset _pollUntil = DateTimeOffset.MinValue;
    private string? _subject;
    private string? _cursor;
    private int _attempt;
    private (DateTimeOffset Server, DateTimeOffset Local)? _serverTime;
    private DateTimeOffset _softNudgeAt = DateTimeOffset.MinValue;
    private bool _serverWait; // waiting a time the server asked for (429 / 4429): a network change doesn't cut it
    private bool _replacedWait; // waiting after 4409: only a wake, the tray window shown (L74) or the 60 min timer end it
    private DateTimeOffset _shownAt = DateTimeOffset.MinValue;
    private string? _savedCursor;
    private DateTimeOffset _savedAt = DateTimeOffset.MinValue;
    private int _unsaved;

    public LiveChannelClient(
        ILiveServer server,
        Func<ILiveSocket> sockets,
        LiveCursorStore store,
        ILiveSink sink,
        ILogger<LiveChannelClient>? logger = null,
        LiveTimings? timings = null,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null,
        Func<double>? random = null)
    {
        _server = server;
        _sockets = sockets;
        _store = store;
        _sink = sink;
        _logger = logger ?? NullLogger<LiveChannelClient>.Instance;
        _times = timings ?? new LiveTimings();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _wait = wait ?? Task.Delay;
        _random = random ?? Random.Shared.NextDouble;
    }

    public LiveState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// §7.3: true while events flow (socket synced, or the long-poll answering), and for 20 s after they stop. The
    /// service then pulls the admin chat / tasks every 5 minutes and team chat every 5 minutes instead of 15 s / 3 s.
    /// </summary>
    public bool Stretch
    {
        get
        {
            lock (_lock)
            {
                return _state is LiveState.Synced or LiveState.Polling
                    || (_state is LiveState.Connecting or LiveState.Down && _downAt is { } down && _clock() - down <= _times.StretchGrace);
            }
        }
    }

    /// <summary>The server's clock (§3.8 "Time inside events"): the last <c>server_time</c> plus the local time since.</summary>
    public DateTimeOffset? ServerNow
    {
        get
        {
            lock (_lock)
            {
                return _serverTime is { } t ? t.Server + (_clock() - t.Local) : null;
            }
        }
    }

    /// <summary>The stored resume point (tests, diagnostics).</summary>
    public string? Cursor
    {
        get
        {
            lock (_lock)
            {
                return _cursor;
            }
        }
    }

    /// <summary>
    /// The PC woke from sleep (<paramref name="force"/> true: drop the connection and reconnect at once, backoff reset,
    /// whatever the state, §3.10) or the network changed (<paramref name="force"/> false: only cuts a backoff or a
    /// connect short while live is down, at most once per <see cref="LiveTimings.NudgeGap"/>). A network change never ends
    /// an Off / older-backend / 426 / 4409 wait: those ask again on their own timer or on a wake from sleep, so a PC with a
    /// busy adapter neither asks an old backend for tickets nor kicks the member's other sockets (4409) again and again.
    /// </summary>
    public void Nudge(bool force)
    {
        CancellationTokenSource old;
        lock (_lock)
        {
            if (!force)
            {
                var now = _clock();
                if (_state is not (LiveState.Down or LiveState.Connecting or LiveState.Idle) || _serverWait
                    || now - _softNudgeAt < _times.NudgeGap)
                {
                    return;
                }
                _softNudgeAt = now;
            }
            _attempt = 0;
            _failures.Clear();
            _pollUntil = DateTimeOffset.MinValue;
            old = _nudge;
            _nudge = new CancellationTokenSource();
        }
        old.Cancel();
        old.Dispose();
    }

    /// <summary>
    /// L74(1) · the member opened the tray window: the foreground trigger the web gets from "visible again". It ends a
    /// 4409 (replaced) wait so this PC takes the live socket back, at most once per <see cref="LiveTimings.ShownGap"/>; in
    /// any other state it does nothing (the 60-minute timer stays). True when it cut the wait.
    /// </summary>
    public bool Shown()
    {
        CancellationTokenSource old;
        lock (_lock)
        {
            var now = _clock();
            if (!_replacedWait || now - _shownAt < _times.ShownGap)
            {
                return false;
            }
            _shownAt = now;
            _attempt = 0;
            old = _nudge;
            _nudge = new CancellationTokenSource();
        }
        _logger.LogInformation("The tray window was shown: taking the live socket back after it was replaced");
        old.Cancel();
        old.Dispose();
        return true;
    }

    /// <summary>Another member on this PC, or the PC removed: forget the cursor and the ids seen.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _cursor = null;
            _subject = null;
            _savedCursor = null;
            _unsaved = 0;
            _seen.Clear();
            _seenOrder.Clear();
        }
        _store.Clear();
    }

    /// <summary>Runs until <paramref name="ct"/> ends, or the backend refuses this PC's token (the heartbeat owns that).</summary>
    public async Task RunAsync(string deviceToken, CancellationToken ct)
    {
        (_subject, _cursor) = _store.Load();
        lock (_lock)
        {
            _savedCursor = _cursor;
            _state = LiveState.Connecting; // a new run (another identity) never inherits the last run's stretch
            _downAt = null;
        }
        var fast401 = 0;
        while (!ct.IsCancellationRequested)
        {
            LiveTicketResult answer;
            try
            {
                answer = await _server.LiveTicketAsync(deviceToken, ct);
            }
            catch (DeviceRejectedException)
            {
                SetState(LiveState.Stopped);
                return;
            }
            catch (Exception e) when (IsTransport(e, ct))
            {
                _logger.LogDebug("Live ticket failed: {Error}", e.Message);
                SetState(LiveState.Down);
                await WaitAsync(Backoff(), ct);
                continue;
            }

            switch (answer.Kind)
            {
                case LiveTicketKind.Off:
                    LogOnce(LiveState.Off, "Live updates are off here ({Reason}): polling as before", answer.Reason ?? "off");
                    SetState(LiveState.Off);
                    await WaitAsync(answer.Wait ?? _times.OffRecheck, ct);
                    continue;
                case LiveTicketKind.Unsupported:
                    LogOnce(LiveState.Unsupported, "This backend has no live channel ({Reason}): polling as before", "older backend");
                    SetState(LiveState.Unsupported);
                    await WaitAsync(_times.UnsupportedRecheck, ct);
                    continue;
                case LiveTicketKind.Update:
                    LogOnce(LiveState.Off, "The live channel needs a newer app ({Reason}): polling as before", "426");
                    SetState(LiveState.Off);
                    await WaitAsync(_times.UpdateRecheck, ct);
                    continue;
                case LiveTicketKind.Retry:
                    SetState(LiveState.Down);
                    await ServerWaitAsync(answer.Wait ?? Backoff(tooMany: true), ct);
                    continue;
                case LiveTicketKind.Failed:
                    SetState(LiveState.Down);
                    await WaitAsync(Backoff(), ct);
                    continue;
            }

            var ticket = answer.Ticket!;
            TakeSubject(ticket);
            var poll = ticket.PollOnly || _clock() < _pollUntil;
            var end = poll && ticket.PollUrl is not null
                ? await PollAsync(ticket, ct)
                : await SocketAsync(ticket, ct);
            if (ct.IsCancellationRequested)
            {
                break;
            }
            if (end.Connected >= _times.ResetAfter)
            {
                _attempt = 0;
            }
            fast401 = end.Code == 4401 ? fast401 + 1 : 0;
            await AfterAsync(end, fast401, ct);
        }
    }

    /// <summary>What ended a socket or a long-poll run.</summary>
    /// <param name="Code">The close code; 0 = "try the socket again now" (long-poll's 10 minutes are up); 1006 = it broke.</param>
    /// <param name="Opened">False when the socket never reached <c>ready</c>.</param>
    private readonly record struct LiveEnd(int Code, bool Opened, TimeSpan Connected, TimeSpan? Wait = null);

    private async Task AfterAsync(LiveEnd end, int fast401, CancellationToken ct)
    {
        if (!end.Opened && end.Code != 0)
        {
            lock (_lock)
            {
                var now = _clock();
                _failures.Add(now);
                _failures.RemoveAll(f => now - f > _times.FailWindow);
                if (_failures.Count >= _times.FailLimit)
                {
                    _pollUntil = now + _times.SocketRetry;
                    _failures.Clear();
                    _logger.LogInformation("The live socket failed {Count} times: long-polling for a while", _times.FailLimit);
                }
            }
        }
        switch (end.Code)
        {
            case 0:
                return;
            case 1012:
                SetState(LiveState.Down);
                await WaitAsync(TimeSpan.FromMilliseconds(_times.RestartJitter.TotalMilliseconds * _random()), ct);
                return;
            case 4401:
                // A new ticket at once; a ticket call answering 401 stops the loop. Three in a row: back off.
                SetState(LiveState.Down);
                if (fast401 >= 3)
                {
                    await WaitAsync(Backoff(), ct);
                }
                return;
            case 4403:
                SetState(LiveState.Off);
                await WaitAsync(_times.OffRecheck, ct);
                return;
            case 4409:
                _logger.LogInformation("The live socket was replaced by a newer one for this member: polling as before");
                SetState(LiveState.Off);
                lock (_lock)
                {
                    _replacedWait = true;
                }
                try
                {
                    await WaitAsync(_times.ReplacedRecheck, ct);
                }
                finally
                {
                    lock (_lock)
                    {
                        _replacedWait = false;
                    }
                }
                return;
            case 4426:
                SetState(LiveState.Off);
                await WaitAsync(_times.UpdateRecheck, ct);
                return;
            case 4429:
                SetState(LiveState.Down);
                await ServerWaitAsync(end.Wait ?? Backoff(tooMany: true), ct);
                return;
            default:
                SetState(LiveState.Down);
                await WaitAsync(end.Wait ?? Backoff(), ct);
                return;
        }
    }

    private async Task<LiveEnd> SocketAsync(LiveTicket ticket, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, NudgeToken());
        var ct = linked.Token;
        SetState(LiveState.Connecting);
        using var socket = _sockets();
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(_times.ConnectWait);
                await socket.ConnectAsync(ticket.WsUrl!, connect.Token);
            }
            await socket.SendAsync(AuthFrame(ticket.Ticket, Cursor), ct);
        }
        catch (Exception e) when (IsSocketFault(e, outer))
        {
            _logger.LogDebug("Live socket open failed: {Error}", e.GetType().Name);
            socket.Abort();
            return new LiveEnd(ct.IsCancellationRequested ? 0 : 1006, false, TimeSpan.Zero); // 0 = nudged: again at once
        }

        var opened = false;
        DateTimeOffset? since = null;
        int? closing = null;
        TimeSpan Up() => since is { } s ? _clock() - s : TimeSpan.Zero;
        try
        {
            while (true)
            {
                var receive = socket.ReceiveAsync(ct);
                if (!await WithinAsync(receive, opened ? _times.Idle : _times.ReadyWait, ct))
                {
                    if (!opened)
                    {
                        socket.Abort();
                        Observe(receive);
                        return new LiveEnd(1006, false, TimeSpan.Zero);
                    }
                    await socket.SendAsync("{\"op\":\"ping\"}", ct);
                    if (!await WithinAsync(receive, _times.PongWait, ct))
                    {
                        _logger.LogDebug("Live socket silent after a ping: reconnecting");
                        socket.Abort();
                        Observe(receive);
                        return new LiveEnd(1006, true, Up());
                    }
                }
                var text = await receive;
                if (text is null)
                {
                    return new LiveEnd(socket.CloseCode ?? closing ?? 1006, opened || socket.CloseCode is >= 4000, Up());
                }
                if (Frame(text) is not { } frame)
                {
                    continue;
                }
                using (frame)
                {
                    var root = frame.RootElement;
                    switch (LiveJson.Text(root, "t"))
                    {
                        case "ready":
                            opened = true;
                            since = _clock();
                            ServerTime(root);
                            break;
                        case "ev":
                            opened = true;
                            if (LiveJson.Event(root) is { } e)
                            {
                                Apply(e);
                                Store(e.Cursor, flush: false);
                            }
                            break;
                        case "synced":
                            opened = true;
                            since ??= _clock();
                            Store(LiveJson.Text(root, "cursor"));
                            SetState(LiveState.Synced);
                            break;
                        case "resync":
                            _logger.LogInformation("Live resync ({Reason}): reloading over REST", LiveJson.Text(root, "reason"));
                            SafeResync();
                            Store(LiveJson.Text(root, "cursor"));
                            SetState(LiveState.Synced);
                            break;
                        case "hb":
                            ServerTime(root);
                            Store(LiveJson.Text(root, "cursor"));
                            break;
                        case "closing":
                            closing = LiveJson.Int(root, "code");
                            break;
                        case "error":
                            _logger.LogDebug("Live error frame: {Code}", LiveJson.Text(root, "code"));
                            break;
                    }
                }
            }
        }
        catch (LiveFrameTooBigException)
        {
            // Every reconnect from this cursor would meet the same frame: count it as a failed open, so three of them
            // switch to the long-poll, which moves past it.
            _logger.LogWarning("A live frame was over the size limit: reconnecting");
            socket.Abort();
            return new LiveEnd(1009, false, Up());
        }
        catch (Exception e) when (IsSocketFault(e, outer))
        {
            socket.Abort();
            return new LiveEnd(ct.IsCancellationRequested ? 0 : closing ?? 1006, opened, Up());
        }
        finally
        {
            Flush();
            LeaveSynced();
        }
    }

    private async Task<LiveEnd> PollAsync(LiveTicket ticket, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, NudgeToken());
        var ct = linked.Token;
        var started = _clock();
        var current = ticket.Ticket;
        var last = DateTimeOffset.MinValue;
        var answered = false;
        SetState(LiveState.Connecting);
        try
        {
            while (true)
            {
                if (!ticket.PollOnly && _clock() >= _pollUntil)
                {
                    return new LiveEnd(0, true, _clock() - started);
                }
                var gap = _times.PollGap - (_clock() - last);
                if (gap > TimeSpan.Zero)
                {
                    await Task.Delay(gap, ct);
                }
                last = _clock();
                LivePollResult result;
                try
                {
                    result = await _server.LivePollAsync(ticket.PollUrl!, current, Cursor, _times.PollWaitSeconds, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested && !outer.IsCancellationRequested)
                {
                    return new LiveEnd(0, true, TimeSpan.Zero); // nudged while the poll was held: start over at once, no backoff
                }
                catch (Exception e) when (IsTransport(e, outer))
                {
                    _logger.LogDebug("Live poll failed: {Error}", e.GetType().Name);
                    return new LiveEnd(1006, answered, answered ? _clock() - started : TimeSpan.Zero);
                }
                switch (result.Kind)
                {
                    case LivePollKind.Ok:
                    case LivePollKind.Resync:
                        answered = true;
                        if (result.Kind == LivePollKind.Resync)
                        {
                            SafeResync();
                        }
                        foreach (var e in result.Events ?? [])
                        {
                            Apply(e);
                        }
                        Store(result.Cursor);
                        if (result.ServerTime is { } at)
                        {
                            lock (_lock)
                            {
                                _serverTime = (at, _clock());
                            }
                        }
                        current = result.NextTicket ?? current;
                        SetState(LiveState.Polling);
                        break;
                    case LivePollKind.BadTicket:
                        return new LiveEnd(4401, true, _clock() - started);
                    case LivePollKind.Off:
                        return new LiveEnd(4403, true, _clock() - started);
                    case LivePollKind.Update:
                        return new LiveEnd(4426, true, _clock() - started);
                    case LivePollKind.Retry:
                        return new LiveEnd(4429, true, _clock() - started, result.Wait);
                    default:
                        return new LiveEnd(1006, answered, _clock() - started);
                }
            }
        }
        catch (OperationCanceledException) when (!outer.IsCancellationRequested)
        {
            return new LiveEnd(0, true, TimeSpan.Zero); // nudged: start over at once
        }
        finally
        {
            Flush();
            LeaveSynced();
        }
    }

    private void Apply(LiveEvent e)
    {
        lock (_lock)
        {
            if (!_seen.Add(e.Id))
            {
                return; // at least once: a replayed or doubled id was applied already
            }
            _seenOrder.Enqueue(e.Id);
            while (_seenOrder.Count > SeenKeep)
            {
                _seen.Remove(_seenOrder.Dequeue());
            }
        }
        try
        {
            _sink.Apply(e);
        }
        catch (Exception ex)
        {
            // One bad payload must not end the channel, and its pull must not be lost (its cursor moves on): every
            // sync is woken, as on a resync, so REST picks the change up now rather than at the 5-minute pull.
            _logger.LogWarning("Applying live event {Type} failed: {Error}", e.Type, ex.GetType().Name);
            SafeResync();
        }
    }

    private void SafeResync()
    {
        try
        {
            _sink.Resync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Live resync failed: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The cursor goes to disk only after the frame was applied (§3.8). While events stream in (<paramref name="flush"/>
    /// false) the file is rewritten at most once per <see cref="LiveTimings.StoreGap"/> or <see cref="LiveTimings.StoreEvery"/>
    /// events, so a 500-row replay is not 500 file replaces; synced, hb, resync, polls and the end of a run always write.
    /// A crash may replay a second of events: they are harmless again (newer-wins rules, pulls).
    /// </summary>
    private void Store(string? cursor, bool flush = true)
    {
        string? subject;
        string? save;
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(cursor) && cursor != _cursor)
            {
                _cursor = cursor;
                _unsaved++;
            }
            var now = _clock();
            if (_cursor is null || _cursor == _savedCursor
                || (!flush && _unsaved < _times.StoreEvery && now - _savedAt < _times.StoreGap))
            {
                return;
            }
            save = _savedCursor = _cursor;
            _savedAt = now;
            _unsaved = 0;
            subject = _subject;
        }
        _store.Save(subject, save);
    }

    private void Flush() => Store(null);

    /// <summary>A new subject (or no stored cursor) starts from the ticket's head.</summary>
    private void TakeSubject(LiveTicket ticket)
    {
        string? head = null;
        lock (_lock)
        {
            if (ticket.Subject is { } subject && subject != _subject)
            {
                _subject = subject;
                _cursor = null;
                _savedCursor = null;
                _seen.Clear();
                _seenOrder.Clear();
            }
            if (_cursor is null && ticket.Head is { Length: > 0 })
            {
                head = ticket.Head;
            }
        }
        if (head is not null)
        {
            Store(head);
        }
    }

    private void ServerTime(JsonElement root)
    {
        if (LiveJson.Time(root, "server_time") is { } at)
        {
            lock (_lock)
            {
                _serverTime = (at, _clock());
            }
        }
    }

    private void SetState(LiveState state)
    {
        lock (_lock)
        {
            if (state is LiveState.Synced or LiveState.Polling)
            {
                _downAt = null;
            }
            else if (state is LiveState.Off or LiveState.Unsupported or LiveState.Stopped or LiveState.Idle)
            {
                _downAt = null; // live is off: back to today's polling at once
            }
            _state = state;
        }
    }

    private void LeaveSynced()
    {
        lock (_lock)
        {
            if (_state is LiveState.Synced or LiveState.Polling)
            {
                _downAt = _clock();
                _state = LiveState.Down;
            }
        }
    }

    private void LogOnce(LiveState state, string message, string reason)
    {
        if (State != state)
        {
#pragma warning disable CA2254 // the three messages are constants
            _logger.LogInformation(message, reason);
#pragma warning restore CA2254
        }
    }

    private TimeSpan Backoff(bool tooMany = false)
    {
        int attempt;
        lock (_lock)
        {
            attempt = _attempt++;
        }
        return LiveBackoff.Next(attempt, _random(), tooMany);
    }

    private CancellationToken NudgeToken()
    {
        lock (_lock)
        {
            return _nudge.Token;
        }
    }

    /// <summary>A wait the server asked for (too many requests): only a wake from sleep cuts it.</summary>
    private async Task ServerWaitAsync(TimeSpan delay, CancellationToken ct)
    {
        lock (_lock)
        {
            _serverWait = true;
        }
        try
        {
            await WaitAsync(delay, ct);
        }
        finally
        {
            lock (_lock)
            {
                _serverWait = false;
            }
        }
    }

    /// <summary>A wait between runs that a nudge cuts short.</summary>
    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, NudgeToken());
        try
        {
            await _wait(delay, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // nudged
        }
    }

    private static async Task<bool> WithinAsync(Task task, TimeSpan limit, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(limit, timer.Token);
        var first = await Task.WhenAny(task, delay);
        await timer.CancelAsync();
        if (first != task)
        {
            ct.ThrowIfCancellationRequested();
        }
        return first == task;
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static JsonDocument? Frame(string text)
    {
        try
        {
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }
            doc.Dispose();
        }
        catch (JsonException)
        {
            // not a frame
        }
        return null;
    }

    internal static string AuthFrame(string ticket, string? cursor)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("op", "auth");
            w.WriteString("ticket", ticket);
            if (cursor is not null)
            {
                w.WriteString("cursor", cursor);
            }
            w.WriteStartObject("client");
            w.WriteString("app", "windows");
            w.WriteString("version", AgentInfo.Version);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool IsTransport(Exception e, CancellationToken ct) =>
        e is HttpRequestException or IOException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested);

    private static bool IsSocketFault(Exception e, CancellationToken outer) =>
        e is WebSocketException or IOException or HttpRequestException or InvalidOperationException or JsonException
        || (e is OperationCanceledException && !outer.IsCancellationRequested);
}
