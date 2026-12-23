using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Tasks;

namespace Zinwe.Agent.Tray;

/// <summary>The ask sheet is open for files picked for <paramref name="Key"/> ("Ask each time"), with their caption.</summary>
public sealed record DriveAsk(string Key, string? Caption, int Count);

/// <summary>
/// The Drive list is open: for a chat key, a task's file key, or <see cref="TrayModel.SheetTarget"/> (the add-task sheet);
/// with what was typed and the chip picked ("" = All).
/// </summary>
public sealed record DrivePicking(string Target, bool ForTask, string Query = "", string Kind = "");

/// <summary>A file card's Drive line: the words, the second line, and whether it reads as a warning.</summary>
public sealed record DriveCardLine(string Title, string? Sub = null, bool Warn = false, string? Upload = null);

/// <summary>
/// v1.8 · FILE-02 / CHAT-05 / FILE-05 / FILE-04 (WN2-WN5; boards WinChat, WinTasks, WinTaskDetail, WinAddTodo, v1819
/// changes-win-shared). The tray reads the company's Drive rules from the service's files answer (cached there by version,
/// read again on drive.changed): the ask sheet shows only when a rule says "Ask each time" (never for a voice note); the
/// attach menu gets "From Drive" and the composer <c>/drive</c>; a Drive file used again goes as <c>file_ref</c> (an outbox
/// item with no path); the cards say where a file is ("On Drive · opens anywhere", "Uploading to Drive 42%", …).
/// A service or backend without Drive shows none of it: v1.7 exactly.
/// </summary>
public sealed partial class TrayModel
{
    /// <summary>The Drive list's target for the add-task sheet's files.</summary>
    public const string SheetTarget = "sheet";

    /// <summary>The company's Drive rules (null = a 1.7 backend or service, or files off).</summary>
    public DriveRules? DriveRules => FilesOn ? _files?.Info?.Drive : null;

    /// <summary>This backend has Drive storage (connected or not): the Drive words and menu show.</summary>
    public bool DriveAware => DriveRules is not null;

    /// <summary>The company's Drive is connected: "From Drive" can be used.</summary>
    public bool DriveConnected => DriveRules is { Connected: true };

    /// <summary>The ask sheet's files, while it is open.</summary>
    public DriveAsk? DriveAsking { get; private set; }

    /// <summary>The Drive list, while it is open.</summary>
    public DrivePicking? DrivePicker { get; private set; }

    /// <summary>The Drive target kind of a thread or task key: group, direct, admin, task, new_task; null when unknown.</summary>
    public string? DriveTargetKind(string? key)
    {
        if (key == OutboxReply.AdminKey)
        {
            return DriveRules.AdminTarget;
        }
        if (TaskFiles.Parse(key) is { } t)
        {
            return t.TaskId is not null ? DriveRules.TaskTarget : DriveRules.NewTaskTarget;
        }
        return ChatKeys.Parse(key) switch
        {
            ("direct", _) => DriveRules.DirectTarget,
            ("conv", var id) => Conversations.FirstOrDefault(c => c.Id == id) is { } c
                ? (c.IsGroup ? DriveRules.GroupTarget : DriveRules.DirectTarget)
                : null,
            _ => null,
        };
    }

    /// <summary>A private (direct) chat: files from this PC stay on this PC (the attach menu says so).</summary>
    public bool IsPrivateChat(string? key) => DriveTargetKind(key) == DriveRules.DirectTarget;

    /// <summary>What the server will say for one file sent to <paramref name="key"/>: pc, drive or ask (pc without Drive).</summary>
    public string DriveDecision(string? key, string kind, long size, bool voiceNote = false) =>
        DriveRules is { } r ? r.Decide(kind, size, DriveTargetKind(key), voiceNote: voiceNote) : DriveRules.Pc;

    /// <summary>Some of these files need the member's choice ("Ask each time"): the ask sheet shows first.</summary>
    internal bool NeedsAsk(string key, IReadOnlyList<AttachDraft> drafts) =>
        DriveRules is not null && drafts.Any(d => DriveDecision(key, d.Kind, d.Size) == DriveRules.Ask);

    /// <summary>Opens the ask sheet for the files in <paramref name="key"/>'s send tray (SendFiles does, when a rule asks).</summary>
    private void AskWhere(string key, string? caption, int count)
    {
        DriveAsking = new DriveAsk(key, caption, count);
        Raise();
    }

    /// <summary>"Send to Google Drive" (drive) or "Keep on this PC" (pc), then "Send N files": they go with that choice.</summary>
    public bool ChooseStore(string choice)
    {
        if (DriveAsking is not { } ask || choice is not (OutboxReply.StoreDrive or OutboxReply.StorePc))
        {
            return false;
        }
        DriveAsking = null;
        var sent = SendFiles(ask.Key, ask.Caption, choice);
        Raise();
        return sent;
    }

    /// <summary>Cancel on the ask sheet: nothing is sent; the files stay in the send tray.</summary>
    public void CancelDriveAsk()
    {
        DriveAsking = null;
        Raise();
    }

    // ---- From Drive (the picker) ----------------------------------------------------------------------------------

    /// <summary>
    /// Opens the Drive list for <paramref name="target"/> (a chat key, a task's file key, or <see cref="SheetTarget"/>), with
    /// <paramref name="query"/> typed (from <c>/drive invoice</c>). False when Drive isn't connected.
    /// </summary>
    public bool OpenDrivePicker(string target, bool forTask, string query = "")
    {
        if (!DriveConnected)
        {
            return false;
        }
        DrivePicker = new DrivePicking(target, forTask, (query ?? "").Trim());
        Raise();
        LastDriveSearch = RefreshFilesAsync(new FileAsk(FileAsk.Search, "", Name: DrivePicker.Query, Folder: ""));
        return true;
    }

    /// <summary>The last search asked of the service (tests wait on it).</summary>
    internal Task? LastDriveSearch { get; private set; }

    /// <summary>The member typed or picked a chip: the service searches again.</summary>
    public void SearchDrive(string query, string kind)
    {
        if (DrivePicker is not { } p)
        {
            return;
        }
        kind = p.ForTask && kind == ChatFile.VideoKind ? "" : kind;
        DrivePicker = p with { Query = (query ?? "").Trim(), Kind = kind ?? "" };
        Raise();
        LastDriveSearch = RefreshFilesAsync(new FileAsk(FileAsk.Search, "", Name: DrivePicker.Query, Folder: DrivePicker.Kind));
    }

    public void CloseDrivePicker()
    {
        DrivePicker = null;
        Raise();
    }

    /// <summary>The search answer for what the list shows now (null while it runs); never videos on a task.</summary>
    public IReadOnlyList<DriveSearchResult>? DriveRows
    {
        get
        {
            if (DrivePicker is not { } p || _files?.Search is not { } s || s.Query != p.Query || s.Kind != p.Kind || s.Results is not { } rows)
            {
                return null;
            }
            return p.ForTask ? [.. rows.Where(r => !r.File.IsVideo && r.File.Kind != ChatFile.AudioKind)] : rows;
        }
    }

    /// <summary>The list's words when it has no rows: "No Drive files yet", "No file named “q”", "No files of this kind".</summary>
    public (string Title, string? Sub)? DriveEmpty => DrivePicker is { } p && DriveRows is { Count: 0 }
        ? p.Query.Length > 0 ? (DriveFiles.PickerNoMatch(p.Query), null)
            : p.Kind.Length > 0 ? (DriveFiles.PickerNoKind, null)
            : (DriveFiles.PickerEmpty, DriveFiles.PickerEmptySub)
        : null;

    /// <summary>"Place · when" of a row: "Design · 9 Dec".</summary>
    public string DriveRowMeta(DriveSearchResult r)
    {
        var place = string.IsNullOrWhiteSpace(r.PlaceName) ? r.PlaceKind switch
        {
            DriveRules.AdminTarget => "Chat with " + OwnerFirst,
            DriveRules.TaskTarget => "A task",
            _ => "A chat",
        } : r.PlaceName!.Trim();
        var when = r.SharedAt is { } at ? at.ToLocalTime().ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture) : null;
        return ChatFiles.FormatSize(r.File.Size) + " · " + place + (when is null ? "" : " · " + when);
    }

    /// <summary>
    /// "Add" on a row: a chat gets the Drive file as a new line (<c>file_ref</c>), a task gets it attached, the add sheet
    /// keeps it until saved. The list closes. False when it can't go there now.
    /// </summary>
    public bool PickDrive(DriveSearchResult row)
    {
        if (DrivePicker is not { } p || !DriveConnected || !ChatFiles.IsValidId(row.File.Id) || (p.ForTask && row.File.IsVideo))
        {
            return false;
        }
        DrivePicker = null;
        if (p.Target == SheetTarget)
        {
            if (!Form.DriveList.Any(d => string.Equals(d.File.Id, row.File.Id, StringComparison.OrdinalIgnoreCase)))
            {
                SetForm(Form with { DriveRefs = [.. Form.DriveList, row] });
            }
            Raise();
            return true;
        }
        var item = DriveRefItem(p.Target, row.File, DateTimeOffset.UtcNow);
        if (_outbox.AppendChatFiles([item]) is null)
        {
            ShowSnack(ChatFiles.FailedText, [("OK", CloseSnack)]);
            return false;
        }
        Raise();
        return true;
    }

    public void RemoveSheetDrive(string fileId)
    {
        SetForm(Form with { DriveRefs = [.. Form.DriveList.Where(d => !string.Equals(d.File.Id, fileId, StringComparison.OrdinalIgnoreCase))] });
    }

    /// <summary>An outbox item for a Drive file used again: no path, the file's id as <see cref="OutboxReply.FileRef"/>.</summary>
    private static OutboxReply DriveRefItem(string key, ChatFile f, DateTimeOffset at) =>
        new("", "", at, OutboxReply.ChatFileKind, ChatKey: key, FileName: f.Name, FileSize: f.Size, Mime: f.Mime, FileRef: f.Id.ToLowerInvariant());

    /// <summary>After the add sheet saved own task <paramref name="key"/>: its Drive files go too (they wait for its server id).</summary>
    private void QueueSheetDrive(string key, IReadOnlyList<DriveSearchResult> refs)
    {
        if (refs.Count == 0 || !DriveAware)
        {
            return;
        }
        var now = DateTimeOffset.UtcNow;
        _outbox.AppendChatFiles([.. refs.Select((r, i) => DriveRefItem(key, r.File, now.AddTicks(i)))]);
    }

    // ---- Uploads and cards ----------------------------------------------------------------------------------------

    /// <summary>The service's upload of one of the member's own files to Drive, while it has one.</summary>
    public DriveUploadState? DriveUploadOf(string fileId) =>
        _files?.Uploads?.FirstOrDefault(u => string.Equals(u.Id, fileId, StringComparison.OrdinalIgnoreCase));

    public void CancelDriveUpload(string fileId) => _ = RefreshFilesAsync(new FileAsk(FileAsk.DriveCancel, fileId));

    public void RetryDriveUpload(string fileId) => _ = RefreshFilesAsync(new FileAsk(FileAsk.DriveRetry, fileId));

    public void KeepOnPc(string fileId) => _ = RefreshFilesAsync(new FileAsk(FileAsk.DriveKeep, fileId));

    /// <summary>
    /// The Drive line of a file card (§3.7.4), or null when there is nothing to say beyond v1.7's card (no Drive here).
    /// <paramref name="key"/> = the thread it is in (a direct chat's own files say why they stay on the PC).
    /// </summary>
    public DriveCardLine? DriveLine(ChatFile f, bool mine, string? senderFirst, string? key)
    {
        if (mine && DriveUploadOf(f.Id) is { } up)
        {
            return up.State switch
            {
                DriveUploadState.Uploading => new DriveCardLine(DriveFiles.UploadingText(up.Percent), DriveFiles.UploadingSub(up.Sent, up.Total),
                    Upload: up.State),
                DriveUploadState.Waiting => new DriveCardLine(DriveFiles.WaitingText, DriveFiles.WaitingSub, Upload: up.State),
                DriveUploadState.Failed => new DriveCardLine(DriveFiles.UploadFailedText, null, true, up.State),
                _ => new DriveCardLine(DriveFiles.CancelledText, null, true, up.State),
            };
        }
        if (!DriveAware && f.Store is null)
        {
            return null; // v1.7: nothing new on the card
        }
        if (string.Equals(f.State, ChatFile.StateStopped, StringComparison.OrdinalIgnoreCase) && f.StoppedBy == "owner")
        {
            return new DriveCardLine(DriveFiles.StoppedByText(Status?.OwnerName), null, true);
        }
        if (f.DriveState == ChatFile.DriveMissing)
        {
            return new DriveCardLine(DriveFiles.NotOnDriveText, null, true);
        }
        if (f.OnDrive && f.DriveState == ChatFile.DriveOff)
        {
            return new DriveCardLine(DriveFiles.DriveNotConnectedText, DriveFiles.DriveOffCardSub(Status?.CompanyName, Status?.OwnerName), true);
        }
        if (f.OpensAnywhereNow)
        {
            return new DriveCardLine(DriveFiles.OnDriveText);
        }
        if (!mine)
        {
            return new DriveCardLine(DriveFiles.OpensWhileOn(f.FirstName(senderFirst)));
        }
        // One of the member's own files kept on this PC: why.
        var sub = IsPrivateChat(key) ? DriveFiles.PrivateChatSub
            : f.DriveState == ChatFile.DriveFailed ? null
            : DriveRules is { Connected: true } r && r.Rules?.FirstOrDefault(x => x.Then == DriveRules.Pc
                && (x.Kinds.Count == 0 || x.Kinds.Contains(f.Kind)) && (x.OverMb is not { } o || f.Size > o * DriveRules.Mb)) is { } rule
                ? DriveFiles.RuleSub(Status?.OwnerName, rule)
                : null;
        return new DriveCardLine(ChatFiles.OwnFileText, sub);
    }

    /// <summary>A task file row's second line with Drive: "245 KB · Opens anywhere" or "… · Opens while Karan’s PC is on".</summary>
    public string? DriveTaskMeta(ChatFile f) =>
        DriveAware || f.Store is not null ? DriveFiles.TaskRowMeta(f, null) : null;
}
