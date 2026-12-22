using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Live;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Core.Tests;

/// <summary>A scripted WebSocket: frames are queued by the test; <see cref="Close"/> ends it with a code.</summary>
internal sealed class FakeLiveSocket : ILiveSocket
{
    private readonly Channel<string?> _frames = Channel.CreateUnbounded<string?>();
    private int? _closeCode;

    public List<string> Sent { get; } = [];
    public Uri? Uri { get; private set; }
    public bool ConnectFails { get; init; }
    public bool Aborted { get; private set; }
    public int? CloseCode { get; private set; }

    public FakeLiveSocket Frame(string json)
    {
        _frames.Writer.TryWrite(json);
        return this;
    }

    public FakeLiveSocket Close(int code)
    {
        _closeCode = code;
        _frames.Writer.TryWrite(null);
        return this;
    }

    public Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        if (ConnectFails)
        {
            throw new WebSocketException("refused");
        }
        Uri = uri;
        return Task.CompletedTask;
    }

    public Task SendAsync(string text, CancellationToken ct)
    {
        Sent.Add(text);
        return Task.CompletedTask;
    }

    /// <summary>A frame that stands for one over the 1 MB cap (the real socket throws this).</summary>
    public const string TooBig = "!too-big";

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var frame = await _frames.Reader.ReadAsync(ct);
        if (frame == TooBig)
        {
            throw new LiveFrameTooBigException("A live frame was too big.");
        }
        if (frame is null)
        {
            CloseCode = _closeCode;
        }
        return frame;
    }

    public void Abort()
    {
        Aborted = true;
        _frames.Writer.TryComplete();
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeLiveServer : ILiveServer
{
    public Queue<Func<LiveTicketResult>> Tickets { get; } = new();
    public Queue<LivePollResult> Polls { get; } = new();
    public int TicketCalls { get; private set; }
    public List<(string Ticket, string? Cursor)> PollCalls { get; } = [];

    public Task<LiveTicketResult> LiveTicketAsync(string deviceToken, CancellationToken ct)
    {
        TicketCalls++;
        return Task.FromResult(Tickets.Count > 0 ? Tickets.Dequeue()() : new LiveTicketResult(LiveTicketKind.Failed));
    }

    public Task<LivePollResult> LivePollAsync(Uri pollUrl, string ticket, string? cursor, int waitSeconds, CancellationToken ct)
    {
        PollCalls.Add((ticket, cursor));
        return Task.FromResult(Polls.Count > 0 ? Polls.Dequeue() : new LivePollResult(LivePollKind.Failed));
    }
}

internal sealed class RecordingSink : ILiveSink
{
    public List<string> Applied { get; } = [];
    public int Resyncs { get; private set; }
    public Action<LiveEvent>? OnApply { get; set; }

    public void Apply(LiveEvent e)
    {
        Applied.Add(e.Id);
        OnApply?.Invoke(e);
    }

    public void Resync() => Resyncs++;
}

/// <summary>
/// v1.7 · CHAT-02 / BE-01 · the service's live client (contract core §3, C41/C42): ticket → socket → ready / replay /
/// synced, the cursor stored after apply and kept across restarts, dedupe, resync, close codes and backoff (§3.13),
/// long-poll after 3 failed opens, the §7.3 stretch, and the HTTP calls.
/// </summary>
public sealed class LiveChannelTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeLiveServer _server = new();
    private readonly RecordingSink _sink = new();
    private readonly Queue<FakeLiveSocket> _sockets = new();
    private readonly List<TimeSpan> _waits = [];
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(20));
    private DateTimeOffset _now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
    private int _stopAfterWaits = 1;

    public void Dispose()
    {
        _cts.Dispose();
        _dir.Dispose();
    }

    private static readonly LiveTimings Quick = new()
    {
        Idle = TimeSpan.FromMilliseconds(80),
        PongWait = TimeSpan.FromMilliseconds(80),
        ReadyWait = TimeSpan.FromSeconds(5),
        PollGap = TimeSpan.Zero,
    };

    private LiveCursorStore Store() => new(_dir.Path);

    private LiveChannelClient Client(LiveTimings? timings = null) => new(
        _server, () => _sockets.Count > 0 ? _sockets.Dequeue() : new FakeLiveSocket { ConnectFails = true }, Store(), _sink,
        NullLogger<LiveChannelClient>.Instance, timings ?? Quick, () => _now,
        (d, ct) =>
        {
            _waits.Add(d);
            if (_waits.Count >= _stopAfterWaits)
            {
                _cts.Cancel();
            }
            return Task.CompletedTask;
        },
        () => 0.5);

    private static LiveTicketResult Ok(string transport = "ws", string? head = "10", string subject = "m4", string ticket = "tk1") =>
        new(LiveTicketKind.Ok, new LiveTicket(ticket, transport, transport == "poll" ? null : new Uri("wss://live.test/live/ws"),
            new Uri("https://live.test/live/poll"), head, subject));

    private static string Ev(string id, string cursor, string type = "chat.read", string data = "{}") =>
        $$"""{"t":"ev","id":"{{id}}","cursor":"{{cursor}}","type":"{{type}}","at":"2026-12-10T09:29:58Z","data":{{data}}}""";

    private async Task RunAsync(LiveChannelClient client)
    {
        try
        {
            await client.RunAsync("tok", _cts.Token);
        }
        catch (OperationCanceledException)
        {
            // the test ended the run
        }
    }

    [Fact]
    public async Task Ticket_then_socket_auth_replay_and_synced_apply_each_event_once_and_store_the_cursor()
    {
        var socket = new FakeLiveSocket()
            .Frame("""{"t":"ready","subject":"m4","cursor":"10","heartbeat_s":25,"server_time":"2026-12-10T09:30:00Z"}""")
            .Frame(Ev("11", "11"))
            .Frame(Ev("11", "11")) // at least once: the same id again
            .Frame(Ev("12", "12"))
            .Frame("""{"t":"synced","cursor":"12","replayed":2}""");
        LiveState? stateAtSynced = null;
        var client = Client();
        _sink.OnApply = _ => stateAtSynced = client.State;
        socket.Close(1000);
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok());

        await RunAsync(client);

        Assert.Equal(new Uri("wss://live.test/live/ws"), socket.Uri);
        using var auth = JsonDocument.Parse(socket.Sent[0]);
        Assert.Equal(("auth", "tk1", "10", "windows"), (auth.RootElement.GetProperty("op").GetString(), auth.RootElement.GetProperty("ticket").GetString(),
            auth.RootElement.GetProperty("cursor").GetString(), auth.RootElement.GetProperty("client").GetProperty("app").GetString()));
        Assert.Equal(["11", "12"], _sink.Applied);
        Assert.Equal(LiveState.Connecting, stateAtSynced); // replay runs before `synced`
        Assert.Equal("12", client.Cursor);
        Assert.Equal(("m4", "12"), Store().Load());
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero), client.ServerNow);
    }

    [Fact]
    public async Task A_restart_resumes_from_the_stored_cursor_and_a_new_member_starts_from_the_head()
    {
        Store().Save("m4", "57");
        var socket = new FakeLiveSocket().Close(1000);
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok(head: "90"));
        await RunAsync(Client());
        Assert.Contains("\"cursor\":\"57\"", socket.Sent[0], StringComparison.Ordinal);

        _waits.Clear();
        var other = new FakeLiveSocket().Close(1000);
        _sockets.Enqueue(other);
        _server.Tickets.Enqueue(() => Ok(head: "90", subject: "m9"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new LiveChannelClient(_server, () => other, Store(), _sink, null, Quick, () => _now, (d, ct) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        }, () => 0.5);
        try
        {
            await client.RunAsync("tok", cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        Assert.Contains("\"cursor\":\"90\"", other.Sent[0], StringComparison.Ordinal);
        Assert.Equal(("m9", "90"), Store().Load());
    }

    [Fact]
    public async Task Resync_reloads_over_rest_and_stores_its_cursor_and_hb_moves_the_cursor()
    {
        var socket = new FakeLiveSocket()
            .Frame("""{"t":"ready","subject":"m4","cursor":"10"}""")
            .Frame("""{"t":"resync","reason":"cursor_too_old","cursor":"500"}""")
            .Frame("""{"t":"hb","cursor":"502","server_time":"2026-12-10T09:31:00Z"}""")
            .Close(1000);
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok());
        var client = Client();
        await RunAsync(client);
        Assert.Equal(1, _sink.Resyncs);
        Assert.Equal("502", client.Cursor);
    }

    [Fact]
    public async Task A_bad_event_does_not_end_the_channel_and_its_cursor_still_moves()
    {
        _sink.OnApply = e => throw new InvalidOperationException("boom");
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame(Ev("11", "11")).Frame(Ev("12", "12")).Close(1000));
        _server.Tickets.Enqueue(() => Ok());
        var client = Client();
        await RunAsync(client);
        Assert.Equal(["11", "12"], _sink.Applied);
        Assert.Equal("12", client.Cursor);
        Assert.Equal(2, _sink.Resyncs); // its pull is not lost: every sync is woken, as on a resync
        Assert.Equal(("m4", "12"), Store().Load()); // the end of the run writes the cursor
    }

    // ---- Fix round (wave 4 review) ---------------------------------------------------------------------------

    [Fact]
    public async Task Events_streaming_in_write_the_cursor_file_at_most_once_a_second_and_synced_always_writes()
    {
        var socket = new FakeLiveSocket().Frame("""{"t":"ready","subject":"m4"}""");
        for (var i = 11; i <= 15; i++)
        {
            socket.Frame(Ev(i.ToString(System.Globalization.CultureInfo.InvariantCulture), i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        socket.Frame("""{"t":"synced","cursor":"15","replayed":5}""").Close(1000);
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok());
        var onDisk = new List<string?>();
        _sink.OnApply = e =>
        {
            onDisk.Add(Store().Load().Cursor);
            if (e.Id == "14")
            {
                _now += TimeSpan.FromSeconds(2);
            }
        };

        await RunAsync(Client());

        // 10 = the head, written as the run starts; 11-13 come inside that second and wait; once a second has passed
        // (during 14), 14 is written; 15 waits again, and `synced` writes it.
        Assert.Equal(["10", "10", "10", "10", "14"], onDisk);
        Assert.Equal(("m4", "15"), Store().Load());
    }

    [Fact]
    public async Task A_frame_over_the_size_limit_counts_as_a_failed_open_so_the_long_poll_moves_past_it()
    {
        _stopAfterWaits = 4;
        for (var i = 0; i < 3; i++)
        {
            _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame(FakeLiveSocket.TooBig));
            _server.Tickets.Enqueue(() => Ok());
        }
        _server.Tickets.Enqueue(() => Ok(ticket: "tk-poll"));
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.Ok, [new LiveEvent("31", "chat.read", _now, default)], "31", "tk-next"));
        var client = Client();

        await RunAsync(client);

        Assert.Equal("tk-poll", _server.PollCalls[0].Ticket);
        Assert.Contains("31", _sink.Applied);
        Assert.Equal([1d, 2, 4], _waits.Take(3).Select(w => w.TotalSeconds));
    }

    private LiveChannelClient Hanging(ILiveServer? server = null) => new(server ?? _server, () => new FakeLiveSocket(), Store(), _sink, null,
        Quick, () => _now, (d, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), () => 0.5);

    private async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(5);
        }
        Assert.True(done());
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("off")]
    [InlineData("4409")]
    [InlineData("4429")] // the server asked for the wait
    public async Task A_network_change_never_cuts_an_off_older_backend_or_replaced_wait_but_waking_from_sleep_does(string why)
    {
        _server.Tickets.Enqueue(() => why switch
        {
            "unsupported" => new LiveTicketResult(LiveTicketKind.Unsupported),
            "off" => new LiveTicketResult(LiveTicketKind.Off, Reason: "plan"),
            _ => Ok(),
        });
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"10"}""").Close(why == "4429" ? 4429 : 4409));
        var client = new LiveChannelClient(_server, () => _sockets.Dequeue(), Store(), _sink, null, Quick, () => _now,
            (d, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), () => 0.5);
        var run = RunAsync(client);
        await UntilAsync(() => client.State is LiveState.Off or LiveState.Unsupported || (why == "4429" && client.State == LiveState.Down));
        await Task.Delay(20);

        client.Nudge(force: false); // VPN / Hyper-V adapter churn
        await Task.Delay(100);
        Assert.Equal(1, _server.TicketCalls);

        client.Nudge(force: true); // the PC woke up
        await UntilAsync(() => _server.TicketCalls == 2);
        _cts.Cancel();
        await run;
    }

    [Fact]
    public async Task The_tray_window_shown_ends_a_replaced_wait_once_per_gap_and_nothing_else()
    {
        _server.Tickets.Enqueue(() => Ok());
        _server.Tickets.Enqueue(() => Ok());
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"10"}""").Close(4409));
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"11"}""").Close(4409));
        var client = new LiveChannelClient(_server, () => _sockets.Dequeue(), Store(), _sink, null, Quick, () => _now,
            (d, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), () => 0.5);
        Assert.False(client.Shown()); // not replaced: nothing to cut
        var run = RunAsync(client);
        await UntilAsync(() => client.State == LiveState.Off);
        await Task.Delay(20);

        Assert.True(client.Shown()); // L74(1): the foreground trigger takes the socket back at once
        await UntilAsync(() => _server.TicketCalls == 2 && client.State == LiveState.Off);
        await Task.Delay(20);
        Assert.False(client.Shown()); // replaced again within the gap: wait the timer (no ping-pong between two PCs)
        await Task.Delay(100);
        Assert.Equal(2, _server.TicketCalls);

        _now += new LiveTimings().ShownGap;
        Assert.True(client.Shown());
        _cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Network_changes_cut_a_backoff_short_once_per_10_s()
    {
        var client = Hanging();
        var run = RunAsync(client); // every ticket fails: Down, waiting a backoff
        await UntilAsync(() => _server.TicketCalls == 1 && client.State == LiveState.Down);
        await Task.Delay(20);

        client.Nudge(force: false);
        await UntilAsync(() => _server.TicketCalls == 2);
        await Task.Delay(20);
        client.Nudge(force: false); // the same burst
        await Task.Delay(100);
        Assert.Equal(2, _server.TicketCalls);

        _now += TimeSpan.FromSeconds(11);
        client.Nudge(force: false);
        await UntilAsync(() => _server.TicketCalls == 3);
        _cts.Cancel();
        await run;
    }

    private sealed class HeldPollServer(FakeLiveServer inner) : ILiveServer
    {
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LiveTicketResult> LiveTicketAsync(string deviceToken, CancellationToken ct) => inner.LiveTicketAsync(deviceToken, ct);

        public async Task<LivePollResult> LivePollAsync(Uri pollUrl, string ticket, string? cursor, int waitSeconds, CancellationToken ct)
        {
            Held.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new LivePollResult(LivePollKind.Failed);
        }
    }

    [Fact]
    public async Task A_nudge_while_a_poll_is_held_starts_over_at_once_without_a_backoff_or_a_failure()
    {
        _server.Tickets.Enqueue(() => Ok(transport: "poll", ticket: "p1"));
        _server.Tickets.Enqueue(() =>
        {
            _cts.Cancel();
            return new LiveTicketResult(LiveTicketKind.Failed);
        });
        var held = new HeldPollServer(_server);
        var waits = new List<TimeSpan>();
        var client = new LiveChannelClient(held, () => new FakeLiveSocket(), Store(), _sink, null, Quick, () => _now,
            (d, ct) =>
            {
                waits.Add(d);
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }, () => 0.5);
        var run = RunAsync(client);
        await held.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.Nudge(force: true);
        await run;

        Assert.Equal(2, _server.TicketCalls); // straight to a new ticket: no backoff (it would wait for ever here)
        Assert.Single(waits); // only the failed second ticket's backoff
    }

    [Fact]
    public async Task No_log_line_carries_the_ticket_or_the_device_token()
    {
        var logs = new ListLoggerFactory();
        _stopAfterWaits = 5;
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame(Ev("11", "11")).Frame("""{"t":"error","code":"bad_room"}""")
            .Frame("""{"t":"resync","reason":"cursor_too_old","cursor":"500"}""").Close(4401));
        _server.Tickets.Enqueue(() => Ok(ticket: "v1.ticket-secret-xyz"));
        _sockets.Enqueue(new FakeLiveSocket { ConnectFails = true });
        _server.Tickets.Enqueue(() => Ok(ticket: "v1.ticket-secret-xyz"));
        _server.Tickets.Enqueue(() => Ok(transport: "poll", ticket: "v1.ticket-secret-xyz"));
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.BadTicket));
        _sink.OnApply = _ => throw new InvalidOperationException("boom");
        var client = new LiveChannelClient(_server, () => _sockets.Count > 0 ? _sockets.Dequeue() : new FakeLiveSocket { ConnectFails = true },
            Store(), _sink, new Logger<LiveChannelClient>(logs), Quick, () => _now,
            (d, ct) =>
            {
                _waits.Add(d);
                if (_waits.Count >= _stopAfterWaits)
                {
                    _cts.Cancel();
                }
                return Task.CompletedTask;
            }, () => 0.5);

        try
        {
            await client.RunAsync("device-token-secret-abc", _cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        Assert.NotEmpty(logs.Entries);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1000, 0.7, 1.3)] // backoff from 1 s (jitter 0.5 here = 1 s)
    [InlineData(4400, 0.7, 1.3)]
    [InlineData(1012, 0, 5)] // server restart: within 5 s
    [InlineData(4429, 21, 39)] // too many: from 30 s
    public async Task Close_codes_wait_as_the_contract_says(int code, double min, double max)
    {
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Close(code));
        _server.Tickets.Enqueue(() => Ok());
        await RunAsync(Client());
        var wait = Assert.Single(_waits).TotalSeconds;
        Assert.InRange(wait, min, max);
    }

    [Fact]
    public async Task Close_4401_gets_a_new_ticket_at_once_and_a_401_on_the_ticket_stops()
    {
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"closing","code":4401,"reason":"signed_out"}""").Close(4401));
        _server.Tickets.Enqueue(() => Ok());
        _server.Tickets.Enqueue(() => throw new DeviceRejectedException("removed"));
        var client = Client();
        await RunAsync(client);
        Assert.Equal(2, _server.TicketCalls);
        Assert.Empty(_waits);
        Assert.Equal(LiveState.Stopped, client.State);
        Assert.False(client.Stretch);
    }

    [Theory]
    [InlineData(4403, 15 * 60)]
    [InlineData(4409, 60 * 60)]
    [InlineData(4426, 6 * 3600)]
    public async Task Off_replaced_and_update_codes_go_back_to_polling_and_ask_again_later(int code, int seconds)
    {
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"10"}""").Close(code));
        _server.Tickets.Enqueue(() => Ok());
        var client = Client();
        await RunAsync(client);
        Assert.Equal(TimeSpan.FromSeconds(seconds), Assert.Single(_waits));
        Assert.False(client.Stretch); // live is off: 15 s / 3 s polling at once
    }

    [Fact]
    public async Task Backoff_doubles_to_a_30_s_cap_and_a_long_connection_resets_it()
    {
        Assert.Equal([1d, 2, 4, 8, 16, 30, 30], Enumerable.Range(0, 7).Select(a => LiveBackoff.Next(a, 0.5).TotalSeconds));
        Assert.Equal(0.7, LiveBackoff.Next(0, 0).TotalSeconds, 3);
        Assert.Equal(1.3, LiveBackoff.Next(0, 1).TotalSeconds, 3);
        Assert.Equal(30, LiveBackoff.Next(0, 0.5, tooMany: true).TotalSeconds);

        // Two quick drops back off 1 s then 2 s; a socket that stayed 60 s starts again from 1 s.
        _stopAfterWaits = 3;
        var client = Client();
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Close(1000));
        _sockets.Enqueue(new FakeLiveSocket().Frame("""{"t":"ready"}""").Close(1000));
        var longOne = new FakeLiveSocket().Frame("""{"t":"ready"}""");
        _sockets.Enqueue(longOne);
        _server.Tickets.Enqueue(() => Ok());
        _server.Tickets.Enqueue(() => Ok());
        _server.Tickets.Enqueue(() =>
        {
            longOne.Frame("""{"t":"synced","cursor":"10"}""");
            _ = Task.Run(async () =>
            {
                await Task.Delay(30);
                _now += TimeSpan.FromSeconds(61);
                longOne.Close(1000);
            });
            return Ok();
        });
        await RunAsync(client);
        Assert.Equal([1d, 2, 1], _waits.Select(w => w.TotalSeconds));
    }

    [Fact]
    public async Task Three_failed_opens_in_two_minutes_switch_to_the_long_poll_which_delivers_events()
    {
        _stopAfterWaits = 4;
        for (var i = 0; i < 3; i++)
        {
            _sockets.Enqueue(new FakeLiveSocket { ConnectFails = true });
            _server.Tickets.Enqueue(() => Ok());
        }
        _server.Tickets.Enqueue(() => Ok(ticket: "tk-poll"));
        var events = new[]
        {
            new LiveEvent("21", "chat.read", _now, default),
            new LiveEvent("22", "task.upsert", _now, default),
        };
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.Ok, events, "22", "tk-next", ServerTime: _now));
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.Ok, [events[1]], "22", "tk-next2"));
        var client = Client();
        bool? stretchWhilePolling = null;
        _sink.OnApply = _ => stretchWhilePolling ??= client.Stretch;
        await RunAsync(client);

        Assert.Equal([("tk-poll", "10"), ("tk-next", "22"), ("tk-next2", "22")], _server.PollCalls);
        Assert.Equal(["21", "22"], _sink.Applied); // 22 again: deduped
        Assert.Equal("22", client.Cursor);
        Assert.Equal([1d, 2, 4], _waits.Take(3).Select(w => w.TotalSeconds)); // the three socket backoffs
    }

    [Fact]
    public async Task A_poll_only_ticket_long_polls_and_a_401_poll_asks_for_a_new_ticket()
    {
        _server.Tickets.Enqueue(() => Ok(transport: "poll", ticket: "p1"));
        _server.Tickets.Enqueue(() => new LiveTicketResult(LiveTicketKind.Off, Reason: "company_off", Wait: TimeSpan.FromSeconds(900)));
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.Resync, [], "700", "p2", "backlog_too_big"));
        _server.Polls.Enqueue(new LivePollResult(LivePollKind.BadTicket));
        var client = Client();
        await RunAsync(client);
        Assert.Equal(1, _sink.Resyncs);
        Assert.Equal([("p1", "10"), ("p2", "700")], _server.PollCalls);
        Assert.Equal(2, _server.TicketCalls);
        Assert.Equal(TimeSpan.FromSeconds(900), Assert.Single(_waits));
        Assert.Equal(LiveState.Off, client.State);
    }

    [Fact]
    public async Task An_older_backend_keeps_todays_polling_and_asks_again_in_an_hour()
    {
        _server.Tickets.Enqueue(() => new LiveTicketResult(LiveTicketKind.Unsupported));
        var client = Client();
        await RunAsync(client);
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(_waits));
        Assert.Equal(LiveState.Unsupported, client.State);
        Assert.False(client.Stretch);
    }

    [Fact]
    public async Task The_stretch_holds_20_s_after_the_socket_drops_then_ends()
    {
        var socket = new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"10"}""").Close(1006);
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok());
        var client = Client();
        bool? whileSynced = null;
        _sink.OnApply = _ => whileSynced = client.Stretch;
        socket.Frame(Ev("11", "11"));
        await RunAsync(client);
        Assert.True(client.Stretch); // just dropped: still stretched
        _now += TimeSpan.FromSeconds(21);
        Assert.False(client.Stretch); // down for more than 20 s: back to 15 s / 3 s
    }

    [Fact]
    public async Task A_silent_socket_gets_a_ping_then_is_dropped()
    {
        var socket = new FakeLiveSocket().Frame("""{"t":"ready"}""").Frame("""{"t":"synced","cursor":"10"}""");
        _sockets.Enqueue(socket);
        _server.Tickets.Enqueue(() => Ok());
        await RunAsync(Client());
        Assert.Equal("{\"op\":\"ping\"}", socket.Sent[^1]);
        Assert.True(socket.Aborted);
        Assert.Single(_waits); // then backoff and a new ticket
    }

    [Fact]
    public async Task Waking_from_sleep_cuts_the_wait_and_reconnects_at_once()
    {
        _server.Tickets.Enqueue(() => new LiveTicketResult(LiveTicketKind.Off, Reason: "plan"));
        var second = new TaskCompletionSource();
        _server.Tickets.Enqueue(() =>
        {
            second.TrySetResult();
            _cts.Cancel();
            return new LiveTicketResult(LiveTicketKind.Failed);
        });
        LiveChannelClient? client = null;
        client = new LiveChannelClient(_server, () => new FakeLiveSocket(), Store(), _sink, null, Quick, () => _now,
            (d, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), () => 0.5);
        var run = RunAsync(client);
        while (_server.TicketCalls < 1)
        {
            await Task.Delay(5);
        }
        await Task.Delay(20);
        client.Nudge(force: true);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run;
        Assert.Equal(2, _server.TicketCalls);
    }

    // ---- URLs and the two HTTP calls -----------------------------------------------------------------

    [Fact]
    public void Ticket_urls_must_be_secure_except_on_loopback()
    {
        var backend = new Uri("https://prod.backend.zinwe.io/");
        Assert.Equal(new Uri("wss://live.zinwe.io/live/ws"), LiveUrls.Socket("wss://live.zinwe.io/live/ws", backend));
        Assert.Null(LiveUrls.Socket("ws://live.zinwe.io/live/ws", backend));
        Assert.Equal(new Uri("ws://127.0.0.1:8001/live/ws"), LiveUrls.Socket("ws://127.0.0.1:8001/live/ws", backend));
        Assert.Equal(new Uri("wss://prod.backend.zinwe.io/live/ws"), LiveUrls.Socket("/live/ws", backend));
        Assert.Null(LiveUrls.Poll("http://live.zinwe.io/live/poll", backend));
        Assert.Equal(new Uri("http://localhost:8001/live/poll"), LiveUrls.Poll("http://localhost:8001/live/poll", backend));
        Assert.Null(LiveUrls.Poll("file:///c:/x", backend));
    }

    [Fact]
    public async Task Ticket_call_reads_the_enabled_and_off_answers_and_maps_the_errors()
    {
        var backend = new FakeBackend();
        var answer = FakeBackend.Json(HttpStatusCode.OK, """
            {"enabled": true, "transport": "ws", "ticket": "v1.abc", "expires_in": 60, "ws_url": "ws://127.0.0.1:8001/live/ws",
             "poll_url": "http://127.0.0.1:8001/live/poll", "head": "10240", "heartbeat_s": 25, "subject": "m34"}
            """);
        backend.Respond = _ => answer;
        var result = await backend.Client().LiveTicketAsync("tok", CancellationToken.None);
        var seen = backend.Requests.Single();
        Assert.Equal(("POST", "/api/live/ticket/", "Device", "{\"client\":\"windows\"}"), (seen.Method.Method, seen.Path, seen.AuthScheme, seen.Body));
        Assert.Equal(LiveTicketKind.Ok, result.Kind);
        Assert.Equal(("v1.abc", "10240", "m34", "ws"), (result.Ticket!.Ticket, result.Ticket.Head, result.Ticket.Subject, result.Ticket.Transport));

        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """{"enabled": false, "reason": "company_off", "recheck_s": 900}""");
        var off = await backend.Client().LiveTicketAsync("tok", CancellationToken.None);
        Assert.Equal((LiveTicketKind.Off, "company_off", TimeSpan.FromSeconds(900)), (off.Kind, off.Reason, off.Wait));

        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.NotFound, "{}");
        Assert.Equal(LiveTicketKind.Unsupported, (await backend.Client().LiveTicketAsync("tok", CancellationToken.None)).Kind);
        backend.Respond = _ => FakeBackend.Json((HttpStatusCode)426, """{"code": "update_required"}""");
        Assert.Equal(LiveTicketKind.Update, (await backend.Client().LiveTicketAsync("tok", CancellationToken.None)).Kind);
        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.TooManyRequests, """{"retry_after": 12}""");
        Assert.Equal(TimeSpan.FromSeconds(12), (await backend.Client().LiveTicketAsync("tok", CancellationToken.None)).Wait);
        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.Unauthorized, """{"detail": "Unknown device."}""");
        await Assert.ThrowsAsync<DeviceRejectedException>(() => backend.Client().LiveTicketAsync("tok", CancellationToken.None));

        // A remote clear-text socket is never used: the long-poll (https) stands in.
        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """
            {"enabled": true, "ticket": "t", "ws_url": "ws://live.example.com/live/ws", "poll_url": "https://live.example.com/live/poll"}
            """);
        var pollOnly = await backend.Client().LiveTicketAsync("tok", CancellationToken.None);
        Assert.True(pollOnly.Ticket!.PollOnly);
    }

    [Fact]
    public async Task Poll_call_sends_the_live_ticket_and_reads_events_resync_and_errors()
    {
        var backend = new FakeBackend
        {
            Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """
                {"events": [{"id": "11", "type": "chat.read", "at": "2026-12-10T09:30:01Z", "data": {"conversation_id": 3}},
                            {"id": 12, "type": "task.upsert", "at": "2026-12-10T09:30:02Z", "data": {"task_id": 8}, "fetch": true},
                            {"oops": 1}],
                 "cursor": "12", "server_time": "2026-12-10T09:30:03Z", "next_ticket": "n2"}
                """),
        };
        var poll = new Uri("http://127.0.0.1:8001/live/poll");
        var result = await backend.Client().LivePollAsync(poll, "p1", "10", 20, CancellationToken.None);
        var seen = backend.Requests.Single();
        Assert.Equal(("Live", "p1", "?after=10&wait=20"), (seen.AuthScheme, seen.AuthParameter, seen.Query));
        Assert.Equal(LivePollKind.Ok, result.Kind);
        Assert.Equal(["11", "12"], result.Events!.Select(e => e.Id));
        Assert.True(result.Events![1].Fetch);
        Assert.Equal(3, result.Events[0].Data.GetProperty("conversation_id").GetInt32());
        Assert.Equal(("12", "n2"), (result.Cursor, result.NextTicket));

        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """{"resync": true, "reason": "cursor_too_old", "cursor": "900", "next_ticket": "n3"}""");
        var resync = await backend.Client().LivePollAsync(poll, "p1", "10", 20, CancellationToken.None);
        Assert.Equal((LivePollKind.Resync, "900", "n3"), (resync.Kind, resync.Cursor, resync.NextTicket));

        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.Unauthorized, """{"code": "bad_ticket"}""");
        Assert.Equal(LivePollKind.BadTicket, (await backend.Client().LivePollAsync(poll, "p1", "10", 20, CancellationToken.None)).Kind);
        backend.Respond = _ => FakeBackend.Json(HttpStatusCode.TooManyRequests, """{"retry_after": 30}""");
        var slow = await backend.Client().LivePollAsync(poll, "p1", "10", 20, CancellationToken.None);
        Assert.Equal((LivePollKind.Retry, TimeSpan.FromSeconds(30)), (slow.Kind, slow.Wait));
    }
}

/// <summary>v1.7 · CHAT-02 · live events into the existing syncs (dispatcher + TeamChatSync's new hooks).</summary>
public sealed class LiveDispatchTests : IDisposable
{
    private const string Convs = """[{"id": 3, "kind": "group", "name": "Design", "unread": 0}]""";

    private const string Msgs = """
        {"results": [
          {"id": 90, "by": {"kind": "member", "member_id": 6, "name": "Emily"}, "body": "Hero options", "at": "2026-12-10T09:00:00Z"},
          {"id": 91, "by": {"kind": "member", "member_id": 6, "name": "Emily"}, "body": "Edited later", "at": "2026-12-10T09:01:00Z",
           "edited": true, "edited_at": "2026-12-10T09:20:00Z"}
        ]}
        """;

    private readonly TempDir _dir = new();
    private readonly FakeBackend _backend = new();
    private readonly LiveWakes _wakes = new();
    private DateTimeOffset _now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private int Calls(string path) => _backend.Requests.Count(r => r.Method == HttpMethod.Get && r.Path == path);

    private async Task<TeamChatSync> OpenThreadAsync()
    {
        _backend.Respond = r => r.Path switch
        {
            "/api/devices/chat/" => FakeBackend.Json(HttpStatusCode.OK, Convs),
            "/api/devices/chat/people/" => FakeBackend.Json(HttpStatusCode.OK, "[]"),
            "/api/devices/chat/3/messages/" => FakeBackend.Json(HttpStatusCode.OK, Msgs),
            _ => FakeBackend.Json(HttpStatusCode.OK, "{}"),
        };
        var sync = new TeamChatSync(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TeamChatSync>.Instance, () => _now);
        sync.Focus("conv:3");
        await sync.SyncAsync("tok", CancellationToken.None);
        return sync;
    }

    private static LiveEvent Event(string id, string type, string data, string at = "2026-12-10T09:30:00Z", bool fetch = false)
    {
        using var doc = JsonDocument.Parse(data);
        return new LiveEvent(id, type, DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture), doc.RootElement.Clone(), fetch);
    }

    private static string Line(long id, string body, string extra = "") =>
        $$$"""{"conversation_id": 3, "kind": "group", "line": {"id": {{{id}}}, "by": {"kind": "member", "member_id": 6, "name": "Emily"}, "body": "{{{body}}}", "at": "2026-12-10T09:29:00Z"{{{extra}}}}}""";

    [Fact]
    public async Task A_new_line_shows_at_once_and_the_list_and_open_thread_are_pulled()
    {
        var sync = await OpenThreadAsync();
        sync.Relaxed = true;
        var version = sync.Version;
        var dispatcher = new LiveDispatcher(sync, _wakes);
        Assert.False(sync.Due);

        dispatcher.Apply(Event("1", "chat.message.new", Line(95, "Live hello")));

        Assert.Equal("Live hello", sync.Snapshot.Thread!.Messages![^1].Body);
        Assert.True(sync.Version > version);
        Assert.True(sync.Due); // list + open thread (read mark) pulled at once
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(2, Calls("/api/devices/chat/3/messages/"));
    }

    [Fact]
    public async Task R2_an_older_edit_never_beats_a_newer_copy_and_a_delete_always_applies()
    {
        var sync = await OpenThreadAsync();
        var dispatcher = new LiveDispatcher(sync, _wakes);

        // 91 was edited at 09:20 (REST edited_at): a replayed edit from 09:10 is ignored.
        dispatcher.Apply(Event("1", "chat.message.edited", Line(91, "Old edit"), at: "2026-12-10T09:10:00Z"));
        Assert.Equal("Edited later", sync.Snapshot.Thread!.Messages!.Single(m => m.Id == 91).Body);
        dispatcher.Apply(Event("2", "chat.message.edited", Line(91, "Newest edit"), at: "2026-12-10T09:25:00Z"));
        Assert.Equal("Newest edit", sync.Snapshot.Thread!.Messages!.Single(m => m.Id == 91).Body);
        dispatcher.Apply(Event("3", "chat.message.edited", Line(91, "Between"), at: "2026-12-10T09:22:00Z"));
        Assert.Equal("Newest edit", sync.Snapshot.Thread!.Messages!.Single(m => m.Id == 91).Body);

        dispatcher.Apply(Event("4", "chat.message.deleted", """{"conversation_id": 3, "line_id": 90, "deleted_at": "2026-12-10T09:00:30Z"}""",
            at: "2026-12-10T09:00:30Z"));
        Assert.True(sync.Snapshot.Thread!.Messages!.Single(m => m.Id == 90).Deleted);
        // A deleted line never comes back.
        dispatcher.Apply(Event("5", "chat.message.edited", Line(90, "Back?"), at: "2026-12-10T09:40:00Z"));
        Assert.True(sync.Snapshot.Thread!.Messages!.Single(m => m.Id == 90).Deleted);
    }

    [Fact]
    public async Task A_file_line_or_a_cut_event_is_only_pulled_never_applied_from_event_urls()
    {
        var sync = await OpenThreadAsync();
        var dispatcher = new LiveDispatcher(sync, _wakes);
        dispatcher.Apply(Event("1", "chat.message.new",
            Line(96, "file", """, "file": {"id": "f1", "name": "a.pdf", "url": "/api/member/chat/files/f1/"}""")));
        dispatcher.Apply(Event("2", "chat.message.new", """{"conversation_id": 3, "line_id": 97}""", fetch: true));
        Assert.DoesNotContain(sync.Snapshot.Thread!.Messages!, m => m.Id is 96 or 97);
        Assert.True(sync.Due);
    }

    [Fact]
    public async Task Read_marks_and_lines_in_a_known_group_pull_the_list_paced_and_an_unknown_one_at_once()
    {
        var sync = await OpenThreadAsync();
        sync.Relaxed = true; // live is synced: the list and the thread are pulled every 5 minutes, events pull sooner
        _now += TimeSpan.FromSeconds(16);
        sync.Focus("conv:3");
        await sync.SyncAsync("tok", CancellationToken.None); // list + thread pulled now; next ones 5 minutes out
        var dispatcher = new LiveDispatcher(sync, _wakes);
        var lists = Calls("/api/devices/chat/");
        var threads = Calls("/api/devices/chat/3/messages/");

        // Every reader in a busy group sends chat.read to everyone: one list pull per 15 s at most.
        for (var i = 0; i < 10; i++)
        {
            dispatcher.Apply(Event($"r{i}", "chat.read", """{"conversation_id": 3, "member_id": 6, "up_to": 91}"""));
            _now += TimeSpan.FromSeconds(1);
            sync.Focus("conv:3");
            if (sync.Due)
            {
                await sync.SyncAsync("tok", CancellationToken.None);
            }
        }
        Assert.Equal(lists, Calls("/api/devices/chat/")); // 10 s in: none yet
        Assert.InRange(Calls("/api/devices/chat/3/messages/") - threads, 1, 4); // the open thread's ticks: every 3 s at most
        _now += TimeSpan.FromSeconds(5);
        sync.Focus("conv:3");
        Assert.True(sync.Due);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(lists + 1, Calls("/api/devices/chat/"));

        // A line: the list within 3 s of its last pull.
        dispatcher.Apply(Event("l1", "chat.message.new", Line(98, "Paced")));
        Assert.Equal("Paced", sync.Snapshot.Thread!.Messages![^1].Body); // shown at once all the same
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(lists + 1, Calls("/api/devices/chat/"));
        _now += TimeSpan.FromSeconds(3);
        sync.Focus("conv:3");
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(lists + 2, Calls("/api/devices/chat/"));

        // A conversation the list doesn't have yet: at once.
        dispatcher.Apply(Event("u1", "chat.message.new", Line(99, "New group").Replace("\"conversation_id\": 3", "\"conversation_id\": 44", StringComparison.Ordinal)));
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(lists + 3, Calls("/api/devices/chat/"));
    }

    [Fact]
    public void Task_and_admin_chat_events_wake_the_matching_pulls_and_others_are_ignored()
    {
        var sync = new TeamChatSync(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TeamChatSync>.Instance, () => _now);
        var dispatcher = new LiveDispatcher(sync, _wakes);

        dispatcher.Apply(Event("1", "task.upsert", """{"task_id": 8, "rev": 2, "task": {"id": 8, "kind": "personal"}}"""));
        Assert.Equal(LiveWake.Todos, _wakes.Take());
        dispatcher.Apply(Event("2", "task.upsert", """{"task_id": 9, "rev": 2, "task": {"id": 9, "kind": "assigned"}}"""));
        Assert.Equal(LiveWake.Tasks, _wakes.Take());
        dispatcher.Apply(Event("3", "task.upsert", """{"task_id": 9, "rev": 3}""", fetch: true));
        Assert.Equal(LiveWake.Tasks | LiveWake.Todos, _wakes.Take());
        dispatcher.Apply(Event("4", "task.removed", """{"task_id": 9, "rev": 4, "reason": "deleted"}"""));
        Assert.Equal(LiveWake.Tasks | LiveWake.Todos, _wakes.Take());
        foreach (var type in new[] { "admin_chat.message.new", "admin_chat.message.updated", "admin_chat.message.deleted", "admin_chat.read" })
        {
            dispatcher.Apply(Event("5", type, """{"member_id": 4, "message_id": 77}"""));
            Assert.Equal(LiveWake.Messages, _wakes.Take());
        }
        dispatcher.Apply(Event("6", "task.placed", """{"task_id": 9}"""));
        dispatcher.Apply(Event("7", "feed.changed", "{}"));
        Assert.Equal(LiveWake.None, _wakes.Take());
        dispatcher.Resync();
        Assert.Equal(LiveWake.All, _wakes.Take());
    }

    [Fact]
    public async Task Task_chat_events_pull_the_open_task_thread()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, "[]");
        var sync = new TeamChatSync(_backend.Client(), new MessageOutbox(_dir.Path), NullLogger<TeamChatSync>.Instance, () => _now);
        sync.Focus("task:41");
        await sync.SyncAsync("tok", CancellationToken.None);
        sync.Relaxed = true;
        _now += TimeSpan.FromSeconds(4);
        sync.Focus("task:41");
        await sync.SyncAsync("tok", CancellationToken.None);
        var before = Calls("/api/devices/tasks/41/chat/");
        new LiveDispatcher(sync, _wakes).Apply(Event("1", "task.chat.message.new", """{"task_id": 41, "line": {"id": 5, "body": "hi"}}"""));
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(before + 1, Calls("/api/devices/tasks/41/chat/"));
    }

    [Fact]
    public async Task Relaxed_pulls_every_5_minutes_and_dropping_it_brings_15_s_and_3_s_back()
    {
        var sync = await OpenThreadAsync();
        sync.Relaxed = true;
        _now += TimeSpan.FromSeconds(16);
        sync.Focus("conv:3");
        await sync.SyncAsync("tok", CancellationToken.None); // this pull sets the next ones 5 minutes out
        var list = Calls("/api/devices/chat/");
        _now += TimeSpan.FromSeconds(16);
        sync.Focus("conv:3");
        Assert.False(sync.Due);
        _now += TimeSpan.FromMinutes(5);
        sync.Focus("conv:3");
        Assert.True(sync.Due);
        await sync.SyncAsync("tok", CancellationToken.None);
        Assert.Equal(list + 1, Calls("/api/devices/chat/"));

        sync.Relaxed = false; // the socket is down for more than 20 s
        _now += TimeSpan.FromSeconds(3);
        sync.Focus("conv:3");
        Assert.True(sync.Due);
    }

    [Fact]
    public async Task Wakes_cut_the_loop_wait_short()
    {
        var wait = _wakes.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        _wakes.Wake(LiveWake.Messages);
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveWake.Messages, _wakes.Take());
        await _wakes.WaitAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None); // nothing rang: the plain wait
    }
}
