using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Core.Live;

/// <summary>Which REST pulls a live event asks for (the service's message loop takes them).</summary>
[Flags]
public enum LiveWake
{
    None = 0,
    Messages = 1,
    Tasks = 2,
    Todos = 4,
    All = Messages | Tasks | Todos,
}

/// <summary>Wake flags plus a signal that cuts the message loop's 1 s wait short.</summary>
public sealed class LiveWakes
{
    private int _flags;
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Wake(LiveWake wake)
    {
        Interlocked.Or(ref _flags, (int)wake);
        Ring();
    }

    /// <summary>Only cut the wait (team chat paces itself; its due times were moved).</summary>
    public void Ring() => Interlocked.Exchange(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public LiveWake Take() => (LiveWake)Interlocked.Exchange(ref _flags, 0);

    public LiveWake Peek => (LiveWake)Volatile.Read(ref _flags);

    /// <summary>Waits up to <paramref name="max"/>, less when something rings.</summary>
    public async Task WaitAsync(TimeSpan max, CancellationToken ct)
    {
        var signal = Volatile.Read(ref _signal).Task;
        if (Peek != LiveWake.None)
        {
            return;
        }
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(signal, Task.Delay(max, timer.Token));
        await timer.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }
}

/// <summary>
/// v1.7 · CHAT-02 · turns live events into the service's existing work (§3.7 table):
/// <list type="bullet">
/// <item>team chat lines without a file: applied into the cached thread under <see cref="TeamChatSync"/>'s lock (R2 by
///   <c>at</c>), then the list (and the open thread) are pulled. A line with a file, or a cut (<c>fetch</c>) one, is
///   only pulled: the Windows client never follows a URL from event data (§3.7).</item>
/// <item>reads, conversations, settings: the team chat list / open thread is pulled at once;</item>
/// <item>task chat lines: the open task thread is pulled;</item>
/// <item><c>admin_chat.*</c>: the admin chat is pulled; <c>task.*</c>: the owner's tasks and/or the own to-dos.</item>
/// </list>
/// Anything else (<c>task.placed</c>, <c>feed.changed</c>, <c>work.changed</c>, later names) is ignored.
/// </summary>
/// <remarks>v1.8 (v18 §3.10): <c>chat.message.edited</c> with reason <c>file_state</c> (G3) moves only the line's file state,
/// by its <c>state_at</c>; <c>drive.changed</c> calls <see cref="DriveChanged"/> (the files info is read again when the
/// rules version grows); <c>file.drive_job</c> calls <see cref="DriveJob"/> (the file sync acts only when the holder is this
/// PC).</remarks>
public sealed class LiveDispatcher(TeamChatSync chat, LiveWakes wakes, ILogger<LiveDispatcher>? logger = null) : ILiveSink
{
    private readonly ILogger _logger = logger ?? NullLogger<LiveDispatcher>.Instance;

    /// <summary>v1.8 · <c>drive.changed</c>: (connected, rules_version), either null when the event left it out.</summary>
    public Action<bool?, long?>? DriveChanged { get; set; }

    /// <summary>v1.8 · <c>file.drive_job</c>: (file_id, holder).</summary>
    public Action<string, string?>? DriveJob { get; set; }

    public void Apply(LiveEvent e)
    {
        var data = e.Data;
        switch (e.Type)
        {
            case "chat.message.edited" when LiveJson.Text(data, "reason") == "file_state":
            {
                // G3: only line.file, only when not older (state_at); never "edited", never a URL followed.
                var conversation = LiveJson.Long(data, "conversation_id");
                if (conversation is { } id && !e.Fetch && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("line", out var line)
                    && LiveJson.Long(line, "id") is { } lineId && line.TryGetProperty("file", out var f) && ChatFiles.FromJson(f) is { } file)
                {
                    chat.ApplyFileState(id, lineId, file);
                }
                chat.Wake(conversation, TeamChatSync.LineListGap);
                break;
            }
            case "drive.changed":
                DriveChanged?.Invoke(data.ValueKind == JsonValueKind.Object && data.TryGetProperty("connected", out var c)
                    && c.ValueKind is JsonValueKind.True or JsonValueKind.False ? c.ValueKind == JsonValueKind.True : null,
                    LiveJson.Long(data, "rules_version"));
                return;
            case "file.drive_job":
                if (LiveJson.Text(data, "file_id") is { } fileId && ChatFiles.IsValidId(fileId))
                {
                    DriveJob?.Invoke(fileId.ToLowerInvariant(), LiveJson.Text(data, "holder"));
                }
                return;
            case "chat.message.new":
            case "chat.message.edited":
            {
                var conversation = LiveJson.Long(data, "conversation_id");
                if (conversation is { } id && !e.Fetch && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("line", out var line) && !HasFile(line) && ChatJson.Message(line) is { } message)
                {
                    chat.ApplyLine(id, message, e.At);
                }
                chat.Wake(conversation, TeamChatSync.LineListGap);
                break;
            }
            case "chat.message.deleted":
            {
                var conversation = LiveJson.Long(data, "conversation_id");
                if (conversation is { } id && LiveJson.Long(data, "line_id") is { } lineId)
                {
                    chat.DeleteLine(id, lineId);
                }
                chat.Wake(conversation, TeamChatSync.LineListGap);
                break;
            }
            case "chat.read":
                // Every reader in a group sends one to everyone: the list and the open thread's ticks follow, paced.
                chat.Wake(LiveJson.Long(data, "conversation_id"), TeamChatSync.ReadListGap, paceThread: true);
                break;
            case "chat.conversation.removed":
                chat.Wake(LiveJson.Long(data, "conversation_id"));
                break;
            case "chat.conversation.upsert":
                chat.Wake(data.ValueKind == JsonValueKind.Object && data.TryGetProperty("conversation", out var conv)
                    ? LiveJson.Long(conv, "id") : null);
                break;
            case "chat.settings":
                chat.Wake(null);
                break;
            case "task.chat.message.new":
            case "task.chat.read":
                if (LiveJson.Long(data, "task_id") is { } taskId)
                {
                    chat.WakeTask(taskId);
                }
                wakes.Ring();
                break;
            case "admin_chat.message.new":
            case "admin_chat.message.updated":
            case "admin_chat.message.deleted":
            case "admin_chat.read":
                wakes.Wake(LiveWake.Messages);
                break;
            case "task.upsert":
                wakes.Wake(TaskWake(data));
                break;
            case "task.removed":
                wakes.Wake(LiveWake.Tasks | LiveWake.Todos);
                break;
            default:
                _logger.LogTrace("Live event {Type} ignored", e.Type);
                return;
        }
        wakes.Ring();
    }

    public void Resync()
    {
        chat.Wake(null);
        wakes.Wake(LiveWake.All);
    }

    /// <summary>A personal task is an own to-do here; an assigned one is the owner's task; unknown (cut): both.</summary>
    private static LiveWake TaskWake(JsonElement data)
    {
        var kind = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("task", out var task) ? LiveJson.Text(task, "kind") : null;
        return kind switch
        {
            "personal" => LiveWake.Todos,
            "assigned" => LiveWake.Tasks,
            _ => LiveWake.Tasks | LiveWake.Todos,
        };
    }

    private static bool HasFile(JsonElement line) =>
        line.ValueKind == JsonValueKind.Object && line.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object;
}
