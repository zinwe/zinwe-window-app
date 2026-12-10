using System.Globalization;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray;

/// <summary>v1.7 · Make task: the chat line a task is made from (<c>chat_line</c> / <c>admin_line</c>), as the sheet shows it.</summary>
/// <param name="Line">"From Design · Emily, 11:02 AM" / "From your chat with Ananya · 1:20 PM".</param>
/// <param name="Text">The line's words (quoted in the sheet).</param>
public sealed record MakeTaskSource(string Kind, long Id, string Line, string Text)
{
    public const string ChatLine = "chat_line";
    public const string AdminLine = "admin_line";
}

/// <summary>v1.7 · TASK-04: the add-task sheet's words (WinAddTodo board), worked out in one place.</summary>
/// <param name="Privacy">The lock line beside "For Me" ("" = none: an older backend).</param>
/// <param name="Foot">The line under the button.</param>
public sealed record AddSheetWords(string Title, string Hint, string Cta, string Privacy, string Foot);

public sealed partial class TrayModel
{
    /// <summary>
    /// v1.7 · TASK-04: this backend has the one task API, so own tasks are private and carry priority, a time and
    /// details (the service says so; false on an older backend, and until the service has asked).
    /// </summary>
    public bool PrivateTasks => TodoSharingOn && _todos?.TasksApi == TaskBackend.On;

    /// <summary>Make task is offered on chat lines (not in the sample board).</summary>
    public bool CanMakeTask => !Tasks.IsSample;

    /// <summary>
    /// The sheet's words. New: "New task" (or "Make a task" from a chat line), "Add task". Edit: "Edit your task", "Save
    /// changes". On 1.7 the lock line says who can see it: a new task is private; one moved from a 1.6 to-do stays
    /// readable by the admin, and says so. An older backend keeps the 1.6 lines.
    /// </summary>
    public static AddSheetWords SheetWords(MemberTask? editing, bool fromChat, bool privateTasks, bool sharingOn, string owner, string ownerStart)
    {
        var title = editing is not null ? "Edit your task" : fromChat ? "Make a task" : "New task";
        var cta = editing is null ? "Add task" : "Save changes";
        if (!privateTasks)
        {
            return new AddSheetWords(title, TaskBoard.FormHint(editing, sharingOn), cta, "", $"{ownerStart} can see it, but doesn't need to do anything.");
        }
        if (editing?.VisibilityUnknown == true)
        {
            // The server hasn't said yet who can see it (a 1.6 to-do before its first full sync): no promise either way.
            return new AddSheetWords(title, "", cta, "", "");
        }
        return editing?.OwnerCanRead == true
            ? new AddSheetWords(title, "", cta, $"{ownerStart} can see this one", $"It was added before private tasks, so {owner} can still see it.")
            : new AddSheetWords(title, "", cta, "Private. Only you see it.", $"{ownerStart} can’t see your private tasks.");
    }

    public AddSheetWords FormWords => SheetWords(TaskList.FirstOrDefault(t => t.Id == Form.EditId), Form.Source is not null, PrivateTasks,
        TodoSharingOn, OwnerFirst, OwnerFirstStart);

    /// <summary>A task's title from a chat line: its first line, at most 200 characters.</summary>
    public static string TitleFrom(string text)
    {
        var first = (text ?? "").Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.Length <= 200 ? first : first[..200].TrimEnd();
    }

    /// <summary>"Make task" on a chat line: the add sheet, filled from the line, with where it came from.</summary>
    public void OpenMakeTask(MakeTaskSource source)
    {
        Form = new NewTaskForm(TitleFrom(source.Text), "today", Source: source);
        Snack = null;
        Sheet = Sheet.NewTask;
        Raise();
    }

    /// <summary>Make task from a team chat line: "From Design · Emily, 11:02 AM", or "From your chat with Karan · …".</summary>
    public void MakeTaskFromTeam(TeamLine line, string text)
    {
        var msg = line.Message;
        var conv = ChatKeys.Parse(ChatOpen) is ("conv", var id) ? Conversations.FirstOrDefault(c => c.Id == id) : null;
        var when = TaskBoard.TimeLabel(msg.At);
        var where = conv is { IsGroup: true } ? $"From {conv.Name} · {(line.Mine ? "you" : line.Who)}, {when}"
            : $"From your chat with {First(conv?.Name ?? line.Who)} · {when}";
        OpenMakeTask(new MakeTaskSource(MakeTaskSource.ChatLine, msg.Id, where, text));
    }

    /// <summary>Make task from the admin chat: "From your chat with Ananya · 1:20 PM" (the line's server id is its key).</summary>
    public void MakeTaskFromAdmin(ThreadRow row)
    {
        if (!long.TryParse(row.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return;
        }
        OpenMakeTask(new MakeTaskSource(MakeTaskSource.AdminLine, id, $"From your chat with {OwnerFirst} · {TaskBoard.TimeLabel(row.At)}", row.Text));
    }

    /// <summary>An admin chat line can be made a task: a sent line with words, from the server.</summary>
    public static bool CanMakeTaskOf(ThreadRow row) =>
        row is { Kind: ThreadKind.Text, Pending: false, Failed: false } && row.Text.Trim().Length > 0
        && long.TryParse(row.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
}
