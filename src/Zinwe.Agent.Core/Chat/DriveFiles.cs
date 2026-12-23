using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zinwe.Agent.Core.Chat;

// v1.8 · Google Drive storage for shared files (v18 §3.5-§3.9). The company connects its own Google Drive; the rules on
// `GET {P}` (the "drive" block) say which new files go there. The service still does every call: it registers a file with
// its target (and the member's choice when the rule is "Ask each time"), PUTs the bytes straight to Google through the
// resumable session URL the server opened (one upload at a time, DriveUploads), and tells the server done / failed. A file
// that is on Drive opens on any device; the tray only reads the rules to know when to show the ask sheet and the words.
// A backend without the "drive" block (1.7) is the v1.7 behaviour exactly: no target, no Drive, nothing else changes.

/// <summary>One row of the owner's rules: files of these <paramref name="Kinds"/> (empty = any) over <paramref name="OverMb"/> MB (null = any size) go to <paramref name="Then"/>.</summary>
public sealed record DriveRule(IReadOnlyList<string> Kinds, long? OverMb, string Then);

/// <summary>
/// The "drive" block of <c>GET devices/chat/files/</c>: <c>{connected, mode, version, rules, never_drive, can_hold}</c>.
/// <see cref="Version"/> moves on every change of the rules (the tray and the service keep the rules by it).
/// </summary>
public sealed record DriveRules(
    bool Connected = false,
    string Mode = DriveRules.Pc,
    long Version = 0,
    IReadOnlyList<DriveRule>? Rules = null,
    IReadOnlyList<string>? NeverDrive = null,
    bool CanHold = true)
{
    public const string Pc = "pc";
    public const string Drive = "drive";
    public const string Ask = "ask";

    /// <summary>The target kinds the server sends files of to the PC whatever the rules say (DR7).</summary>
    public const string DirectTarget = "direct";
    public const string GroupTarget = "group";
    public const string AdminTarget = "admin";
    public const string TaskTarget = "task";
    public const string NewTaskTarget = "new_task";

    public const long Mb = 1_048_576;

    /// <summary>
    /// What the server's <c>decide()</c> will say for one file from this PC (v18 §3.5): "pc", "drive" or "ask". Not
    /// connected → pc; a direct chat or a private (personal) task → pc; else the first rule that matches (kinds empty = any
    /// kind; over_mb null = any size, else size &gt; over_mb MB), or the mode. A voice note never asks (ask → drive).
    /// The tray uses it only to decide whether to show the ask sheet; the server decides for real.
    /// </summary>
    public string Decide(string kind, long size, string? targetKind, bool privateTask = false, bool voiceNote = false)
    {
        string store;
        if (!Connected || string.Equals(targetKind, DirectTarget, StringComparison.Ordinal) || privateTask
            || string.Equals(targetKind, NewTaskTarget, StringComparison.Ordinal))
        {
            store = Pc;
        }
        else
        {
            var row = (Rules ?? []).FirstOrDefault(r => (r.Kinds.Count == 0 || r.Kinds.Contains(kind, StringComparer.Ordinal))
                && (r.OverMb is not { } over || size > over * Mb));
            store = row?.Then ?? Mode;
        }
        return voiceNote && store == Ask ? Drive : store;
    }

    /// <summary>The block as the server sent it; null when it is missing (a 1.7 backend) or not an object.</summary>
    public static DriveRules? FromJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var rules = new List<DriveRule>();
        if (e.TryGetProperty("rules", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in list.EnumerateArray().Take(50))
            {
                if (r.ValueKind != JsonValueKind.Object || Store(Text(r, "then")) is not { } then)
                {
                    continue; // a damaged row is skipped, never trusted
                }
                var kinds = r.TryGetProperty("kinds", out var k) && k.ValueKind == JsonValueKind.Array
                    ? k.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.ToLowerInvariant()).Distinct().ToList()
                    : [];
                long? over = r.TryGetProperty("over_mb", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var n) && n > 0 ? n : null;
                rules.Add(new DriveRule(kinds, over, then));
            }
        }
        var never = e.TryGetProperty("never_drive", out var nd) && nd.ValueKind == JsonValueKind.Array
            ? nd.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [DirectTarget, "private_task"];
        return new DriveRules(
            e.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.True,
            Store(Text(e, "mode")) ?? Pc,
            e.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ver) ? ver : 0,
            rules,
            never,
            !e.TryGetProperty("can_hold", out var h) || h.ValueKind != JsonValueKind.False);
    }

    private static string? Store(string? value) => value is Pc or Drive or Ask ? value : null;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// The <c>upload</c> block of a registration (or a new session): Google's resumable session URL, when it runs out, and
/// the chunk size (a multiple of 256 KiB). The URL is a bearer secret: never logged, kept DPAPI-protected on disk.
/// </summary>
public sealed record DriveSession(Uri SessionUrl, DateTimeOffset ExpiresAt, long ChunkBytes)
{
    public const long ChunkUnit = 256 * 1024;
    public const long DefaultChunkBytes = 8 * 1024 * 1024;

    /// <summary>Asked again five minutes before it runs out.</summary>
    public bool FreshAt(DateTimeOffset now) => ExpiresAt - now > TimeSpan.FromMinutes(5);

    /// <summary>The URL as text, for the state file only (it is protected there).</summary>
    public override string ToString() => "DriveSession(" + ExpiresAt.ToString("O", CultureInfo.InvariantCulture) + ")";

    /// <summary><c>{session_url, expires_at, chunk_bytes}</c>; null unless the URL is one we may PUT to.</summary>
    public static DriveSession? FromJson(JsonElement e, DateTimeOffset now)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("session_url", out var u) || u.ValueKind != JsonValueKind.String
            || SessionUri(u.GetString()) is not { } url)
        {
            return null;
        }
        var at = e.TryGetProperty("expires_at", out var x) && x.ValueKind == JsonValueKind.String && x.TryGetDateTimeOffset(out var t)
            ? t
            : now.AddDays(6);
        var chunk = e.TryGetProperty("chunk_bytes", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var n) ? n : DefaultChunkBytes;
        return new DriveSession(url, at, NormalChunk(chunk));
    }

    /// <summary>A chunk size we use: a multiple of 256 KiB from 256 KiB to 64 MiB (the default 8 MiB for anything else).</summary>
    public static long NormalChunk(long chunk) =>
        chunk is >= ChunkUnit and <= 64 * 1024 * 1024 && chunk % ChunkUnit == 0 ? chunk : DefaultChunkBytes;

    /// <summary>The only host a session URL may name (the backend opens sessions on <c>https://www.googleapis.com/upload/drive/v3/files</c>).</summary>
    public const string UploadHost = "www.googleapis.com";

    /// <summary>
    /// Tests only: a loopback http session URL (a local fake of Google) is taken too. Never set by the service, so a
    /// release build PUTs a member's file to Google's upload path and nowhere else (a port any local process could
    /// listen on is refused).
    /// </summary>
    internal static bool AllowLoopbackForTests { get; set; }

    /// <summary>
    /// A session URL we PUT a member's file to: <c>https://www.googleapis.com/upload/drive/…</c> on the default port, and
    /// nothing else (no other googleapis host such as a storage bucket, no other path). Anything else is refused, so a bad
    /// answer can't send a file somewhere else.
    /// </summary>
    public static Uri? SessionUri(string? url) => SessionUri(url, AllowLoopbackForTests);

    /// <summary><see cref="SessionUri(string?)"/> with the loopback switch given (tests check both ways).</summary>
    internal static Uri? SessionUri(string? url, bool allowLoopback)
    {
        if (url is not { Length: > 0 and < 4096 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0)
        {
            return null;
        }
        if (uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.Host.Equals(UploadHost, StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/upload/drive/", StringComparison.Ordinal))
        {
            return uri;
        }
        return allowLoopback && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback ? uri : null;
    }
}

/// <summary>
/// One answer row of <c>GET {P}search/</c>: the Drive file, where it was shared (<c>place: {kind, id|member_id,
/// name|title}</c>) and when. <see cref="PlaceKind"/> is group, direct, admin or task.
/// </summary>
public sealed record DriveSearchResult(ChatFile File, string PlaceKind = "", long? PlaceId = null, string? PlaceName = null,
    DateTimeOffset? SharedAt = null);

/// <summary>Where one of the member's Drive uploads is (the card's "Uploading to Drive 42%", "Waiting…", "didn't finish").</summary>
/// <param name="State"><see cref="Waiting"/>, <see cref="Uploading"/>, <see cref="Failed"/> or <see cref="Cancelled"/>.</param>
public sealed record DriveUploadState(string Id, string State, long Sent = 0, long Total = 0, string? Error = null)
{
    public const string Waiting = "waiting";
    public const string Uploading = "uploading";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    [JsonIgnore]
    public int Percent => Total > 0 ? (int)Math.Clamp(Sent * 100 / Total, 0, 100) : 0;
}

/// <summary>The v1.8 rules and words for Drive files, shared by the service and the tray (boards WinChat/WinTasks, v18 §3.7.4).</summary>
public static class DriveFiles
{
    /// <summary><c>/drive</c> or <c>/drive invoice</c> in the composer opens the Drive list (with that search).</summary>
    public static readonly System.Text.RegularExpressions.Regex Command =
        new(@"^/drive(?:\s+(.*))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    /// <summary>The longest search the service sends (longer words are cut here, by the tray and the service alike).</summary>
    public const int MaxQuery = 100;

    /// <summary>The search words as the service sends them: trimmed, at most <see cref="MaxQuery"/> characters.</summary>
    public static string SearchQuery(string? q)
    {
        var t = (q ?? "").Trim();
        return t.Length > MaxQuery ? t[..MaxQuery] : t;
    }

    /// <summary>The search text of a <c>/drive …</c> command ("" for bare /drive), or null when the text isn't one.</summary>
    public static string? CommandQuery(string? text)
    {
        if (text is null)
        {
            return null;
        }
        var m = Command.Match(text.Trim());
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    /// <summary>The picker's chips: All, Documents, Photos, Videos (no Videos on a task).</summary>
    public static IReadOnlyList<(string Kind, string Label)> Chips(bool forTask) => forTask
        ? [("", "All"), (ChatFile.DocumentKind, "Documents"), (ChatFile.ImageKind, "Photos")]
        : [("", "All"), (ChatFile.DocumentKind, "Documents"), (ChatFile.ImageKind, "Photos"), (ChatFile.VideoKind, "Videos")];

    /// <summary>The search answer; null when the body isn't <c>{"results": [...]}</c>. Rows that aren't Drive files we can read are skipped.</summary>
    public static IReadOnlyList<DriveSearchResult>? SearchFromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("results", out var rows)
                || rows.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var list = new List<DriveSearchResult>();
            foreach (var row in rows.EnumerateArray().Take(50))
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("file", out var f) || ChatFiles.FromJson(f) is not { } file
                    || !ChatFiles.IsValidId(file.Id))
                {
                    continue;
                }
                string kind = "", name = "";
                long? id = null;
                if (row.TryGetProperty("place", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    kind = p.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
                    id = Long(p, "id") ?? Long(p, "member_id");
                    name = (p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null)
                        ?? (p.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null) ?? "";
                }
                DateTimeOffset? at = row.TryGetProperty("shared_at", out var s) && s.ValueKind == JsonValueKind.String && s.TryGetDateTimeOffset(out var when)
                    ? when
                    : null;
                list.Add(new DriveSearchResult(file with { Id = file.Id.ToLowerInvariant() }, kind, id, name, at));
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    /// <summary>
    /// G3 / REST merge (v18 §3.10): the file's state from <paramref name="incoming"/> replaces <paramref name="held"/> only
    /// when it is not older (<c>state_at</c> ≥ the held one; a side without state_at never wins over one with it, except
    /// when both have none). Only the state fields move; the rest stays as held.
    /// </summary>
    public static ChatFile Merge(ChatFile held, ChatFile incoming)
    {
        if (!string.Equals(held.Id, incoming.Id, StringComparison.OrdinalIgnoreCase))
        {
            return held;
        }
        if (held.StateAt is { } heldAt && (incoming.StateAt is not { } inAt || inAt < heldAt))
        {
            return held; // an older answer (or one without a time) never undoes a newer state
        }
        return held with
        {
            Store = incoming.Store ?? held.Store,
            DriveState = incoming.DriveState,
            Opens = incoming.Opens ?? held.Opens,
            StateAt = incoming.StateAt ?? held.StateAt,
            StoppedBy = incoming.StoppedBy,
            State = incoming.State ?? held.State,
            Available = incoming.Available ?? held.Available,
            ExpiresAt = incoming.ExpiresAt,
            Expired = incoming.Expired,
        };
    }

    /// <summary>A whole file that came with a newer line answer, kept unless the held one's state is newer (then only the state fields stay as held).</summary>
    public static ChatFile? Newer(ChatFile? held, ChatFile? incoming)
    {
        if (incoming is null || held is null || !string.Equals(held.Id, incoming.Id, StringComparison.OrdinalIgnoreCase))
        {
            return incoming;
        }
        if (held.StateAt is { } heldAt && (incoming.StateAt is not { } inAt || inAt < heldAt))
        {
            return incoming with
            {
                Store = held.Store, DriveState = held.DriveState, Opens = held.Opens, StateAt = held.StateAt, StoppedBy = held.StoppedBy,
                State = held.State, Available = held.Available, ExpiresAt = held.ExpiresAt, Expired = held.Expired,
            };
        }
        return incoming;
    }

    // ---- Words (boards v1819 changes-win-shared, use exactly) --------------------------------------------------------

    public const string FromThisPc = "From this PC";
    public const string FromDrive = "From Drive";
    public const string FromDriveSub = "Files already shared in Zinwe";
    public const string PrivateChatNote = "Files you send from this PC in a private chat stay on this PC. They don’t go to Google Drive.";
    public const string PickerTitle = "From Google Drive";
    public const string PickerSearch = "Search Drive files by name";
    public const string PickerClose = "Close the Drive list";
    public const string PickerEmpty = "No Drive files yet";
    public const string PickerEmptySub = "Files your team sends to Google Drive show here, ready to use again.";
    public const string PickerNoKind = "No files of this kind";
    public const string PickerNoMatchSub = "Try another name, or pick All.";
    public const string SearchFailedText = "Couldn’t search Drive. Check your connection.";
    public const string SearchingText = "Searching…";
    public const string OnDriveBadge = "On Google Drive";
    public const string AddText = "Add";
    public const string NoVideosOnTask = " Videos can’t be added to a task.";
    public const string SendToDrive = "Send to Google Drive";
    public const string SendToDriveSub = "Opens on any device, even when your PC is off.";
    public const string KeepOnPc = "Keep on this PC";
    public const string KeepOnPcSub = "Opens while your PC is on. Kept 30 days.";
    public const string CancelText = "Cancel";
    public const string WaitingText = "Waiting to upload to Drive";
    public const string WaitingSub = "Files upload one at a time.";
    public const string UploadFailedText = "The upload to Drive didn’t finish.";
    public const string TryAgainText = "Try again";
    public const string CancelledText = "Upload cancelled. This file wasn’t sent.";
    public const string OnDriveText = "On Drive · opens anywhere";
    public const string OpensAnywhereText = "Opens anywhere";
    public const string NotOnDriveText = "This file isn’t in Google Drive any more.";
    public const string DriveNotConnectedText = "Drive isn’t connected";
    public const string PrivateChatSub = "Files first sent in a private chat stay on the PC.";
    public const string ChoseKeepSub = "You chose to keep it on this PC.";
    public const string StaysOnPc = "stays on this PC";
    public const string AddMoreFiles = "Add more files";
    public const string AddSheetNote = "A new task is private, so files from this PC stay on this PC. They open on your other devices while this PC is on. Files from Drive open anywhere.";

    /// <summary>"No file named “q”".</summary>
    public static string PickerNoMatch(string q) => $"No file named “{q.Trim()}”";

    /// <summary>"Add {name}" (the row's button name).</summary>
    public static string AddName(string name) => "Add " + name;

    /// <summary>The picker's foot line.</summary>
    public static string PickerFoot(string? company, bool forTask) =>
        $"Only files you can already open in Zinwe. Nothing else in {Possessive(company, "your company")} Google Drive is listed." + (forTask ? NoVideosOnTask : "");

    /// <summary>"Kitecrest hasn’t connected Google Drive yet" (the attach menu's From Drive, turned off).</summary>
    public static string DriveOffSub(string? company) => $"{Name(company, "Your company")} hasn’t connected Google Drive yet";

    /// <summary>"Where should these 3 files go?" ("this file" for one).</summary>
    public static string AskTitle(int count) => count == 1 ? "Where should this file go?" : $"Where should these {count} files go?";

    /// <summary>"Ravi’s rule for files is “Ask each time”."</summary>
    public static string AskSub(string? owner) => $"{Possessive(owner, "Your admin’s", bare: true)} rule for files is “Ask each time”.";

    /// <summary>The ask sheet's note.</summary>
    public static string AskNote(string? company) =>
        $"Files sent to Drive are saved in {Possessive(company, "your company")} Google Drive. They stay there after you stop sharing them here.";

    /// <summary>"Send 3 files" / "Send 1 file".</summary>
    public static string AskSend(int count) => count == 1 ? "Send 1 file" : $"Send {count} files";

    /// <summary>"Uploading to Drive 42%".</summary>
    public static string UploadingText(int percent) => $"Uploading to Drive {Math.Clamp(percent, 0, 100)}%";

    /// <summary>"1 MB of 2.4 MB".</summary>
    public static string UploadingSub(long sent, long total) => $"{ChatFiles.FormatSize(sent)} of {ChatFiles.FormatSize(total)}";

    /// <summary>"Uploading to Drive · 1 of 3 done" (a batch).</summary>
    public static string BatchText(int done, int count) => $"Uploading to Drive · {done} of {count} done";

    /// <summary>"Uploading invoice.pdf to Google Drive, 42%" (the bar's name for a screen reader).</summary>
    public static string UploadingName(string name, int percent) => $"Uploading {name} to Google Drive, {Math.Clamp(percent, 0, 100)}%";

    /// <summary>"Cancel the upload of invoice.pdf".</summary>
    public static string CancelName(string name) => $"Cancel the upload of {name}";

    /// <summary>"Opens while Karan’s PC is on".</summary>
    public static string OpensWhileOn(string? first) => $"Opens while {Possessive(first, "the sender’s", bare: true)} PC is on";

    /// <summary>"Stopped by Ravi."</summary>
    public static string StoppedByText(string? owner) => $"Stopped by {Name(owner, "your admin")}.";

    /// <summary>The "Drive isn’t connected" card's second line.</summary>
    public static string DriveOffCardSub(string? company, string? owner) =>
        $"This file is in {Possessive(company, "your company")} Google Drive, which isn’t connected now. {Name(owner, "Your admin")} can connect it again.";

    /// <summary>"Ravi’s rule: videos over 100 MB stay on the PC." (an own file the rules kept on the PC).</summary>
    public static string RuleSub(string? owner, DriveRule? rule)
    {
        var who = Possessive(owner, "Your admin’s", bare: true);
        if (rule is null)
        {
            return $"{who} rule: files stay on the PC.";
        }
        var kinds = rule.Kinds.Count == 0 ? "files" : string.Join(" and ", rule.Kinds.Select(KindWord));
        var over = rule.OverMb is { } mb ? $" over {mb.ToString(CultureInfo.InvariantCulture)} MB" : "";
        return $"{who} rule: {kinds}{over} stay on the PC.";
    }

    private static string KindWord(string kind) => kind switch
    {
        ChatFile.ImageKind => "photos",
        ChatFile.VideoKind => "videos",
        ChatFile.AudioKind => "sound files",
        ChatFile.DocumentKind => "documents",
        _ => "files",
    };

    /// <summary>The words of a task file row: "245 KB · Opens anywhere", "245 KB · Opens while Karan’s PC is on".</summary>
    public static string TaskRowMeta(ChatFile file, string? first) =>
        ChatFiles.FormatSize(file.Size) + " · " + (file.OpensAnywhereNow ? OpensAnywhereText : OpensWhileOn(file.FirstName(first)));

    /// <summary>
    /// The task panel's note (board WinTaskDetail: shown only while Drive is connected; a team task, or a private one).
    /// </summary>
    public static string TaskPanelNote(string? company, bool privateTask) => privateTask
        ? "This task is private, so files from this PC stay on this PC. They open while it is on. Files from Drive open anywhere."
        : $"New files go to {Possessive(company, "your company")} Google Drive and open anywhere. Older files open while their PC is on.";

    private static string Name(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();

    /// <summary>"Kitecrest’s" / "Ravi’s"; <paramref name="bare"/> = the fallback already reads as a possessive.</summary>
    private static string Possessive(string? name, string fallback, bool bare = false) =>
        string.IsNullOrWhiteSpace(name) ? (bare ? fallback : fallback + "’s") : name.Trim() + "’s";
}
