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

    /// <summary>What the widget gets over the pipe. Always <see cref="TodosReply.Supported"/> (this agent knows to-dos).</summary>
    public TodosReply Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Goes up on every change of <see cref="Snapshot"/> (0 = nothing synced yet).</summary>
    public int Version => Snapshot.Version;

    public async Task SyncAsync(string deviceToken, CancellationToken ct)
    {
        try
        {
            var now = _clock();
            var asked = false;
            if (_api == TaskBackend.Unknown || (_api == TaskBackend.Off && now - _apiCheckedAt >= ApiRecheck))
            {
                await RefreshExtrasAsync(deviceToken, now, ct); // before sending: a new to-do then knows which way to go
                asked = true;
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
            if (_api == TaskBackend.On && (!asked || sent))
            {
                await RefreshExtrasAsync(deviceToken, now, ct);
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

    /// <summary>v1.7 · GET /api/tasks/?scope=personal: the parts the legacy list doesn't carry. Null answer = no task API.</summary>
    private async Task RefreshExtrasAsync(string deviceToken, DateTimeOffset now, CancellationToken ct)
    {
        var extras = await _backend.GetOwnTaskExtrasAsync(deviceToken, ct);
        _apiCheckedAt = now;
        if (extras is null)
        {
            if (_api != TaskBackend.Off)
            {
                _logger.LogInformation("This backend has no /api/tasks/ for the PC (older than 1.7): own tasks go the legacy way");
            }
            _api = TaskBackend.Off;
            _extras = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
            return;
        }
        _api = TaskBackend.On;
        var map = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
        foreach (var x in extras)
        {
            map[x.ClientId] = x;
        }
        _extras = map;
    }

    /// <summary>The legacy list with the v1.7 parts filled in (a due time only for the same day).</summary>
    private DeviceTodo[] Enrich(IReadOnlyList<DeviceTodo> todos) =>
        [.. todos.Select(d => _api == TaskBackend.On && _extras.TryGetValue(d.ClientId, out var x)
            ? d with { Priority = x.Priority, DueTime = x.DueDate == d.DueDate ? x.DueTime : null, Note = x.Note, Visibility = x.Visibility }
            : d)];

    /// <summary>The PC was removed or connected as someone else: forget the old member's to-dos and what they queued.</summary>
    public void Clear()
    {
        _offCheckedAt = DateTimeOffset.MinValue;
        _api = TaskBackend.Unknown;
        _apiCheckedAt = DateTimeOffset.MinValue;
        _extras = new Dictionary<string, OwnTaskExtras>(StringComparer.Ordinal);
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
    /// the legacy PUT can't carry (priority, due time, details) follow with <c>PATCH /api/tasks/&lt;id&gt;/</c>. A backend
    /// older than 1.7 (404) gets the legacy calls only, as in 1.6.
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
                if (v17 && !todo.Deleted && _api != TaskBackend.Off && !_extras.ContainsKey(todo.ClientId))
                {
                    await CreateAsync(deviceToken, todo, now, ct);
                }
                var (outcome, row) = await _backend.SendTodoRowAsync(deviceToken, todo, ct);
                if (outcome == TodoWriteOutcome.Off)
                {
                    return (false, finished.Count > 0);
                }
                if (outcome == TodoWriteOutcome.Refused)
                {
                    _logger.LogWarning("The backend refused a to-do; dropping it");
                }
                else if (v17 && !todo.Deleted && _api == TaskBackend.On && row == todo.UpdatedAt
                    && _extras.TryGetValue(todo.ClientId, out var held) && !SameExtras(todo, held))
                {
                    await PatchAsync(deviceToken, todo, held, ct);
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

    private async Task CreateAsync(string deviceToken, DeviceTodo todo, DateTimeOffset now, CancellationToken ct)
    {
        var (outcome, task) = await _backend.CreateOwnTaskAsync(deviceToken, CreateRequest(todo), ct);
        switch (outcome)
        {
            case OwnTaskOutcome.Off:
                _api = TaskBackend.Off;
                _apiCheckedAt = now;
                break;
            case OwnTaskOutcome.Done:
                _api = TaskBackend.On;
                if (task is not null)
                {
                    _extras[task.ClientId] = task;
                }
                break;
            default:
                // A body this backend won't take (a Make task line it can't see, say): the legacy PUT still makes the task.
                _logger.LogWarning("The backend refused a new task's v1.7 parts; sending it the legacy way");
                break;
        }
    }

    private async Task PatchAsync(string deviceToken, DeviceTodo todo, OwnTaskExtras held, CancellationToken ct)
    {
        var patch = new TaskExtrasPatch(Clip(todo.Note, MaxNote), Due(todo), Priority(todo));
        var (outcome, task) = await _backend.PatchOwnTaskAsync(deviceToken, held.Id, patch, ct);
        if (outcome == OwnTaskOutcome.Done)
        {
            _extras[todo.ClientId] = task ?? held with { Priority = patch.Priority, Note = patch.Note, DueTime = patch.Due?.Time, DueDate = patch.Due?.Date };
        }
        else if (outcome == OwnTaskOutcome.Gone)
        {
            _extras.Remove(todo.ClientId);
        }
    }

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

    /// <summary>What the server holds already says what this to-do says (so no PATCH).</summary>
    internal static bool SameExtras(DeviceTodo todo, OwnTaskExtras held) =>
        held.Priority == Priority(todo) && held.Note == Clip(todo.Note, MaxNote)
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
