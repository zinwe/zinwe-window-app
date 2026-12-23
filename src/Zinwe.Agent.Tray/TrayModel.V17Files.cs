using System.Diagnostics;
using System.IO;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray;

/// <summary>
/// v1.7 · TASK-07 (N5) · files on tasks, and WA-03 (N6) · paste or drop a file into a chat or a task (tasks §6.6, DECISIONS
/// L38, L44; boards WinTasks, WinTaskDetail, WinAddTodo). A file stays on this PC, as in chat: the tray queues an outbox
/// <c>chat_file</c> item whose chat key is the task's (<see cref="TaskFiles.TaskKey"/>, or <see cref="TaskFiles.TodoKey"/>
/// for one of the member's own tasks by its client id), and the service registers it and puts it on the task. Taking one
/// of the member's own files off a task is the same item with <see cref="TaskFiles.Detach"/>.
/// Shown only where the service and backend have task files: an owner's task whose files the service read
/// (<see cref="DeviceTask.Attachments"/> not null), or an own task on the task API. Older ones show nothing new.
/// No video or audio on a task (L38), 20 files a task, the plan's size limit.
/// </summary>
public sealed partial class TrayModel
{
    /// <summary>Where pasted pictures are saved (the member's own widget folder; kept 30 days, like a shared file).</summary>
    public string PastedFolder => Path.Combine(_widgetDir, "pasted");

    /// <summary>A paste that was refused or failed (a picture too big, out of memory): said once in the snack.</summary>
    public void SayPaste(string text) => ShowSnack(text, [("OK", CloseSnack)]);

    /// <summary>The open thread's person (first name) or group, for "Drop files to send to Ananya" and the recording line.</summary>
    public string ThreadFirstName => OpenConversation is { IsGroup: true } g ? g.Name : First(ThreadHeader.Title);

    /// <summary>An own task's files, from the service's to-do list (the task API's <c>attachments</c>), by its client id.</summary>
    private IReadOnlyList<ChatFile>? OwnAttachments(MemberTask t) =>
        t.ClientId is { } id && _todos?.TasksApi == TaskBackend.On
            ? _todos.Todos?.FirstOrDefault(d => d.ClientId == id)?.Attachments ?? []
            : null;

    /// <summary>The task's chat key for its files, or null when it can't hold any (an own task never shared).</summary>
    public static string? TaskFileKey(TaskItem it) =>
        it.Own ? it.Local?.ClientId is { Length: > 0 } cid ? TaskFiles.TodoKey(cid) : null : TaskFiles.TaskKey(it.Task.Id);

    /// <summary>Task files show on this task: the service read them (a 1.7 service and backend).</summary>
    public bool TaskFilesShown(TaskItem it) => Status?.FilesVersion is not null && it.Task.Attachments is not null && TaskFileKey(it) is not null;

    /// <summary>Files can be added to this task from this PC now (files on, whatever its status).</summary>
    /// <remarks>L80(1): a finished task takes files too, as the backend and the web allow.</remarks>
    public bool CanAddTaskFiles(TaskItem it) => FilesOn && TaskFilesShown(it);

    /// <summary>
    /// The task's files, without the ones this member is taking off. A take-off the backend refused (403, a 4xx) does not
    /// hide its file: the file is still on the task, and its row says so with Retry and ✕ (<see cref="RefusedDetach"/>).
    /// </summary>
    public IReadOnlyList<ChatFile> TaskFilesOf(TaskItem it)
    {
        var files = it.Task.Attachments ?? [];
        if (files.Count == 0 || TaskFileKey(it) is not { } key)
        {
            return files;
        }
        var leaving = PendingFileItems(key).Where(i => i.Action == TaskFiles.Detach && i.FileId is not null && !i.Refused)
            .Select(i => i.FileId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return leaving.Count == 0 ? files : [.. files.Where(f => !leaving.Contains(f.Id))];
    }

    /// <summary>The refused take-off of <paramref name="f"/> from this task, if the backend turned one down (null otherwise).</summary>
    public OutboxReply? RefusedDetach(TaskItem it, ChatFile f) =>
        TaskFileKey(it) is { } key
            ? PendingFileItems(key).LastOrDefault(i => i.Action == TaskFiles.Detach && i.Refused
                && string.Equals(i.FileId, f.Id, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>Files on their way to the task (being prepared, queued, or failed), oldest first.</summary>
    public IReadOnlyList<OutboxReply> TaskUploads(TaskItem it) =>
        TaskFileKey(it) is { } key ? [.. PendingFileItems(key).Where(i => i.Action != TaskFiles.Detach)] : [];

    /// <summary>The paperclip count on a card: the files on it and on their way.</summary>
    public int TaskFileCount(TaskItem it) => TaskFilesShown(it) ? TaskFilesOf(it).Count + TaskUploads(it).Count : 0;

    /// <summary>
    /// Files picked, dropped or pasted onto a task: each checked (no video or audio, the plan's size, 20 a task), then
    /// queued for the service, which keeps them on this PC and puts them on the task. True when any are on their way.
    /// </summary>
    /// <remarks>
    /// v1.8: under an "Ask each time" rule a team task's files wait for the ask sheet first (<see cref="DriveAsking"/> is
    /// then set and false is returned; the view shows the sheet); the choice comes back here as <paramref name="storeChoice"/>.
    /// </remarks>
    public bool AttachToTask(TaskItem it, IEnumerable<string> paths, string? storeChoice = null)
    {
        if (TaskFileKey(it) is not { } key || !TaskFilesShown(it))
        {
            return false;
        }
        if (!FilesOn)
        {
            ShowSnack(Status?.FilesVersion is null ? "Zinwe isn’t running, so this can’t be added yet. Try again in a moment." : ChatFiles.SharingOffText,
                [("OK", CloseSnack)]);
            return false;
        }
        var (ok, words) = CheckTaskFiles(paths, TaskFilesOf(it).Count + TaskUploads(it).Count);
        if (words.Count > 0)
        {
            ShowSnack(string.Join(" ", words), [("OK", CloseSnack)]);
        }
        if (ok.Count == 0)
        {
            return false;
        }
        if (storeChoice is null && AskForTask(key, it, ok))
        {
            return false; // the ask sheet first; nothing is queued yet
        }
        var choice = DriveAware && storeChoice is OutboxReply.StoreDrive or OutboxReply.StorePc ? storeChoice : null;
        var items = ok.Select((p, i) => new OutboxReply("copy:" + Guid.NewGuid().ToString("N"), "", DateTimeOffset.UtcNow.AddTicks(i),
            OutboxReply.ChatFileKind, ChatKey: key, FilePath: p.Path, FileName: Path.GetFileName(p.Path), FileSize: p.Size,
            Mime: ChatFiles.MimeOf(p.Path), StoreChoice: choice)).ToList();
        _copying.AddRange(items);
        Raise();
        LastFileQueued = QueueFilesAsync(key, items, []);
        return true;
    }

    /// <summary>
    /// The task rules over picked paths: readable, not empty, within the plan, no video or audio (L38), and room left of
    /// the 20 (<paramref name="held"/> already on it or on their way). The ones that may go, and each refusal said once.
    /// </summary>
    internal (IReadOnlyList<(string Path, long Size)> Ok, IReadOnlyList<string> Words) CheckTaskFiles(IEnumerable<string> paths, int held)
    {
        var ok = new List<(string, long)>();
        var words = new List<string>();
        void Say(string w)
        {
            if (!words.Contains(w))
            {
                words.Add(w);
            }
        }
        foreach (var path in paths)
        {
            long size;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    Say("That file couldn’t be opened. Try another one.");
                    continue;
                }
                size = info.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Say("That file couldn’t be opened. Try another one.");
                continue;
            }
            if (!TaskFiles.Allowed(path))
            {
                Say(TaskFiles.NotAllowedText);
            }
            else if (size <= 0)
            {
                Say(ChatFiles.EmptyText);
            }
            else if (size > FileMaxBytes)
            {
                Say(ChatFiles.TooBigText(FileMaxBytes));
            }
            else if (TaskFiles.Room(held, ok.Count) <= 0)
            {
                Say(TaskFiles.TooManyText);
            }
            else
            {
                ok.Add((Path.GetFullPath(path), size));
            }
        }
        return (ok, words);
    }

    /// <summary>✕ on one of the member's own files on a task: it leaves the task (and stops being shared) once the service says so.</summary>
    public void RemoveTaskFile(TaskItem it, ChatFile f)
    {
        if (TaskFileKey(it) is not { } key || f.Mine != true || Status?.FilesVersion is null)
        {
            return;
        }
        if (_outbox.AppendChatFiles([new OutboxReply("", "", DateTimeOffset.UtcNow, OutboxReply.ChatFileKind, ChatKey: key, Action: TaskFiles.Detach,
            FileId: f.Id, FileName: f.Name)]) is null)
        {
            ShowSnack(ChatFiles.FailedText, [("OK", CloseSnack)]);
            return;
        }
        ShowSnack("Removed: " + f.Name, [("OK", CloseSnack)]);
        Raise();
    }

    /// <summary>
    /// Open on a task file: the member's own opens from where it is kept on this PC; someone else's is downloaded (from
    /// their PC, through the relay) into Save files to, then opened (a photo in the viewer).
    /// </summary>
    public void OpenTaskFile(ChatFile f, string? senderFirst)
    {
        if (f.Mine == true && OwnLocalPath(f) is { } local)
        {
            try
            {
                Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                ShowSnack("Windows couldn’t open that file.", [("OK", CloseSnack)]);
            }
            return;
        }
        OpenMedia(f, senderFirst, f.Mine == true);
    }

    /// <summary>Where one of the member's own shared files is kept on this PC (the service's list), when it is still there.</summary>
    private string? OwnLocalPath(ChatFile f)
    {
        var path = SharedFiles.FirstOrDefault(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase))?.LocalPath;
        try
        {
            return path is not null && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // ---- The add-task sheet's files (WinAddTodo addTaskFiles) ---------------------------------------------------------------

    /// <summary>The sheet offers Files (optional): the task API, files on, and own tasks shared with the server.</summary>
    public bool SheetFilesOn => FilesOn && PrivateTasks;

    /// <summary>Files picked, dropped or pasted into the add-task sheet: checked like any task file, kept in the form until saved.</summary>
    public bool AddSheetFiles(IEnumerable<string> paths)
    {
        if (!SheetFilesOn)
        {
            return false;
        }
        var held = Form.EditId is { } id && Item(id) is { } it ? TaskFilesOf(it).Count + TaskUploads(it).Count : 0;
        // v1.8: Drive files picked on the sheet count toward the 20 too.
        var (ok, words) = CheckTaskFiles(paths.Where(p => !Form.FileList.Contains(p, StringComparer.OrdinalIgnoreCase)),
            held + Form.FileList.Count + Form.DriveList.Count);
        if (words.Count > 0)
        {
            ShowSnack(string.Join(" ", words), [("OK", CloseSnack)]);
        }
        if (ok.Count == 0)
        {
            return false;
        }
        SetForm(Form with { Files = [.. Form.FileList, .. ok.Select(p => p.Path)] });
        return true;
    }

    public void RemoveSheetFile(string path)
    {
        SetForm(Form with { Files = [.. Form.FileList.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))] });
        ForgetPasted(path); // a pasted picture taken off the sheet isn't kept
    }

    /// <summary>After the sheet saved own task <paramref name="t"/>: its files go to the service (they wait for its server id).</summary>
    private void QueueSheetFiles(MemberTask t, IReadOnlyList<string> files, IReadOnlyList<DriveSearchResult>? drive = null)
    {
        if (t.ClientId is not { Length: > 0 } cid || !SheetFilesOn)
        {
            return;
        }
        var key = TaskFiles.TodoKey(cid);
        QueueSheetDrive(key, drive ?? []); // v1.8: Drive files picked on the sheet (no copy: they are in Drive)
        if (files.Count == 0)
        {
            return;
        }
        var items = files.Select((p, i) =>
        {
            long size;
            try
            {
                size = new FileInfo(p).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                size = 0;
            }
            return new OutboxReply("copy:" + Guid.NewGuid().ToString("N"), "", DateTimeOffset.UtcNow.AddTicks(i), OutboxReply.ChatFileKind,
                ChatKey: key, FilePath: p, FileName: Path.GetFileName(p), FileSize: size, Mime: ChatFiles.MimeOf(p));
        }).Where(i => i.FileSize > 0).ToList();
        if (items.Count == 0)
        {
            return;
        }
        _copying.AddRange(items);
        LastFileQueued = QueueFilesAsync(key, items, []);
    }
}
