using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using DueBody = Zinwe.Agent.Core.Backend.TaskDue;

namespace Zinwe.Agent.Core.Tasks;

/// <summary>
/// The member's own to-dos, kept in step by the service on the chat loop, the same way as <see cref="TaskSync"/>:
/// <list type="number">
/// <item>sends what the member changed (the widget queues <c>todo</c> items in the shared outbox: they survive offline
///   and a restart, and are retried until the backend stored or refused them);</item>
/// <item>then pulls <c>GET todos/</c> into <see cref="Snapshot"/>, which the pipe hands to the widget (request "todos").
///   <see cref="Version"/> goes up whenever the snapshot changes; the status carries it. The widget merges the list
///   into its own tasks.json, which stays the member's copy: this class never touches that file.</item>
/// </list>
/// An older backend (404) or a plan without tasks (403) turns the snapshot <see cref="TaskBackend.Off"/>: the to-dos stay
/// on the PC, whatever was queued is dropped (the widget still has it, marked unsent), and the agent asks again every
/// <see cref="OffRecheck"/>. The last snapshot is kept in the agent's data folder. Never throws to the caller except on
/// cancellation.
/// </summary>
public sealed class TodoSync
{
    public static readonly TimeSpan OffRecheck = TimeSpan.FromMinutes(10);

    /// <summary>v1.7: a backend without <c>/api/tasks/</c> is asked again this often (an upgrade turns it on).</summary>
    public static readonly TimeSpan ApiRecheck = TimeSpan.FromHours(1);

    /// <summary>v1.7: with nothing sent and no live wake, the task API's parts are read again this often (live off: changes from the web or phone).</summary>
    public static readonly TimeSpan ExtrasEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// v1.7 (L74(3) review fix): a <c>changed_since</c> walk only ever hears of rows that changed, so a row missed once
    /// would never heal (a plan off then on answers <c>results: []</c> with a <c>server_time</c> while off). The whole list
    /// is read again this often anyway.
    /// </summary>
    public static readonly TimeSpan FullEvery = TimeSpan.FromHours(24);

    /// <summary>
    /// v1.7: the legacy list holds a task the task API's map doesn't (a missed row): read the whole list again, at most
    /// this often (a task the API never lists would otherwise cost a full read every round).
    /// </summary>
    public static readonly TimeSpan MissingRecheck = TimeSpan.FromMinutes(30);

    /// <summary>v1.7: after a task API failure (network, 429, 5xx) only the legacy calls run for this long.</summary>
    public static readonly TimeSpan ApiBackoff = TimeSpan.FromMinutes(1);

    private const int MaxOwedTries = 3;
    private const int MaxOwnStamps = 2000;

    public const string CreatedVia = "windows";
    public const int MaxNote = 1000;
    public const int MaxTitle = 200;

    private const string CacheFile = "todos-cache.json";

    private readonly BackendClient _backend;
    private readonly MessageOutbox _outbox;
    private readonly ILogger<TodoSync> _logger;
    private readonly string? _cachePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _lock = new();
    private TodosReply _snapshot = new(Supported: true);
    private string _fingerprint = "";
    private DateTimeOffset _offCheckedAt = DateTimeOffset.MinValue;
    // v1.7 · TASK-04: whether /api/tasks/ is here, and what it holds per client_id (priority, due time, note, visibility).
    private string _api = TaskBackend.Unknown;
    private DateTimeOffset _apiCheckedAt = DateTimeOffset.MinValue;
    private Dictionary<string, OwnTaskExtras> _extras = new(StringComparer.Ordinal);
    private DateTimeOffset _extrasAt = DateTimeOffset.MinValue;
    // L74(3) · the server_time of the last task API answer: the next refresh asks only for what changed since (C31/C33).
    private DateTimeOffset? _extrasSince;
    // When the task API was last read in full (no changed_since), and whether the next read must be full.
    private DateTimeOffset _extrasFullAt = DateTimeOffset.MinValue;
    private bool _extrasFullWanted;
    // TASK-07 · client_id → server id, for files put on an own task (read from the file loop's thread).
    private volatile Dictionary<string, long> _ids = new(StringComparer.Ordinal);
    private volatile bool _filesWanted;
    private DateTimeOffset _apiRestUntil = DateTimeOffset.MinValue;
    // Writes that stood whose priority / time / details still have to go by PATCH (create refused, task API failing).
    private readonly Dictionary<string, (DeviceTodo Todo, int Tries)> _owed = new(StringComparer.Ordinal);
    // Per client_id: the newest server-clock stamp of this PC's own v1.7 writes (POST 201, PATCH, a re-stamped PUT).
    private readonly Dictionary<string, DateTimeOffset> _ownStamps = new(StringComparer.Ordinal);

    public TodoSync(BackendClient backend, MessageOutbox outbox, ILogger<TodoSync> logger, string? dataDirectory = null,
        Func<DateTimeOffset>? clock = null)
    {
        _backend = backend;
        _outbox = outbox;
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cachePath = dataDirectory is null ? null : Path.Combine(dataDirectory, CacheFile);
        if (LoadCache() is { } cached)
        {
            Publish(TaskBackend.On, cached.Todos, cached.MemberId, cached.SyncedAt);
        }
    }

    /// <summary>TASK-07 · the server id of an own task (null = not on the server yet, or no task API here).</summary>
    public long? ServerIdOf(string clientId) => _ids.TryGetValue(clientId, out var id) ? id : null;

    /// <summary>TASK-07 · a file went on or off an own task: read the task API on the next round.</summary>
    public void FilesChanged() => _filesWanted = true;

    /// <summary>What the widget gets over the pipe. Always <see cref="TodosReply.Supported"/> (this agent knows to-dos).</summary>
    public TodosReply Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Goes up on every change of <see cref="Snapshot"/> (0 = nothing synced yet).</summary>
    public int Version => Snapshot.Version;

    /// <summary>
    /// One round: send what is queued, pull the list, and (v1.7) refresh what <c>/api/tasks/</c> holds when that is
    /// worth a call: after this PC sent something, on a live <c>task.*</c> wake (<paramref name="woken"/>), while a
    /// v1.7 part is still owed, or every <see cref="ExtrasEvery"/>. A failing v1.7 call never holds the legacy path up:
    /// the to-dos still go by PUT, and the v1.7 calls rest for <see cref="ApiBackoff"/>.
    /// </summary>
    public async Task SyncAsync(string deviceToken, CancellationToken ct, bool woken = false)
    {
        try
        {
            var now = _clock();
            var asked = false;
            if (!ApiResting(now) && (_api == TaskBackend.Unknown || (_api == TaskBackend.Off && now - _apiCheckedAt >= ApiRecheck)))
            {
                asked = await TryRefreshExtrasAsync(deviceToken, now, ct); // before sending: a new to-do then knows which way to go
            }
            var (on, sent) = await DrainAsync(deviceToken, now, ct);
            if (!on)
            {
                TurnOff(now);
                return;
            }
            if (Snapshot.Backend == TaskBackend.Off && now - _offCheckedAt < OffRecheck)
            {
                return;
            }
            var list = await _backend.GetTodosAsync(deviceToken, ct);
            if (list is null)
            {
                TurnOff(now);
                return;
            }
            if (_api == TaskBackend.On && !asked && MissesRows(list.Todos ?? [], now))
            {
                _extrasFullWanted = true; // a task the map doesn't know: the delta walk missed it, read everything
            }
            if (_api == TaskBackend.On && !ApiResting(now)
                && (sent || (!asked && (woken || _filesWanted || _extrasFullWanted || _owed.Count > 0 || now - _extrasAt >= ExtrasEvery))))
            {
                _filesWanted = false;
                await TryRefreshExtrasAsync(deviceToken, now, ct);
            }
            if (_api == TaskBackend.On && _owed.Count > 0 && !ApiResting(now))
            {
                await SettleOwedAsync(deviceToken, list.Todos ?? [], now, ct);
            }
            list = list with { Todos = Enrich(list.Todos ?? []) };
            Publish(TaskBackend.On, list.Todos ?? [], list.MemberId, now);
            SaveCache(list, now);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug("To-do sync deferred: {Error}", e.Message);
        }
        catch (DeviceRejectedException)
        {
            // The heartbeat owns "removed" (it wipes the identity and calls Clear).
        }
    }

    /// <summary>The v1.7 calls failed a moment ago (network, 429, 5xx): only the legacy calls run until then.</summary>
    private bool ApiResting(DateTimeOffset now) => now < _apiRestUntil;

    private void Rest(DateTimeOffset now, Exception e, string what)
    {
        _apiRestUntil = now + ApiBackoff;
        _logger.LogDebug("The task API failed ({What}): own tasks go the legacy way for a minute. {Error}", what, e.Message);
    }

    private static bool IsTransient(Exception e, CancellationToken ct) =>
        e is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested;

    /// <summary><see cref="RefreshExtrasAsync"/>; a failure rests the v1.7 calls and keeps what was known. True when it answered.</summary>
    private async Task<bool> TryRefreshExtrasAsync(string deviceToken, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await RefreshExtrasAsync(deviceToken, now, ct);
            return true;
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            Rest(now, e, "list");
            return false;
        }
    }

    /// <summary>
    /// v1.7 · GET /api/tasks/?scope=personal: the parts the legacy list doesn't carry. Null answer = no task API. The
    /// first call (and any after <see cref="Clear"/>, a refused <c>changed_since</c> or an answer without
    /// <c>server_time</c>) reads every page; later ones (L74(3)) ask only for what changed since the last
    /// <c>server_time</c>, drop rows whose <c>rev</c> is older than the one held, and drop deleted and removed tasks.
    /// </summary>
    private async Task RefreshExtrasAsync(string deviceToken, DateTimeOffset now, CancellationToken ct)
    {
        var full = _api != TaskBackend.On || _extrasFullWanted || now - _extrasFullAt >= FullEvery;
        var since = full ? null : _extrasSince;
        var answer = await _backend.GetTaskListAsync(deviceToken, "personal", since, ct);
        if (answer is { SinceTooOld: true })
        {
            _logger.LogDebug("The task API refused the stored changed_since: loading every own task again");
            since = null;
            answer = await _backend.GetTaskListAsync(deviceToken, "personal", null, ct);
        }
        _apiCheckedAt = now;
        if (answer is null)
        {
            if (_api != TaskBackend.Off)
            {
                _logger.LogInformation("This backend has no /api/tasks/ for the PC (older than 1.7): own tasks go the legacy way");
            }
            _api = TaskBackend.Off;
            _extras = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
            _extrasSince = null;
            _owed.Clear();
            return;
        }
        _api = TaskBackend.On;
        _extrasAt = now;
        if (since is null)
        {
            _extrasFullAt = now;
            _extrasFullWanted = false;
        }
        _extras = MergeExtras(since is null ? null : _extras, answer.Rows);
        _extrasSince = answer.ServerTime;
    }

    /// <summary>
    /// A full answer (<paramref name="held"/> null) replaces the map; a delta changes it row by row: a removal
    /// tombstone or a deleted task goes, an older <c>rev</c> than the one held is ignored, anything else replaces.
    /// </summary>
    internal static Dictionary<string, OwnTaskExtras> MergeExtras(IReadOnlyDictionary<string, OwnTaskExtras>? held,
        IReadOnlyList<TaskListRow> rows)
    {
        var map = held is null
            ? new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal)
            : new Dictionary<string, OwnTaskExtras>(held, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var known = map.Values.FirstOrDefault(x => x.Id == row.Id);
            if (known is not null && row.Rev is { } rev && known.Rev is { } had && rev < had)
            {
                continue; // older than what we hold (the 10 s overlap, or a late page)
            }
            if (row.Removed || row.Deleted)
            {
                if (known is not null)
                {
                    map.Remove(known.ClientId);
                }
                if (row.Extras is { } gone)
                {
                    map.Remove(gone.ClientId);
                }
                continue;
            }
            if (row.Extras is { ClientId.Length: > 0 } x)
            {
                if (known is not null && known.ClientId != x.ClientId)
                {
                    map.Remove(known.ClientId);
                }
                map[x.ClientId] = x;
            }
        }
        return map;
    }

    /// <summary>
    /// The legacy list holds a live task the task API's map has no row for, and the last full read is older than
    /// <see cref="MissingRecheck"/>. (Deleted legacy rows don't count: the task API drops them too.)
    /// </summary>
    private bool MissesRows(IReadOnlyList<DeviceTodo> todos, DateTimeOffset now) =>
        now - _extrasFullAt >= MissingRecheck && todos.Any(t => !t.Deleted && t.ClientId.Length > 0 && !_extras.ContainsKey(t.ClientId));

    /// <summary>The legacy list with the v1.7 parts filled in (a due time only for the same day).</summary>
    private DeviceTodo[] Enrich(IReadOnlyList<DeviceTodo> todos) =>
        [.. todos.Select(d => _api == TaskBackend.On && _extras.TryGetValue(d.ClientId, out var x)
            ? d with
            {
                Priority = x.Priority, DueTime = x.DueDate == d.DueDate ? x.DueTime : null, Note = x.Note, Visibility = x.Visibility,
                Attachments = x.Attachments,
            }
            : d)];

    /// <summary>The PC was removed or connected as someone else: forget the old member's to-dos and what they queued.</summary>
    public void Clear()
    {
        _offCheckedAt = DateTimeOffset.MinValue;
        _api = TaskBackend.Unknown;
        _apiCheckedAt = DateTimeOffset.MinValue;
        _apiRestUntil = DateTimeOffset.MinValue;
        _extrasAt = DateTimeOffset.MinValue;
        _extrasSince = null;
        _extrasFullAt = DateTimeOffset.MinValue;
        _extrasFullWanted = false;
        _extras = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
        _owed.Clear();
        _ownStamps.Clear();
        _outbox.RemoveTodos();
        Publish(TaskBackend.Unknown, [], null, null);
        DeleteCache();
    }

    private void TurnOff(DateTimeOffset now)
    {
        _offCheckedAt = now;
        if (Snapshot.Backend != TaskBackend.Off)
        {
            _logger.LogInformation("This backend keeps no to-dos for the PC (older backend or plan): they stay on the PC");
        }
        _outbox.RemoveTodos();
        _extras = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
        _extrasSince = null;
        _owed.Clear();
        Publish(TaskBackend.Off, [], null, now);
        DeleteCache();
    }

    /// <summary>
    /// Send each queued to-do in order; remove the ones the backend stored or refused. Stops on a network error.
    /// <c>On</c> false when the backend has no to-dos for this PC; <c>Sent</c> true when anything went up.
    ///
    /// v1.7 · TASK-04 (contract tasks §6.5, §10): a new own task is made with <c>POST /api/tasks/</c> (<c>who.me</c>, its
    /// id as <c>client_id</c>, priority, due time, checklist, details, and the chat line for Make task). The legacy PUT /
    /// DELETE then carries its state as before: on a 1.7 backend it writes the same personal task, last write wins by the
    /// member's clock, so an offline edit never overwrites a newer one. When that write is the one that stands, the parts
    /// the legacy PUT can't carry (priority, due time, details) follow with <c>PATCH /api/tasks/&lt;id&gt;/</c>; when they
    /// can't go now (the create was refused, the task API failed) they are owed and sent after the next list. A backend
    /// older than 1.7 (404) gets the legacy calls only, as in 1.6. A failing task API never stops the legacy calls.
    /// </summary>
    private async Task<(bool On, bool Sent)> DrainAsync(string deviceToken, DateTimeOffset now, CancellationToken ct)
    {
        var pending = _outbox.PendingTodos();
        if (pending.Count == 0)
        {
            return (true, false);
        }
        var finished = new List<string>();
        try
        {
            foreach (var item in pending)
            {
                if (MessageOutbox.ReadTodo(item) is not { } todo)
                {
                    finished.Add(item.Id); // nothing any backend could take: drop it
                    continue;
                }
                var v17 = todo.Priority is not null; // a 1.7 tray's item (a 1.6 one leaves the v1.7 parts alone)
                if (v17)
                {
                    _owed.Remove(todo.ClientId); // this newer change carries its own parts
                }
                if (v17 && !todo.Deleted && _api != TaskBackend.Off && !ApiResting(now) && !_extras.ContainsKey(todo.ClientId))
                {
                    await CreateAsync(deviceToken, todo, now, ct);
                }
                var (outcome, row, stamp) = await SendLegacyAsync(deviceToken, todo, ct);
                if (outcome == TodoWriteOutcome.Off)
                {
                    return (false, finished.Count > 0);
                }
                if (outcome == TodoWriteOutcome.Refused)
                {
                    _logger.LogWarning("The backend refused a to-do; dropping it");
                }
                else if (v17 && !todo.Deleted && _api != TaskBackend.Off && row == stamp)
                {
                    var stood = todo with { UpdatedAt = stamp };
                    if (_api == TaskBackend.On && !ApiResting(now) && _extras.TryGetValue(todo.ClientId, out var held))
                    {
                        if (!SameExtras(stood, held))
                        {
                            await TryPatchAsync(deviceToken, stood, held, now, ct);
                        }
                    }
                    else
                    {
                        Owe(stood, 0);
                    }
                }
                finished.Add(item.Id); // stored or refused for good: either way, never again
            }
            return (true, finished.Count > 0);
        }
        finally
        {
            _outbox.Remove(finished);
            if (finished.Count > 0)
            {
                _logger.LogInformation("Sent {Count} to-do(s)", finished.Count);
            }
        }
    }

    /// <summary>
    /// The legacy PUT / DELETE, and its stamp. The server stamps this PC's own v1.7 create and PATCH with ITS clock; on a
    /// PC whose clock is behind, a later change here would then carry an older stamp and lose to our own earlier write.
    /// When the copy that beat this one is ours (stamped no later than our last v1.7 write's answer), this change is
    /// the newer one: it goes again stamped just after that copy. A copy from anyone else still wins as before.
    /// </summary>
    private async Task<(TodoWriteOutcome Outcome, DateTimeOffset? Row, DateTimeOffset Stamp)> SendLegacyAsync(
        string deviceToken, DeviceTodo todo, CancellationToken ct)
    {
        var stamp = todo.UpdatedAt;
        var (outcome, row) = await _backend.SendTodoRowAsync(deviceToken, todo, ct);
        if (outcome == TodoWriteOutcome.Done && row is { } beaten && beaten > stamp
            && _ownStamps.TryGetValue(todo.ClientId, out var ours) && beaten <= ours)
        {
            stamp = beaten.AddMilliseconds(1);
            (outcome, row) = await _backend.SendTodoRowAsync(deviceToken, todo with { UpdatedAt = stamp }, ct);
            if (outcome == TodoWriteOutcome.Done && row == stamp)
            {
                MarkOwn(todo.ClientId, stamp);
            }
        }
        return (outcome, row, stamp);
    }

    /// <summary>This PC wrote the task at (or before) <paramref name="at"/> on the server's clock.</summary>
    private void MarkOwn(string clientId, DateTimeOffset at)
    {
        if (_ownStamps.Count >= MaxOwnStamps && !_ownStamps.ContainsKey(clientId))
        {
            _ownStamps.Clear(); // only a guard: a later change then falls back to plain last-write-wins
        }
        _ownStamps[clientId] = _ownStamps.TryGetValue(clientId, out var held) && held > at ? held : at;
    }

    private void Owe(DeviceTodo stood, int tries)
    {
        if (tries >= MaxOwedTries)
        {
            _owed.Remove(stood.ClientId);
            _logger.LogDebug("Gave up sending a task's priority, time and details; the next change sends them again");
            return;
        }
        _owed[stood.ClientId] = (stood, tries);
    }

    /// <summary>
    /// The v1.7 parts still owed for writes that stood: sent by PATCH once the task is known here. Dropped when a newer
    /// copy stands on the server (an edit elsewhere, or a later one of ours), or after <see cref="MaxOwedTries"/> rounds.
    /// </summary>
    private async Task SettleOwedAsync(string deviceToken, IReadOnlyList<DeviceTodo> list, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var (clientId, (todo, tries)) in _owed.ToList())
        {
            if (list.FirstOrDefault(d => d.ClientId == clientId) is not { Deleted: false } row || row.UpdatedAt != todo.UpdatedAt)
            {
                _owed.Remove(clientId);
                continue;
            }
            if (!_extras.TryGetValue(clientId, out var held))
            {
                Owe(todo, tries + 1);
                continue;
            }
            _owed.Remove(clientId);
            if (!SameExtras(todo, held) && !await TryPatchAsync(deviceToken, todo, held, now, ct, tries + 1))
            {
                return; // resting now: the rest waits too
            }
        }
    }

    private async Task CreateAsync(string deviceToken, DeviceTodo todo, DateTimeOffset now, CancellationToken ct)
    {
        var request = CreateRequest(todo);
        try
        {
            var (outcome, task, created) = await _backend.CreateOwnTaskAsync(deviceToken, request, ct);
            if (outcome == OwnTaskOutcome.Refused && request.Source is not null)
            {
                // Make task from a line the server can't find any more (deleted before this PC was back online): the
                // task is still the member's; it is made without the line.
                _logger.LogInformation("The backend refused a new task's chat line; making it without the line");
                (outcome, task, created) = await _backend.CreateOwnTaskAsync(deviceToken, request with { Source = null }, ct);
            }
            switch (outcome)
            {
                case OwnTaskOutcome.Off:
                    _api = TaskBackend.Off;
                    _apiCheckedAt = now;
                    _owed.Clear();
                    break;
                case OwnTaskOutcome.Done:
                    _api = TaskBackend.On;
                    if (task is not null)
                    {
                        _extras[task.ClientId] = task;
                        if (created && task.UpdatedAt is { } at)
                        {
                            MarkOwn(task.ClientId, at);
                        }
                    }
                    break;
                default:
                    // A body this backend won't take: the legacy PUT still makes the task; its v1.7 parts are owed.
                    _logger.LogWarning("The backend refused a new task's v1.7 parts; sending it the legacy way");
                    break;
            }
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            Rest(now, e, "create");
        }
    }

    /// <summary>PATCH the v1.7 parts. False when the task API failed (it rests, and the parts stay owed).</summary>
    private async Task<bool> TryPatchAsync(string deviceToken, DeviceTodo todo, OwnTaskExtras held, DateTimeOffset now, CancellationToken ct,
        int tries = 0)
    {
        try
        {
            await PatchAsync(deviceToken, todo, held, ct);
            return true;
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            Rest(now, e, "patch");
            Owe(todo, tries);
            return false;
        }
    }

    private async Task PatchAsync(string deviceToken, DeviceTodo todo, OwnTaskExtras held, CancellationToken ct)
    {
        var note = NoteFor(todo, held);
        var patch = new TaskExtrasPatch(note, Due(todo), Priority(todo));
        var (outcome, task) = await _backend.PatchOwnTaskAsync(deviceToken, held.Id, patch, ct);
        if (outcome == OwnTaskOutcome.Done)
        {
            _extras[todo.ClientId] = task ?? held with
            {
                Priority = patch.Priority, Note = note ?? held.Note, DueTime = patch.Due?.Time, DueDate = patch.Due?.Date,
            };
            if (task?.UpdatedAt is { } at)
            {
                MarkOwn(todo.ClientId, at); // the PATCH moved the task's stamp to the server's clock
            }
        }
        else if (outcome == OwnTaskOutcome.Gone)
        {
            _extras.Remove(todo.ClientId);
        }
    }

    /// <summary>
    /// The details to PATCH, or null to leave the server's alone. Privacy (D3): details go up only to a task the server
    /// says is <c>private</c>. A moved 1.6 to-do (<c>owner_can_read</c>, the tray sends no details for it) and a task
    /// whose visibility the server didn't give never get them: the 1.6 app promised details stay on the PC.
    /// </summary>
    internal static string? NoteFor(DeviceTodo todo, OwnTaskExtras held) =>
        todo.Note is not null && held.Visibility == DeviceTodo.Private ? Clip(todo.Note, MaxNote) : null;

    internal static TaskCreateRequest CreateRequest(DeviceTodo todo) => new(
        Clip(todo.Title, MaxTitle),
        new TaskWho(true),
        Clip(todo.Note, MaxNote),
        Due(todo),
        Priority(todo),
        [.. (todo.Steps ?? []).Take(50).Select(s => new TaskChecklistItem(Clip(s.Title, MaxTitle)))],
        todo.ClientId,
        CreatedVia,
        todo.SourceKind is { Length: > 0 } kind && todo.SourceId is { } id ? new TaskSource(kind, id) : null);

    /// <summary>What the server holds already says what this to-do says (so no PATCH). Details count only where they may go up.</summary>
    internal static bool SameExtras(DeviceTodo todo, OwnTaskExtras held) =>
        held.Priority == Priority(todo) && (NoteFor(todo, held) is not { } note || held.Note == note)
        && held.DueDate == todo.DueDate && held.DueTime == (todo.DueDate is null ? null : todo.DueTime);

    private static DueBody? Due(DeviceTodo todo) => todo.DueDate is { } date ? new DueBody(date, todo.DueTime) : null;

    private static string Priority(DeviceTodo todo) => todo.Priority == DeviceTodo.High ? DeviceTodo.High : DeviceTodo.Normal;

    private static string Clip(string? text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }

    private void Publish(string backend, IReadOnlyList<DeviceTodo> todos, long? memberId, DateTimeOffset? syncedAt)
    {
        _ids = _api == TaskBackend.On
            ? _extras.Values.Where(x => x.ClientId.Length > 0).GroupBy(x => x.ClientId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal)
            : new Dictionary<string, long>(StringComparer.Ordinal);
        lock (_lock)
        {
            var print = backend + "|" + _api + "|" + memberId + "|" + JsonSerializer.Serialize(todos.ToArray(), BackendJsonContext.Default.DeviceTodoArray);
            var current = Volatile.Read(ref _snapshot);
            var changed = print != _fingerprint;
            _fingerprint = print;
            Volatile.Write(ref _snapshot, new TodosReply(
                Supported: true, Backend: backend, Todos: todos, MemberId: memberId, SyncedAt: syncedAt,
                Version: changed ? current.Version + 1 : current.Version, TasksApi: _api));
        }
    }

    private (DateTimeOffset SyncedAt, long? MemberId, DeviceTodo[] Todos)? LoadCache()
    {
        try
        {
            if (_cachePath is null || !File.Exists(_cachePath))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(_cachePath));
            var syncedAt = doc.RootElement.GetProperty("synced_at").GetDateTimeOffset();
            var list = doc.RootElement.GetProperty("list").Deserialize(BackendJsonContext.Default.DeviceTodoList);
            return (syncedAt, list?.MemberId, [.. list?.Todos ?? []]);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        {
            return null; // unreadable: the next sync rebuilds it
        }
    }

    private void SaveCache(DeviceTodoList list, DateTimeOffset syncedAt)
    {
        if (_cachePath is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var json = "{\"synced_at\": " + JsonSerializer.Serialize(syncedAt) + ", \"list\": "
                + JsonSerializer.Serialize(list, BackendJsonContext.Default.DeviceTodoList) + "}";
            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Could not keep the to-do list on disk: {Error}", e.Message);
        }
    }

    private void DeleteCache()
    {
        try
        {
            if (_cachePath is not null && File.Exists(_cachePath))
            {
                File.Delete(_cachePath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
