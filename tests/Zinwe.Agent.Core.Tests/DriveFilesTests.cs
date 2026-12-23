using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Live;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.8 · Google Drive files on the agent (WN1, WN2, WN5): the rules block and the client decide(), the new FileJSON keys,
/// the register target / store_choice / voice note (and v1.7 exactly on a backend without the block), the upload queue
/// (chunked resumable PUT, one at a time, resumed after a restart and a lost network, the session URL protected on disk),
/// done / failed / cancel / keep, move jobs from the heartbeat and the live event, file_ref posts, the search, G3 and the
/// state_at rule, and drive.changed. Against a fake backend and a fake Google upload endpoint.
/// </summary>
public sealed class DriveFilesTests : IDisposable
{
    private const string FileId = "7f0c1d2e-1d4b-4c55-9a77-0b1f3c2d4e5f";
    private const string OtherId = "8a0c1d2e-1d4b-4c55-9a77-0b1f3c2d4e5f";
    private const string Sid = "S-1-5-21-1000";
    private const string SessionUrl = "http://127.0.0.1:9100/upload/drive/v3/files?uploadType=resumable&upload_id=ADPycd-secret";
    private const string DriveId = "1AbCdEfGhIjKlMnOp";
    private const int Chunk = 256 * 1024;

    private readonly TempDir _dir = new();
    private readonly Net _net = new();
    private DateTimeOffset _now = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private string Widget => Path.Combine(_dir.Path, "widget");
    private string Data => Path.Combine(_dir.Path, "data");

    private ChatFileSync Sync(MessageOutbox? outbox = null, ISecretProtector? protector = null) => new(
        new BackendClient(new HttpClient(_net) { BaseAddress = new Uri("http://127.0.0.1:8000/") }),
        new ChatFileTransfer(new HttpClient(_net) { BaseAddress = new Uri("http://127.0.0.1:8000/") }),
        outbox ?? new MessageOutbox(Widget), new LocalWidgetFolder(Widget), new LocalUserFiles(Sid), NullLogger<ChatFileSync>.Instance, Data,
        () => _now, (_, _) => Task.CompletedTask, Path.Combine(_dir.Path, "shared"), protector ?? new XorProtector())
    {
        ConversationKind = id => id == 9 ? "direct" : "group",
    };

    private string Picked(string name = "invoice-1142.pdf", int bytes = 600 * 1024)
    {
        var folder = Path.Combine(_dir.Path, "mine");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(i => (byte)(i * 31 % 251)).ToArray());
        return path;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string DriveBlock = """
        "drive": {"connected": true, "mode": "drive", "version": 4,
                  "rules": [{"kinds": ["video"], "over_mb": 100, "then": "pc"}, {"kinds": [], "over_mb": 500, "then": "ask"}],
                  "never_drive": ["direct", "private_task"], "can_hold": true}
        """;

    private static string FileJson(string id = FileId, long size = 600 * 1024, string store = "drive", string drive = """{"state": "uploading"}""",
        string opens = "holder_online", string stateAt = "2026-12-10T09:30:01Z", string expires = "\"2027-01-09T09:30:01Z\"", string extra = "") => $$"""
        {"id": "{{id}}", "name": "invoice-1142.pdf", "size": {{size}}, "mime": "application/pdf", "kind": "document", "caption": "",
         "risky": false, "sender": {"name": "Priya Nair", "first_name": "Priya"}, "mine": true, "available": true, "state": "ok",
         "created_at": "2026-12-10T09:30:00Z", "expires_at": {{expires}}, "expired": false,
         "store": "{{store}}", "drive": {{drive}}, "opens": "{{opens}}", "state_at": "{{stateAt}}", "stopped_by": null{{extra}}}
        """;

    private static string Upload(string url = SessionUrl) =>
        $$""", "upload": {"session_url": "{{url}}", "expires_at": "2026-12-17T09:30:01Z", "chunk_bytes": {{Chunk}}}""";

    /// <summary>A 1.8 backend (with <paramref name="drive"/>) and Google's resumable endpoint in one.</summary>
    private void Backend(bool drive = true, Func<Seen, HttpResponseMessage?>? more = null, bool withUpload = true)
    {
        _net.Respond = r =>
        {
            if (more?.Invoke(r) is { } custom)
            {
                return custom;
            }
            if (r.Uri.Port == 9100)
            {
                return _net.Google(r);
            }
            return (r.Method.Method, r.Path) switch
            {
                ("GET", "/api/devices/chat/files/") => Json(HttpStatusCode.OK,
                    "{\"allowed\": true, \"max_bytes\": 2147483648, \"keep_days\": 30" + (drive ? ", " + DriveBlock : "") + "}"),
                ("GET", "/api/devices/chat/files/serve-ticket/") => Json(HttpStatusCode.OK, """
                    {"ticket": "srv", "wait_url": "https://dev.backend.zinwe.io/relay/wait?t=srv", "push_base": "https://dev.backend.zinwe.io/relay/push/", "expires_at": "2026-12-11T10:00:00Z"}
                    """),
                ("POST", "/api/devices/chat/files/") => Json(HttpStatusCode.Created,
                    drive ? FileJson(id: _net.NextId(), extra: withUpload ? Upload() : "") : FileJson(id: _net.NextId(), store: "pc", drive: "null")),
                ("POST", var p) when p.EndsWith("/drive/done/", StringComparison.Ordinal) =>
                    Json(HttpStatusCode.OK, FileJson(drive: """{"state": "ready"}""", opens: "anywhere", expires: "null")),
                ("POST", var p) when p.EndsWith("/drive/session/", StringComparison.Ordinal) => Json(HttpStatusCode.OK,
                    $$"""{"session_url": "{{SessionUrl}}2", "expires_at": "2026-12-17T10:00:00Z", "chunk_bytes": {{Chunk}}}"""),
                ("POST", _) => Json(HttpStatusCode.Created, "{}"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            };
        };
    }

    private OutboxReply Queue(MessageOutbox outbox, string? path, string key = "conv:3", string? choice = null, string? fileRef = null,
        bool voice = false) =>
        outbox.AppendChatFiles([new OutboxReply("", "", _now, ChatKey: key, FilePath: path, FileName: path is null ? "invoice-1142.pdf" : Path.GetFileName(path),
            FileSize: path is null ? 1 : new FileInfo(path).Length, Mime: "application/pdf", StoreChoice: choice, FileRef: fileRef, VoiceNote: voice)])![0];

    private IReadOnlyList<Seen> Calls(string method, string pathPart) =>
        [.. _net.Seen.Where(s => s.Method.Method == method && s.Uri.PathAndQuery.Contains(pathPart, StringComparison.Ordinal))];

    // ---- Rules and decide() -----------------------------------------------------------------------------------------

    [Fact]
    public void The_drive_block_is_read_and_decide_follows_the_server_order()
    {
        var info = ChatFiles.InfoFromJson("{\"allowed\": true, " + DriveBlock + "}")!;
        var rules = Assert.IsType<DriveRules>(info.Drive);
        Assert.True(info.DriveAware);
        Assert.Equal((true, "drive", 4L, true), (rules.Connected, rules.Mode, rules.Version, rules.CanHold));
        Assert.Equal(2, rules.Rules!.Count);

        const long mb = 1_048_576;
        Assert.Equal("pc", rules.Decide("video", 101 * mb, "group"));       // first rule
        Assert.Equal("drive", rules.Decide("video", 100 * mb, "group"));    // "over" is strictly more
        Assert.Equal("ask", rules.Decide("document", 501 * mb, "group"));   // second rule, any kind
        Assert.Equal("drive", rules.Decide("document", 501 * mb, "group", voiceNote: true)); // a voice note never asks
        Assert.Equal("drive", rules.Decide("image", 10, "admin"));          // no rule: the mode
        Assert.Equal("pc", rules.Decide("image", 10, "direct"));            // DR7: direct chats stay on the PC
        Assert.Equal("pc", rules.Decide("image", 10, "task", privateTask: true));
        Assert.Equal("pc", rules.Decide("image", 10, "new_task"));
        Assert.Equal("pc", (rules with { Connected = false }).Decide("image", 10, "group"));
    }

    [Fact]
    public void A_damaged_rule_row_is_skipped_and_a_1_7_backend_has_no_drive_block()
    {
        var rules = DriveRules.FromJson(JsonDocument.Parse("""
            {"connected": true, "mode": "nonsense", "rules": [{"kinds": ["video"], "then": "cloud"}, "x", {"then": "ask"}], "can_hold": false}
            """).RootElement)!;
        Assert.Equal("pc", rules.Mode);
        Assert.Single(rules.Rules!);
        Assert.False(rules.CanHold);
        Assert.Equal("ask", rules.Decide("file", 1, "group"));
        Assert.Null(ChatFiles.InfoFromJson("""{"allowed": true, "max_bytes": 2147483648, "keep_days": 30}""")!.Drive);
    }

    // ---- FileJSON (WN5 / WN6) ---------------------------------------------------------------------------------------

    [Fact]
    public void A_ready_drive_file_reads_with_its_new_keys_and_writes_back_the_same()
    {
        var file = ChatFiles.FromJson(FileJson(drive: """{"state": "ready"}""", opens: "anywhere", expires: "null",
            extra: ", \"drive_url\": \"https://drive.google.com/file/d/x/view\""))!;
        Assert.Equal(("drive", "ready", "anywhere"), (file.Store, file.DriveState, file.Opens));
        Assert.Null(file.ExpiresAt);
        Assert.True(file.OnDrive);
        Assert.True(file.OpensAnywhereNow);
        Assert.True(file.AvailableAt(_now.AddYears(1))); // no 30-day limit on a Drive file
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 30, 1, TimeSpan.Zero), file.StateAt);

        var json = JsonSerializer.Serialize(file, PipeJsonContext.Default.ChatFile);
        Assert.Equal(file, JsonSerializer.Deserialize(json, PipeJsonContext.Default.ChatFile));
        Assert.DoesNotContain("drive_url", json, StringComparison.Ordinal);
        Assert.Contains("\"drive\":{\"state\":\"ready\"}", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_1_7_file_has_no_drive_keys_and_writes_none()
    {
        var file = ChatFiles.FromJson("""{"id": "7f0c1d2e-1d4b-4c55-9a77-0b1f3c2d4e5f", "name": "a.pdf", "size": 3, "state": "ok", "available": true}""")!;
        Assert.Null(file.Store);
        Assert.Null(file.DriveState);
        Assert.False(file.OpensAnywhereNow);
        var json = JsonSerializer.Serialize(file, PipeJsonContext.Default.ChatFile);
        Assert.DoesNotContain("store", json, StringComparison.Ordinal);
        Assert.DoesNotContain("state_at", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WN6_a_drive_file_parses_with_the_older_agents_reader_and_downloads_through_relay_drive()
    {
        // The parts a 1.5-1.7 agent uses for a download: FromJson, AvailableAt, TicketFromJson and FetchAsync. A Drive
        // file has expires_at null and keys those builds don't know; its ticket url is /relay/drive/<id>.
        var file = ChatFiles.FromJson(FileJson(drive: """{"state": "ready"}""", opens: "anywhere", expires: "null",
            extra: ", \"some_later_key\": {\"x\": [1, 2]}"))!;
        Assert.Equal(FileId, file.Id);
        Assert.True(file.AvailableAt(_now));
        Assert.False(file.IsLegacy);
        var ticket = ChatFiles.TicketFromJson($$"""
            {"url": "https://dev.backend.zinwe.io/relay/drive/{{FileId}}?t=get", "inline_url": "https://dev.backend.zinwe.io/relay/drive/{{FileId}}?t=get&inline=1",
             "status_url": "https://dev.backend.zinwe.io/relay/status/{{FileId}}?t=get", "expires_at": "2026-12-10T09:45:00Z"}
            """, _now)!;
        Assert.Equal("/relay/drive/" + FileId, ticket.Url.AbsolutePath);
        var bytes = Encoding.UTF8.GetBytes("the bytes Google holds");
        _net.Respond = r => r.Uri.AbsolutePath == "/relay/drive/" + FileId
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            : Json(HttpStatusCode.NotFound, "{}");
        using var into = new MemoryStream();
        var got = await new ChatFileTransfer(new HttpClient(_net) { BaseAddress = new Uri("http://127.0.0.1:8000/") })
            .FetchAsync(ticket.Url, into, file.Size, null, CancellationToken.None);
        Assert.Equal(RelayFetchOutcome.Done, got.Outcome);
        Assert.Equal(bytes, into.ToArray());
        Assert.Null(_net.Seen[0].Auth); // the ticket authorizes it: never the device token
    }

    // ---- Register: target, store_choice, voice note -----------------------------------------------------------------

    [Fact]
    public async Task On_a_1_7_backend_the_registration_is_v1_7_exactly_and_nothing_uploads()
    {
        Backend(drive: false);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked(), choice: "drive");
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);

        var reg = Assert.Single(Calls("POST", "/api/devices/chat/files/"));
        Assert.DoesNotContain("target", reg.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("store_choice", reg.Body, StringComparison.Ordinal);
        Assert.Empty(sync.DriveUploads.All());
        Assert.False(sync.DriveDue);
        Assert.Null(sync.Snapshot.Info!.Drive);
    }

    [Theory]
    [InlineData("conv:3", "\"target\":{\"kind\":\"group\",\"id\":3}")]
    [InlineData("conv:9", "\"target\":{\"kind\":\"direct\",\"id\":9}")]
    [InlineData("admin", "\"target\":{\"kind\":\"admin\",\"id\":null}")]
    [InlineData("taskfile:812", "\"target\":{\"kind\":\"task\",\"id\":812}")]
    public async Task A_file_is_registered_with_its_target(string key, string target)
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked(), key: key);
        await Sync(outbox).SyncSendAsync("tok", CancellationToken.None);
        Assert.Contains(target, Calls("POST", "/api/devices/chat/files/")[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_direct_chat_not_started_yet_sends_no_target_and_an_unknown_conversation_neither()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked("a.pdf"), key: "direct:4");
        var sync = Sync(outbox);
        sync.ConversationKind = _ => null;
        Queue(outbox, Picked("b.pdf"), key: "conv:77");
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.All(Calls("POST", "/api/devices/chat/files/").Where(s => s.Path == "/api/devices/chat/files/"),
            s => Assert.DoesNotContain("target", s.Body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_ask_sheet_choice_goes_as_store_choice_and_a_voice_note_as_voice_note()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked("big.pdf"), choice: "pc");
        Queue(outbox, Picked("note.webm"), voice: true);
        await Sync(outbox).SyncSendAsync("tok", CancellationToken.None);
        var regs = Calls("POST", "/api/devices/chat/files/").Where(s => s.Path == "/api/devices/chat/files/").ToList();
        Assert.Contains("\"store_choice\":\"pc\"", regs[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"voice_note\":true", regs[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("store_choice", regs[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Store_choice_required_after_the_rules_changed_keeps_the_file_on_this_pc()
    {
        var first = true;
        Backend(more: r =>
        {
            if (r.Method == HttpMethod.Post && r.Path == "/api/devices/chat/files/" && first)
            {
                first = false;
                return Json(HttpStatusCode.BadRequest, """{"code": "store_choice_required", "choices": ["drive", "pc"], "detail": "Choose where this file goes."}""");
            }
            return null;
        });
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        await Sync(outbox).SyncSendAsync("tok", CancellationToken.None);
        var regs = Calls("POST", "/api/devices/chat/files/").Where(s => s.Path == "/api/devices/chat/files/").ToList();
        Assert.Equal(2, regs.Count);
        Assert.Contains("\"store_choice\":\"pc\"", regs[1].Body, StringComparison.Ordinal);
        Assert.Empty(outbox.PendingFiles()); // the line went
    }

    // ---- The upload queue (WN1) -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_drive_file_uploads_in_chunks_then_tells_the_server_done()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        var path = Picked();
        Queue(outbox, path);
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Single(Calls("POST", "/api/devices/chat/3/messages/")); // the line goes at once; the upload follows
        Assert.Equal(DriveUploadState.Waiting, Assert.Single(sync.Snapshot.Uploads!).State);
        Assert.True(sync.DriveDue);

        await sync.SyncDriveAsync("tok", CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(path), _net.Received.ToArray());
        var puts = _net.Seen.Where(s => s.Uri.Port == 9100).ToList();
        Assert.Equal(["bytes */614400", "bytes 0-262143/614400", "bytes 262144-524287/614400", "bytes 524288-614399/614400"],
            puts.Select(p => p.ContentRange ?? "").ToArray());
        Assert.All(puts, p => Assert.Null(p.Auth)); // Google gets no Zinwe token
        var done = Assert.Single(Calls("POST", "/drive/done/"));
        Assert.Equal($"{{\"drive_file_id\":\"{DriveId}\"}}", done.Body);
        Assert.Empty(sync.DriveUploads.All());
        Assert.Null(sync.Snapshot.Uploads);
    }

    [Fact]
    public async Task The_session_url_is_protected_on_disk_and_survives_a_restart_with_real_dpapi()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        await Sync(outbox, new DpapiSecretProtector()).SyncSendAsync("tok", CancellationToken.None);

        var state = File.ReadAllText(Path.Combine(Data, "drive-uploads.json"));
        Assert.DoesNotContain("upload_id", state, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1:9100", state, StringComparison.Ordinal);

        var after = Sync(outbox, new DpapiSecretProtector()); // the service started again
        var entry = Assert.Single(after.DriveUploads.All());
        Assert.Equal(SessionUrl, after.DriveUploads.SessionOf(entry)!.SessionUrl.OriginalString);
        Assert.Null(new DriveUploadStore(Data, new XorProtector()).SessionOf(entry)); // another key can't read it
    }

    [Fact]
    public async Task After_a_lost_network_the_upload_waits_and_resumes_where_google_says()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        var path = Picked();
        Queue(outbox, path);
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        _net.FailChunk = 2; // the second chunk never arrives

        await sync.SyncDriveAsync("tok", CancellationToken.None);
        var entry = Assert.Single(sync.DriveUploads.All());
        Assert.Equal(Chunk, entry.Offset);
        Assert.NotNull(entry.RetryAt);
        Assert.False(sync.DriveDue); // it waits its turn
        Assert.Equal(DriveUploadState.Waiting, sync.Snapshot.Uploads![0].State);

        _now = _now.AddMinutes(1);
        _net.FailChunk = 0;
        // The PC slept and the service restarted meanwhile: the queue is read back and Google is asked where it is.
        var after = Sync(outbox);
        Assert.True(after.DriveDue);
        await after.SyncDriveAsync("tok", CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(path), _net.Received.ToArray());
        var puts = _net.Seen.Where(s => s.Uri.Port == 9100).Select(p => p.ContentRange).ToList();
        Assert.Equal("bytes */614400", puts[^3]);              // the status query after the break
        Assert.Equal("bytes 262144-524287/614400", puts[^2]); // then on from 256 KiB, nothing sent twice
        Assert.Empty(after.DriveUploads.All());
    }

    [Fact]
    public async Task Uploads_go_one_at_a_time_in_order()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        var a = Picked("a.pdf", 300 * 1024);
        var b = Picked("b.pdf", 100 * 1024);
        Queue(outbox, a);
        Queue(outbox, b);
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Equal(2, sync.DriveUploads.All().Count);
        Assert.Equal([DriveUploadState.Waiting, DriveUploadState.Waiting], sync.Snapshot.Uploads!.Select(u => u.State).ToArray());

        await sync.SyncDriveAsync("tok", CancellationToken.None); // one round = one upload
        Assert.Equal(File.ReadAllBytes(a), _net.Received.ToArray());
        Assert.Single(sync.DriveUploads.All());
        _net.Received.Clear();
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(b), _net.Received.ToArray());
        Assert.Equal(2, Calls("POST", "/drive/done/").Count);
    }

    [Fact]
    public async Task A_session_google_forgot_is_asked_for_again()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        _net.ExpireOnce = true;
        await sync.SyncDriveAsync("tok", CancellationToken.None); // 404 from Google: the session goes
        Assert.Null(sync.DriveUploads.SessionOf(sync.DriveUploads.All()[0]));
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Single(Calls("POST", "/drive/session/"));
        Assert.Contains(_net.Seen, s => s.Uri.Query.EndsWith("secret2", StringComparison.Ordinal));
        Assert.Empty(sync.DriveUploads.All());
    }

    [Fact]
    public async Task A_quota_refusal_fails_the_upload_and_tells_the_server_then_try_again_and_keep_work()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        _net.QuotaFull = true;
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal(DriveUploadState.Failed, sync.Snapshot.Uploads![0].State);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal("{\"reason\":\"quota\"}", Assert.Single(Calls("POST", "/drive/failed/")).Body);
        Assert.False(sync.DriveDue); // nothing more until the member picks

        _net.QuotaFull = false;
        sync.Ask(new FileAsk(FileAsk.DriveRetry, FileId));
        Assert.True(sync.DriveDue);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Empty(sync.DriveUploads.All());
        Assert.Single(Calls("POST", "/drive/done/"));
    }

    [Fact]
    public async Task Keep_on_this_pc_drops_the_upload_and_the_file_stays_shared()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.Ask(new FileAsk(FileAsk.DriveKeep, FileId));
        Assert.Null(sync.Snapshot.Uploads); // gone from the card at once
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal("{\"reason\":\"cancelled\"}", Assert.Single(Calls("POST", "/drive/failed/")).Body);
        Assert.Empty(sync.DriveUploads.All());
        Assert.True(sync.Store.Get(FileId)!.Active);
        Assert.DoesNotContain(_net.Seen, s => s.Uri.Port == 9100);
    }

    [Fact]
    public async Task Cancel_stops_the_upload_and_the_file_is_not_sent()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.Ask(new FileAsk(FileAsk.DriveCancel, FileId));
        Assert.Equal(DriveUploadState.Cancelled, sync.Snapshot.Uploads![0].State);
        Assert.True(sync.Store.Get(FileId)!.StopAsked);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal("{\"reason\":\"cancelled\"}", Assert.Single(Calls("POST", "/drive/failed/")).Body);
        Assert.Empty(sync.DriveUploads.All());
        Assert.Equal(DriveUploadState.Cancelled, Assert.Single(sync.Snapshot.Uploads!).State); // still says so in this run
    }

    [Fact]
    public async Task A_registration_without_an_upload_block_queues_nothing()
    {
        Backend(withUpload: false);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Empty(sync.DriveUploads.All());
    }

    [Theory]
    [InlineData("https://www.googleapis.com/upload/drive/v3/files?upload_id=x", true)]
    [InlineData("https://WWW.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=x", true)]
    [InlineData("http://www.googleapis.com/upload/drive/v3/files?upload_id=x", false)]
    [InlineData("https://www.googleapis.com:8443/upload/drive/v3/files?upload_id=x", false)]
    [InlineData("https://www.googleapis.com/drive/v3/files?upload_id=x", false)]           // not the upload path
    [InlineData("https://storage.googleapis.com/any-bucket/upload/drive/x", false)]        // another googleapis host
    [InlineData("https://googleapis.com/upload/drive/v3/files", false)]
    [InlineData("https://user@www.googleapis.com/upload/drive/v3/files", false)]
    [InlineData("https://evil.example/upload/drive/v3/files", false)]
    [InlineData("https://www.googleapis.com.evil.example/upload/drive/v3/files", false)]
    public void Only_googles_upload_path_takes_a_file(string url, bool ok)
    {
        Assert.Equal(ok, DriveSession.SessionUri(url, allowLoopback: false) is not null);
        Assert.Equal(ok, DriveSession.SessionUri(url, allowLoopback: true) is not null);
    }

    [Fact]
    public void A_loopback_session_is_taken_only_with_the_test_switch()
    {
        Assert.Null(DriveSession.SessionUri(SessionUrl, allowLoopback: false)); // a release build: any local port is refused
        Assert.NotNull(DriveSession.SessionUri(SessionUrl, allowLoopback: true));
        Assert.True(DriveSession.AllowLoopbackForTests); // set by TestSetup for the fake Google here, never by the service
    }

    // ---- Review fixes (wave 15) -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_backend_timeout_on_drive_session_backs_off_and_is_not_taken_for_a_tray_cancel()
    {
        var calls = 0;
        Backend(withUpload: false, more: r =>
        {
            if (r.Path.EndsWith("/drive/session/", StringComparison.Ordinal))
            {
                calls++;
                throw new TaskCanceledException("BackendClient's 30 s timeout"); // neither token is cancelled
            }
            return null;
        });
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.OnDriveJobs([FileId]);
        await sync.SyncDriveAsync("tok", CancellationToken.None);

        var entry = Assert.Single(sync.DriveUploads.All());
        Assert.Equal(1, entry.Failures);
        Assert.Equal(_now + DriveFirstRetryFor(1), entry.RetryAt); // waits 15 s, not the loop's 1 s
        Assert.False(sync.DriveDue);
        Assert.Equal(1, calls);
        Assert.True(entry.Waiting); // not cancelled
    }

    private static TimeSpan DriveFirstRetryFor(int failures) => TimeSpan.FromSeconds(ChatFileSync.DriveFirstRetry.TotalSeconds * Math.Pow(2, failures - 1));

    [Fact]
    public async Task A_refused_file_ref_attach_keeps_the_original_this_pc_holds()
    {
        Backend(more: r => r.Path == "/api/tasks/812/attachments/"
            ? Json(HttpStatusCode.BadRequest, """{"code": "too_many_files", "detail": "A task holds at most 20 files."}""")
            : null);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked()); // shared in the group: this PC holds it
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.True(sync.Store.Get(FileId)!.Active);

        var item = Queue(outbox, null, key: "taskfile:812", fileRef: FileId); // the same Drive file used again on a task
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.NotNull(sync.Store.Get(FileId)); // still held: it can still be served and stopped from this PC
        Assert.True(sync.Store.Get(FileId)!.Active);
        var failed = Assert.Single(outbox.PendingFiles(), i => i.Id == item.Id);
        Assert.True(failed.Refused);
        Assert.Equal(FileId, failed.FileRef);
    }

    [Fact]
    public async Task A_stop_mid_chunk_then_a_restart_asks_google_where_it_is_first()
    {
        using var stop = new CancellationTokenSource();
        Backend(more: r =>
        {
            if (r.Uri.Port == 9100 && r.ContentRange is { } cr && cr.StartsWith("bytes 262144-", StringComparison.Ordinal))
            {
                stop.Cancel(); // the service is stopping while the second chunk goes
                throw new OperationCanceledException(stop.Token);
            }
            return null;
        });
        var outbox = new MessageOutbox(Widget);
        var path = Picked();
        Queue(outbox, path);
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.SyncDriveAsync("tok", stop.Token));
        Assert.Equal(Chunk, sync.DriveUploads.All()[0].Offset);

        Backend(); // started again
        var seen = _net.Seen.Count;
        var after = Sync(outbox);
        Assert.False(Assert.Single(after.DriveUploads.All()).OffsetKnown); // nothing trusted from the file
        await after.SyncDriveAsync("tok", CancellationToken.None);
        var puts = _net.Seen.Skip(seen).Where(s => s.Uri.Port == 9100).Select(s => s.ContentRange).ToList();
        Assert.Equal("bytes */614400", puts[0]);
        Assert.Equal(File.ReadAllBytes(path), _net.Received.ToArray());
        Assert.Empty(after.DriveUploads.All());
    }

    [Fact]
    public void A_power_cut_offset_is_never_trusted_when_the_queue_is_read_back()
    {
        // No stop ran (power lost): the file says the offset was confirmed, yet Google may hold more.
        var store = new DriveUploadStore(Data, new XorProtector());
        Assert.True(store.Add(new DriveUploadEntry(FileId, "a.pdf", 614_400, _now, Offset: Chunk, OffsetKnown: true)));
        Assert.True(store.Get(FileId)!.OffsetKnown); // in this run it is kept
        var read = new DriveUploadStore(Data, new XorProtector()).Get(FileId)!;
        Assert.Equal(((long)Chunk, false), (read.Offset, read.OffsetKnown));
    }

    [Fact]
    public async Task Try_again_asks_google_where_it_is_before_sending_more()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.DriveUploads.Update(FileId, e => e with { Offset = Chunk, OffsetKnown = true, Failed = true, FailReason = "other" });
        sync.Ask(new FileAsk(FileAsk.DriveRetry, FileId));
        Assert.False(sync.DriveUploads.Get(FileId)!.OffsetKnown);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal("bytes */614400", _net.Seen.First(s => s.Uri.Port == 9100).ContentRange);
    }

    [Fact]
    public async Task Cancel_on_a_move_job_keeps_the_file_shared_and_tells_the_server_cancelled()
    {
        Backend(withUpload: false);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Equal(1, sync.OnDriveJobs([FileId]));
        sync.Ask(new FileAsk(FileAsk.DriveCancel, FileId));
        Assert.False(sync.Store.Get(FileId)!.StopAsked); // the owner's move, cancelled: sharing goes on
        Assert.Null(sync.Snapshot.Uploads);              // no "Upload cancelled. This file wasn't sent."
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal("{\"reason\":\"cancelled\"}", Assert.Single(Calls("POST", "/drive/failed/")).Body);
        Assert.Empty(sync.DriveUploads.All());
        Assert.True(sync.Store.Get(FileId)!.Active);
    }

    [Theory]
    [InlineData(FileAsk.DriveCancel)]
    [InlineData(FileAsk.DriveKeep)]
    public async Task Cancel_or_keep_after_google_finished_tells_the_server_done_not_failed(string action)
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.DriveUploads.Update(FileId, e => e with { DriveFileId = DriveId, Offset = e.Size, OffsetKnown = true }); // Google has it all
        sync.Ask(new FileAsk(action, FileId));
        await sync.SyncDriveAsync("tok", CancellationToken.None);

        Assert.Equal($"{{\"drive_file_id\":\"{DriveId}\"}}", Assert.Single(Calls("POST", "/drive/done/")).Body);
        Assert.Empty(Calls("POST", "/drive/failed/")); // the bytes never sit in Drive with nothing pointing at them
        Assert.Empty(sync.DriveUploads.All());
        Assert.Equal(action == FileAsk.DriveCancel, sync.Store.Get(FileId)!.StopAsked); // a Cancel still stops the line
    }

    [Fact]
    public async Task A_308_that_keeps_nothing_waits_instead_of_sending_again_at_once()
    {
        var chunkPuts = 0;
        Backend(more: r =>
        {
            if (r.Uri.Port == 9100)
            {
                if (r.ContentRange is { } cr && !cr.StartsWith("bytes */", StringComparison.Ordinal))
                {
                    chunkPuts++;
                }
                return new HttpResponseMessage((HttpStatusCode)308); // no Range: Google kept nothing
            }
            return null;
        });
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Equal(1, chunkPuts);
        var entry = Assert.Single(sync.DriveUploads.All());
        Assert.NotNull(entry.RetryAt);
        Assert.False(entry.OffsetKnown);
        Assert.False(sync.DriveDue);
    }

    [Fact]
    public void A_chunks_deadline_grows_with_its_size_for_slow_lines()
    {
        Assert.Equal(ChatFileTransfer.DrivePutDeadline, ChatFileTransfer.DriveDeadlineFor(0));
        // 8 MiB at 16 KiB/s = 512 s on top of the 5 minutes: a 128 kbps line still finishes a chunk.
        Assert.Equal(ChatFileTransfer.DrivePutDeadline + TimeSpan.FromSeconds(512), ChatFileTransfer.DriveDeadlineFor(8 * 1024 * 1024));
        Assert.True(ChatFileTransfer.DriveDeadlineFor(64L * 1024 * 1024) > TimeSpan.FromMinutes(70));
    }

    [Fact]
    public async Task A_chat_file_waits_for_its_conversation_kind_then_goes_with_its_target()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        var sync = Sync(outbox);
        sync.ConversationKind = _ => null; // right after a start: the chat list isn't read yet
        Queue(outbox, Picked(), key: "conv:3");
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_net.Seen, s => s.Method == HttpMethod.Post && s.Path == "/api/devices/chat/files/"); // it waits

        sync.ConversationKind = id => id == 3 ? "group" : null; // the list came
        _now = _now.AddMinutes(1);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Contains("\"target\":{\"kind\":\"group\",\"id\":3}", Assert.Single(Calls("POST", "/api/devices/chat/files/"),
            s => s.Path == "/api/devices/chat/files/").Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_chat_file_whose_kind_never_comes_goes_without_a_target_after_the_wait()
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        var sync = Sync(outbox);
        sync.ConversationKind = _ => null;
        Queue(outbox, Picked(), key: "conv:77");
        await sync.SyncSendAsync("tok", CancellationToken.None);
        _now = _now.AddMinutes(1);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_net.Seen, s => s.Method == HttpMethod.Post && s.Path == "/api/devices/chat/files/");
        _now = _now + ChatFileSync.KindWait;
        await sync.SyncSendAsync("tok", CancellationToken.None);
        var reg = Assert.Single(Calls("POST", "/api/devices/chat/files/"), s => s.Path == "/api/devices/chat/files/");
        Assert.DoesNotContain("target", reg.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_a_1_7_backend_a_chat_file_never_waits_for_a_kind()
    {
        Backend(drive: false);
        var outbox = new MessageOutbox(Widget);
        var sync = Sync(outbox);
        sync.ConversationKind = _ => null;
        Queue(outbox, Picked(), key: "conv:77");
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Single(Calls("POST", "/api/devices/chat/files/"), s => s.Path == "/api/devices/chat/files/"); // v1.7 exactly
    }

    [Fact]
    public void A_file_error_is_logged_without_its_path()
    {
        var said = ChatFileSync.Describe(new IOException(@"The process cannot access the file 'C:\Users\Priya\Documents\salary-review.xlsx'."));
        Assert.DoesNotContain("salary-review", said, StringComparison.Ordinal);
        Assert.StartsWith("IOException 0x", said, StringComparison.Ordinal);
        Assert.DoesNotContain("Priya", ChatFileSync.Describe(new UnauthorizedAccessException(@"Access to the path 'C:\Users\Priya\x.pdf' is denied.")),
            StringComparison.Ordinal);
        Assert.Equal("The network went away.", ChatFileSync.Describe(new HttpRequestException("The network went away.")));
    }

    [Fact]
    public void A_long_search_is_cut_to_100_characters_by_one_rule()
    {
        var sync = Sync();
        var words = new string('a', 150);
        sync.Ask(new FileAsk(FileAsk.Search, "", Name: "  " + words + " ", Folder: ""));
        Assert.Equal(DriveFiles.SearchQuery(words), sync.Snapshot.Search!.Query);
        Assert.Equal(DriveFiles.MaxQuery, sync.Snapshot.Search.Query.Length);
    }

    [Fact]
    public void WN6_golden_a_drive_file_and_its_ticket_read_with_the_frozen_1_5_and_1_7_reader()
    {
        var json = FileJson(drive: """{"state": "ready"}""", opens: "anywhere", expires: "null", extra: ", \"some_later_key\": {\"x\": [1, 2]}");
        var old = FrozenAgentReader.FromJson(json)!;
        Assert.Equal((FileId, 600L * 1024), (old.Id, old.Size));
        Assert.Null(old.ExpiresAt);
        Assert.True(old.AvailableAt(_now));
        Assert.True(old.AvailableAt(_now.AddYears(2))); // no keep date on a Drive file: still opens
        var ticket = FrozenAgentReader.TicketFromJson($$"""
            {"url": "https://dev.backend.zinwe.io/relay/drive/{{FileId}}?t=get", "inline_url": "https://dev.backend.zinwe.io/relay/drive/{{FileId}}?t=get&inline=1",
             "status_url": "https://dev.backend.zinwe.io/relay/status/{{FileId}}?t=get", "expires_at": "2026-12-10T09:45:00Z"}
            """, _now)!;
        Assert.Equal("/relay/drive/" + FileId, ticket.Url.AbsolutePath);
        Assert.NotNull(ticket.InlineUrl);
        // A stopped or missing Drive file reads as not available to them ("gone" for missing, §3.7.4).
        Assert.False(FrozenAgentReader.FromJson(FileJson(drive: """{"state": "missing"}""", expires: "null").Replace("\"state\": \"ok\"", "\"state\": \"gone\"", StringComparison.Ordinal))!.AvailableAt(_now));
        // Today's reader still agrees with the frozen one on the same answer.
        var now18 = ChatFiles.FromJson(json)!;
        Assert.Equal((old.Id, old.Size, old.AvailableAt(_now)), (now18.Id, now18.Size, now18.AvailableAt(_now)));
    }

    // ---- Move jobs ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Move_jobs_from_the_heartbeat_and_the_event_queue_held_files_once()
    {
        Backend(drive: true, withUpload: false);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked("a.pdf"));
        Queue(outbox, Picked("b.pdf"));
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        var held = sync.Store.All().Select(e => e.Id).ToList();
        Assert.Equal(2, held.Count);
        sync.SetDevice(41);

        Assert.Equal(1, sync.OnDriveJobs([held[0], held[0], OtherId.Replace('8', '9'), "not-a-uuid"])); // only what this PC holds
        Assert.False(sync.OnDriveJob(held[1], "d40"));  // another PC's job
        Assert.False(sync.OnDriveJob(held[1], null));
        Assert.True(sync.OnDriveJob(held[1], "d41"));
        Assert.False(sync.OnDriveJob(held[1], "d41"));  // deduped by file id
        Assert.Equal(held, sync.DriveUploads.All().Select(e => e.Id).ToList());
        Assert.All(sync.DriveUploads.All(), e => Assert.True(e.Move));

        await sync.SyncDriveAsync("tok", CancellationToken.None); // a move asks for its session first
        Assert.Single(Calls("POST", held[0] + "/drive/session/"));
        Assert.Single(Calls("POST", "/drive/done/"));
    }

    [Fact]
    public void The_heartbeat_carries_drive_jobs_and_an_older_backend_none()
    {
        var beat = JsonSerializer.Deserialize("""
            {"device_id": 41, "server_time": "2026-12-10T09:30:00Z", "next_heartbeat_seconds": 60, "policy_version": 3,
             "drive_jobs": ["7f0c1d2e-1d4b-4c55-9a77-0b1f3c2d4e5f"]}
            """, BackendJsonContext.Default.HeartbeatResponse)!;
        Assert.Equal([FileId], beat.DriveJobs!);
        var old = JsonSerializer.Deserialize("""{"device_id": 41, "server_time": "2026-12-10T09:30:00Z", "next_heartbeat_seconds": 60, "policy_version": 3}""",
            BackendJsonContext.Default.HeartbeatResponse)!;
        Assert.Null(old.DriveJobs);
    }

    [Fact]
    public async Task A_move_job_for_a_file_already_on_drive_ends_quietly()
    {
        Backend(withUpload: false, more: r => r.Path.EndsWith("/drive/session/", StringComparison.Ordinal)
            ? Json(HttpStatusCode.Conflict, """{"code": "already_on_drive", "detail": "This file is in Google Drive already."}""")
            : null);
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, Picked());
        var sync = Sync(outbox);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        sync.OnDriveJobs([FileId]);
        await sync.SyncDriveAsync("tok", CancellationToken.None);
        Assert.Empty(sync.DriveUploads.All());
        Assert.Empty(Calls("POST", "/drive/failed/"));
    }

    // ---- file_ref, search, drive.changed --------------------------------------------------------------------------

    [Theory]
    [InlineData("conv:3", "/api/devices/chat/3/messages/", "\"file_ref\":\"" + FileId + "\"")]
    [InlineData("admin", "/api/devices/messages/", "\"file_ref\":\"" + FileId + "\"")]
    [InlineData("taskfile:812", "/api/tasks/812/attachments/", "\"file_ref\": \"" + FileId + "\"")]
    public async Task A_drive_file_used_again_posts_its_file_ref_and_registers_nothing(string key, string route, string body)
    {
        Backend();
        var outbox = new MessageOutbox(Widget);
        Queue(outbox, null, key: key, fileRef: FileId);
        await Sync(outbox).SyncSendAsync("tok", CancellationToken.None);
        Assert.DoesNotContain(_net.Seen, s => s.Method == HttpMethod.Post && s.Path == "/api/devices/chat/files/");
        var post = Assert.Single(Calls("POST", route));
        Assert.Contains(body, post.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("file_id", post.Body, StringComparison.Ordinal);
        Assert.Empty(outbox.PendingFiles());
    }

    [Fact]
    public async Task The_search_runs_on_the_fetch_loop_and_lands_in_the_snapshot()
    {
        var ready = FileJson(drive: """{"state": "ready"}""", opens: "anywhere", expires: "null");
        Backend(more: r => r.Path == "/api/devices/chat/files/search/" ? Json(HttpStatusCode.OK,
            "{\"results\": [{\"file\": " + ready + ", \"place\": {\"kind\": \"group\", \"id\": 3, \"name\": \"Design\"}, "
            + "\"shared_at\": \"2026-12-09T08:00:00Z\"}, {\"file\": {\"name\": \"no id\"}, \"place\": {}}]}") : null);
        var sync = Sync();
        sync.Ask(new FileAsk(FileAsk.Search, "", Name: " invoice ", Folder: "document"));
        Assert.True(sync.FetchDue);
        Assert.Null(sync.Snapshot.Search!.Results);
        await sync.SyncFetchAsync("tok", CancellationToken.None);

        var search = sync.Snapshot.Search!;
        Assert.Equal(("invoice", "document"), (search.Query, search.Kind));
        var row = Assert.Single(search.Results!);
        Assert.Equal(("group", 3L, "Design"), (row.PlaceKind, row.PlaceId, row.PlaceName));
        Assert.Equal("?q=invoice&kind=document&limit=50", Assert.Single(Calls("GET", "/search/")).Uri.Query);
    }

    [Fact]
    public async Task Drive_changed_reads_the_rules_again_only_when_they_moved()
    {
        Backend();
        var sync = Sync();
        await sync.SyncSendAsync("tok", CancellationToken.None);
        var infoCalls = Calls("GET", "/api/devices/chat/files/").Count(s => s.Path == "/api/devices/chat/files/");
        Assert.False(sync.OnDriveChanged(true, 4));   // the same version
        Assert.False(sync.SendDue);
        Assert.True(sync.OnDriveChanged(true, 5));    // the rules changed
        Assert.True(sync.SendDue);
        await sync.SyncSendAsync("tok", CancellationToken.None);
        Assert.Equal(infoCalls + 1, Calls("GET", "/api/devices/chat/files/").Count(s => s.Path == "/api/devices/chat/files/"));
        Assert.True(sync.OnDriveChanged(false, null)); // disconnected
    }

    [Fact]
    public void The_live_dispatcher_hands_drive_events_on()
    {
        var chat = new TeamChatSync(new BackendClient(new HttpClient(_net) { BaseAddress = new Uri("http://127.0.0.1:8000/") }),
            new MessageOutbox(Widget), NullLogger<TeamChatSync>.Instance);
        var dispatcher = new LiveDispatcher(chat, new LiveWakes());
        (bool?, long?)? changed = null;
        (string, string?)? job = null;
        dispatcher.DriveChanged = (c, v) => changed = (c, v);
        dispatcher.DriveJob = (f, h) => job = (f, h);
        dispatcher.Apply(Event("drive.changed", """{"connected": true, "files_send": true, "rules_version": 7}"""));
        dispatcher.Apply(Event("file.drive_job", $$"""{"file_id": "{{FileId.ToUpperInvariant()}}", "holder": "d41"}"""));
        Assert.Equal((true, 7L), changed);
        Assert.Equal((FileId, "d41"), job);
        job = null;
        dispatcher.Apply(Event("file.drive_job", """{"file_id": "nope", "holder": "d41"}"""));
        Assert.Null(job);
    }

    // ---- G3 and the state_at rule (WN5) ---------------------------------------------------------------------------

    [Fact]
    public void G3_moves_only_the_file_state_and_never_an_older_one()
    {
        var held = ChatFiles.FromJson(FileJson())!;
        var ready = ChatFiles.FromJson(FileJson(drive: """{"state": "ready"}""", opens: "anywhere", stateAt: "2026-12-10T09:31:00Z", expires: "null"))!
            with { Name = "renamed.pdf", ThumbUrl = "https://evil.example/x" };
        var merged = DriveFiles.Merge(held, ready);
        Assert.Equal(("ready", "anywhere", "invoice-1142.pdf", (string?)null), (merged.DriveState, merged.Opens, merged.Name, merged.ThumbUrl));
        Assert.Null(merged.ExpiresAt);

        var older = ChatFiles.FromJson(FileJson(drive: """{"state": "failed"}""", stateAt: "2026-12-10T09:30:30Z"))!;
        Assert.Same(merged, DriveFiles.Merge(merged, older));
        Assert.Same(merged, DriveFiles.Merge(merged, older with { StateAt = null }));
        // A REST answer that left before the event landed keeps the newer state, and takes the rest.
        var kept = DriveFiles.Newer(merged, older with { Caption = "new caption" })!;
        Assert.Equal(("ready", "new caption"), (kept.DriveState, kept.Caption));
    }

    [Fact]
    public async Task A_file_state_event_changes_the_cached_line_without_marking_it_edited_and_a_late_pull_keeps_it()
    {
        var stale = "{\"results\": [{\"id\": 55, \"by\": {\"kind\": \"member\", \"member_id\": 6, \"name\": \"Priya\"}, \"body\": \"\", "
            + "\"at\": \"2026-12-10T09:30:00Z\", \"file\": " + FileJson() + "}]}";
        _net.Respond = r => r.Path switch
        {
            "/api/devices/chat/" => Json(HttpStatusCode.OK, """[{"id": 3, "kind": "group", "name": "Design", "unread": 0}]"""),
            "/api/devices/chat/people/" => Json(HttpStatusCode.OK, "[]"),
            "/api/devices/chat/3/messages/" => Json(HttpStatusCode.OK, stale),
            _ => Json(HttpStatusCode.OK, "{}"),
        };
        var chat = new TeamChatSync(new BackendClient(new HttpClient(_net) { BaseAddress = new Uri("http://127.0.0.1:8000/") }),
            new MessageOutbox(Widget), NullLogger<TeamChatSync>.Instance, () => _now);
        Assert.False(chat.ApplyFileState(3, 55, ChatFiles.FromJson(FileJson(drive: """{"state": "ready"}"""))!)); // nothing cached yet
        chat.Focus("conv:3");
        await chat.SyncAsync("tok", CancellationToken.None);
        Assert.Equal("group", chat.KindOf(3));
        Assert.Null(chat.KindOf(4));

        var ready = FileJson(drive: """{"state": "ready"}""", opens: "anywhere", stateAt: "2026-12-10T09:31:00Z", expires: "null");
        new LiveDispatcher(chat, new LiveWakes()).Apply(Event("chat.message.edited",
            "{\"conversation_id\": 3, \"reason\": \"file_state\", \"line\": {\"id\": 55, \"body\": \"changed?\", \"edited\": true, "
            + "\"edited_at\": \"2026-12-10T09:31:00Z\", \"file\": " + ready + "}}"));
        var line = Assert.Single(chat.Snapshot.Thread!.Messages!);
        Assert.Equal(("ready", "", false), (line.File!.DriveState, line.Body, line.Edited));
        Assert.False(chat.ApplyFileState(3, 55, ChatFiles.FromJson(FileJson(drive: """{"state": "uploading"}"""))!)); // older

        // A pull that answered with the older state (it left before the event) never undoes it.
        _now = _now.AddSeconds(5);
        chat.Wake(3);
        await chat.SyncAsync("tok", CancellationToken.None);
        Assert.Equal("ready", Assert.Single(chat.Snapshot.Thread!.Messages!).File!.DriveState);
    }

    private static LiveEvent Event(string type, string data) =>
        new("1", type, new DateTimeOffset(2026, 12, 10, 9, 31, 0, TimeSpan.Zero), JsonDocument.Parse(data).RootElement.Clone(), false);

    // ---- Fakes ----------------------------------------------------------------------------------------------------

    /// <summary>Stands in for DPAPI in tests (a different "key" can't read it back).</summary>
    private sealed class XorProtector(byte key = 0x5A) : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => [0x01, key, .. plain.Select(b => (byte)(b ^ key))];

        public byte[]? Unprotect(byte[] data) => data.Length >= 2 && data[0] == 0x01 && data[1] == key ? [.. data.Skip(2).Select(b => (byte)(b ^ key))] : null;
    }

    internal sealed record Seen(HttpMethod Method, Uri Uri, string Body, AuthenticationHeaderValue? Auth, string? ContentRange, byte[] Bytes)
    {
        public string Path => Uri.AbsolutePath;
    }

    /// <summary>The backend and Google in one: every request recorded, <see cref="Respond"/> answers.</summary>
    internal sealed class Net : HttpMessageHandler
    {
        private int _ids;
        private int _chunks;

        public List<Seen> Seen { get; } = [];

        public List<byte> Received { get; } = [];

        public Func<Seen, HttpResponseMessage> Respond { get; set; } = _ => throw new InvalidOperationException("No call was expected.");

        /// <summary>This chunk (1-based, counted over the test) is lost on the way: a network error.</summary>
        public int FailChunk { get; set; }

        public bool ExpireOnce { get; set; }

        public bool QuotaFull { get; set; }

        public string NextId() => _ids++ == 0 ? FileId : $"{_ids:00000000}-1d4b-4c55-9a77-0b1f3c2d4e5f";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var seen = new Seen(request.Method, request.RequestUri!, Encoding.UTF8.GetString(bytes), request.Headers.Authorization,
                request.Content?.Headers.ContentRange?.ToString(), bytes);
            lock (Seen)
            {
                Seen.Add(seen);
            }
            return Respond(seen);
        }

        /// <summary>Google's resumable upload: 308 with the Range kept, 201 with the Drive file at the end.</summary>
        public HttpResponseMessage Google(Seen r)
        {
            if (ExpireOnce)
            {
                ExpireOnce = false;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (QuotaFull)
            {
                return Json(HttpStatusCode.Forbidden, """{"error": {"errors": [{"reason": "storageQuotaExceeded"}]}}""");
            }
            var range = ContentRangeHeaderValue.Parse(r.ContentRange!);
            if (range.HasRange)
            {
                if (++_chunks == FailChunk)
                {
                    throw new HttpRequestException("The network went away.");
                }
                if (range.From == Received.Count)
                {
                    Received.AddRange(r.Bytes);
                }
            }
            if (Received.Count == range.Length)
            {
                return Json(HttpStatusCode.Created, $$"""{"id": "{{DriveId}}", "size": "{{range.Length}}"}""");
            }
            var answer = new HttpResponseMessage((HttpStatusCode)308);
            if (Received.Count > 0)
            {
                answer.Headers.TryAddWithoutValidation("Range", $"bytes=0-{Received.Count - 1}");
            }
            return answer;
        }
    }
}
