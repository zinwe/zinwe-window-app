using System.Globalization;

namespace Zinwe.Agent.Core.Chat;

/// <summary>
/// v1.7 · TASK-07 · files on a task (contract tasks §6.6, DECISIONS L38). A file goes on a task the v1.5 way: it stays on
/// this PC, the service registers it, then attaches it (<c>POST /api/tasks/&lt;id&gt;/attachments/</c>) instead of posting
/// a chat line. The tray queues it as an outbox <c>chat_file</c> item whose chat key is <see cref="TaskKey"/> (a task
/// the backend knows) or <see cref="TodoKey"/> (one of the member's own tasks, by its client id: the service waits
/// until that task has a server id). A remove is the same item with <see cref="Detach"/> and the file id.
/// </summary>
public static class TaskFiles
{
    public const string TaskPrefix = "taskfile:";
    public const string TodoPrefix = "todofile:";

    /// <summary>The <c>action</c> of an outbox item that takes a file off a task.</summary>
    public const string Detach = "detach";

    /// <summary>Tasks §6.6: at most this many files on one task.</summary>
    public const int PerTask = 20;

    /// <summary>A file waits this long for its own new task to reach the server before it is marked "Failed".</summary>
    public static readonly TimeSpan TodoWait = TimeSpan.FromHours(1);

    public static string TaskKey(long taskId) => TaskPrefix + taskId.ToString(CultureInfo.InvariantCulture);

    public static string TodoKey(string clientId) => TodoPrefix + clientId;

    /// <summary>(task id, null) for a task key, (null, client id) for an own-task key, null for anything else.</summary>
    public static (long? TaskId, string? ClientId)? Parse(string? key)
    {
        if (key is null)
        {
            return null;
        }
        if (key.StartsWith(TaskPrefix, StringComparison.Ordinal))
        {
            return long.TryParse(key.AsSpan(TaskPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? (id, null) : null;
        }
        if (key.StartsWith(TodoPrefix, StringComparison.Ordinal) && key.Length > TodoPrefix.Length && key.Length <= TodoPrefix.Length + 64)
        {
            return (null, key[TodoPrefix.Length..]);
        }
        return null;
    }

    public static bool IsTaskKey(string? key) => Parse(key) is not null;

    /// <summary>L38 / Q7: images, documents and other files; no video or audio on a task in v1.7.</summary>
    public static bool Allowed(string name) => ChatFiles.KindOf(name, null) is not (ChatFile.VideoKind or ChatFile.AudioKind);

    // Words (boards v17 WinTaskDetail / WinAddTodo / WinTasks, changes-win.md).
    public const string SectionTitle = "Files";
    public const string AddText = "Add a file";
    public const string AddFilesText = "Add files";
    public const string Note = "Files stay on the PC they came from. They open while that PC is on.";
    public const string SheetNote = "From this PC. Drop or paste works too. Files stay here and open on your other devices while this PC is on.";
    public const string DropTitle = "Drop files to add to this task";
    public const string DropNote = "Up to 20 files on a task. They stay on this PC.";
    public const string NotAllowedText = "This type of file can't go on a task.";
    public const string TooManyText = "A task holds at most 20 files.";
    public const string KeptHereText = "kept on your PC";
    public const string GoneTaskText = "This task was deleted.";
    public const string NotSavedText = "This task isn't saved on Zinwe yet. Try again later.";
    public const string AttachDocument = "Document";
    public const string AttachPhotos = "Photos";
    public const string RemoveText = "Remove";

    /// <summary>The backend refused taking a file off a task (it is still on it): the row's line, with Retry and ✕.</summary>
    public const string NotRemovedText = "Couldn’t remove it from the task. It is still on the task.";

    /// <summary>✕ on a refused take-off: stop trying, the file stays on the task.</summary>
    public const string KeepOnTaskText = "Keep on the task:";

    /// <summary>The picker's filter for the task attach menu: Document (documents, or all files) or Photos (no videos, L38).</summary>
    public static string PickerFilter(bool photos) => photos
        ? "Photos|" + string.Join(";", ChatFiles.PhotoExtensions.Select(e => "*." + e))
        : ChatFiles.PickerFilter(false);

    /// <summary>"Opens while Karan’s PC is on" for someone else's file whose PC is off; "Not shared any more." once it is gone.</summary>
    public static string? StateLine(ChatFile f, DateTimeOffset now)
    {
        if (f.State is { } state && !string.Equals(state, ChatFile.StateOk, StringComparison.OrdinalIgnoreCase))
        {
            return ChatFiles.NotSharedText;
        }
        return f.Mine != true && f.Available == false ? OpensWhileText(f.FirstName()) : null;
    }

    public static string CountLabel(int n) => n == 1 ? "1 file" : n.ToString(CultureInfo.InvariantCulture) + " files";

    public static string SectionLabel(int n) => SectionTitle + " · " + n.ToString(CultureInfo.InvariantCulture);

    public static string OpensWhileText(string first) => "Opens while " + first + "’s PC is on";

    /// <summary>"245 KB · from Ananya", or "1.2 MB · kept on your PC" for the member's own.</summary>
    public static string Meta(ChatFile f) =>
        ChatFiles.FormatSize(f.Size) + " · " + (f.Mine == true ? KeptHereText : "from " + (f.SenderFirst ?? f.SenderName ?? "someone"));

    /// <summary>How many more files fit on a task that holds <paramref name="held"/> (and has <paramref name="queued"/> on the way).</summary>
    public static int Room(int held, int queued) => Math.Max(0, PerTask - held - queued);
}
