using Microsoft.Extensions.Logging;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Core.Chat;

// v1.8 · BE-05 / FILE-05 (v18 §3.6, §3.9.5, WN1/WN2). The Drive side of the file sync: the register target and the
// member's store choice, the upload queue (one upload at a time, chunked resumable PUT straight to Google, resumed after a
// sleep, a restart or a lost network from where Google says it is), done / failed, move jobs (heartbeat drive_jobs and the
// live file.drive_job), and the Drive search for the picker. Only on a backend with the Drive block; else v1.7 exactly.
public sealed partial class ChatFileSync
{
    /// <summary>An upload that can't go on now waits this long first, doubling up to <see cref="DriveMaxRetry"/>.</summary>
    public static readonly TimeSpan DriveFirstRetry = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DriveMaxRetry = TimeSpan.FromMinutes(5);

    /// <summary>The snapshot's progress moves at most this often while a chunk goes (each chunk end always shows).</summary>
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(500);

    private string? _holder;
    private string? _uploading;
    private long _uploadSent;
    private CancellationTokenSource? _uploadCts;
    private readonly HashSet<string> _cancelledUploads = new(StringComparer.OrdinalIgnoreCase);
    private FileAsk? _searchAsk;
    private DriveSearchReply? _search;

    /// <summary>The Drive uploads this PC owes (<c>drive-uploads.json</c>, session URLs DPAPI-protected).</summary>
    public DriveUploadStore DriveUploads { get; }

    /// <summary>"group" or "direct" for a conversation id (from the team chat list), set by the service. Null = not known.</summary>
    public Func<long, string?>? ConversationKind { get; set; }

    /// <summary>This PC as the server names a holder ("d" + device id): a <c>file.drive_job</c> for another holder is ignored.</summary>
    public void SetDevice(long deviceId) => Volatile.Write(ref _holder, "d" + deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The Drive rules known now (null = a 1.7 backend, or not read yet).</summary>
    public DriveRules? DriveRules
    {
        get
        {
            lock (_lock)
            {
                return _info?.Drive;
            }
        }
    }

    /// <summary>
    /// <c>drive.changed</c>: read the files info again at once when the rules version grew or the connection changed (it
    /// is read every 5 minutes anyway). False when nothing new was said.
    /// </summary>
    public bool OnDriveChanged(bool? connected, long? rulesVersion)
    {
        lock (_lock)
        {
            var held = _info?.Drive;
            if (held is not null && (rulesVersion is not { } v || v <= held.Version) && (connected is not { } c || c == held.Connected))
            {
                return false;
            }
            _nextInfo = DateTimeOffset.MinValue;
        }
        Wake();
        return true;
    }

    /// <summary>
    /// Heartbeat <c>drive_jobs</c> (v18 §3.9.5): files this PC holds that the owner asked to move to Drive. Each one held
    /// here, still shared and not queued yet goes last in line. Returns how many were queued.
    /// </summary>
    public int OnDriveJobs(IReadOnlyList<string>? ids)
    {
        var queued = 0;
        foreach (var id in (ids ?? []).Take(20))
        {
            queued += QueueMove(id) ? 1 : 0;
        }
        return queued;
    }

    /// <summary><c>file.drive_job</c>: acted on only when <paramref name="holder"/> is this PC; deduped by file id.</summary>
    public bool OnDriveJob(string fileId, string? holder) =>
        holder is { Length: > 1 } h && string.Equals(h, Volatile.Read(ref _holder), StringComparison.Ordinal) && QueueMove(fileId);

    private bool QueueMove(string? id)
    {
        if (!ChatFiles.IsValidId(id) || Store.Get(id!) is not { Active: true } held || DriveUploads.Get(id!) is not null)
        {
            return false;
        }
        if (!DriveUploads.Add(new DriveUploadEntry(held.Id, held.Name, held.Size, _clock(), Move: true)))
        {
            return false;
        }
        _logger.LogInformation("A file this PC holds was asked to move to Google Drive");
        Publish();
        return true;
    }

    /// <summary>True when the upload loop has something to do now (an upload whose wait is over, a failure to tell).</summary>
    public bool DriveDue
    {
        get
        {
            var now = _clock();
            try
            {
                return DriveUploads.All().Any(e => (!e.Waiting && !e.FailedSent) || (e.Waiting && (e.RetryAt is not { } at || now >= at)));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The upload loop's round: tell the server what failed or was cancelled, then the first upload whose wait is over (one
    /// at a time). A network fault, a 5xx or nobody signed in = that upload waits (15 s doubling to 5 min), in its place.
    /// </summary>
    public async Task SyncDriveAsync(string deviceToken, CancellationToken ct)
    {
        foreach (var e in DriveUploads.All().Where(e => !e.Waiting && !e.FailedSent))
        {
            try
            {
                if (e.DriveFileId is { } made && (e.Cancelled || e.FailReason == DriveKeptReason))
                {
                    // Google had every byte before Cancel / Keep: "failed" would leave them in the company's Drive with
                    // nothing pointing at them (the reconcile job looks only at uploads still running). Done tells the
                    // server where they are; a Cancel also stops the line (StopAsked), so nobody opens it.
                    await FinishMadeAsync(deviceToken, e, made, ct);
                    continue;
                }
                var reason = e.Cancelled || e.FailReason == DriveKeptReason ? "cancelled" : e.FailReason ?? "other";
                await _backend.DriveFailedAsync(deviceToken, e.Id, reason, ct);
                if (e.Cancelled)
                {
                    DriveUploads.Remove(e.Id);
                }
                else
                {
                    DriveUploads.Update(e.Id, x => x with { FailedSent = true });
                }
            }
            catch (Exception x) when (IsDeferred(x, ct))
            {
                _logger.LogDebug("Telling the server a Drive upload stopped deferred: {Error}", Describe(x));
                return;
            }
            catch (DeviceRejectedException)
            {
                return;
            }
        }
        DriveUploads.All().Where(e => e.Failed && e.FailedSent && e.FailReason == DriveKeptReason).ToList().ForEach(e => DriveUploads.Remove(e.Id));

        var now = _clock();
        if (DriveUploads.All().FirstOrDefault(e => e.Waiting && (e.RetryAt is not { } at || now >= at)) is not { } next)
        {
            Publish();
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock)
        {
            _uploading = next.Id;
            _uploadSent = next.Offset;
            _uploadCts = cts;
            PublishLocked();
        }
        try
        {
            await UploadOneAsync(deviceToken, next, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Cancel or Keep from the tray (only they cancel this round's own source): told on the next round. A timeout
            // (BackendClient's 30 s, a TaskCanceledException with neither token cancelled) is not this: it backs off below.
        }
        catch (Exception x) when (IsDeferred(x, ct) || x is IOException or UnauthorizedAccessException)
        {
            // A cut mid-chunk: Google may have kept part of it, so it is asked where it is before going on.
            DriveUploads.Update(next.Id, e => e with { OffsetKnown = false });
            DriveBackOff(next.Id);
            _logger.LogDebug("A Drive upload waits: {Error}", Describe(x));
        }
        catch (DeviceRejectedException)
        {
            // the heartbeat owns "removed"
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                // The service stops mid-chunk: Google may have kept more than the last confirmed offset.
                DriveUploads.Update(next.Id, e => e with { OffsetKnown = false });
            }
            lock (_lock)
            {
                _uploading = null;
                _uploadCts = null;
                PublishLocked();
            }
        }
    }

    private const string DriveKeptReason = "kept";

    private async Task UploadOneAsync(string token, DriveUploadEntry e, CancellationToken ct)
    {
        if (e.DriveFileId is { } made)
        {
            await TellDoneAsync(token, e, made, ct);
            return;
        }
        if (Store.Get(e.Id) is not { Active: true } held)
        {
            DriveUploads.Remove(e.Id); // stopped, gone or not held here: nothing to upload
            return;
        }
        var session = DriveUploads.SessionOf(e);
        if (session is null || !session.FreshAt(_clock()))
        {
            var answer = await _backend.NewDriveSessionAsync(token, e.Id, ct);
            switch (answer.Outcome)
            {
                case DriveCallOutcome.Done:
                    DriveUploads.SetSession(e.Id, answer.Session!);
                    session = answer.Session!;
                    e = DriveUploads.Get(e.Id) ?? e;
                    break;
                case DriveCallOutcome.TooManyTries:
                case DriveCallOutcome.Refused:
                    DriveFailed(e.Id, "other");
                    return;
                default: // on Drive already, Drive not connected (the file stays on this PC), or not this PC's any more
                    DriveUploads.Remove(e.Id);
                    _logger.LogInformation("A Drive upload ended without a transfer ({Outcome})", answer.Outcome);
                    return;
            }
        }

        var offset = e.Offset;
        if (!e.OffsetKnown)
        {
            // After a break (a restart, a sleep, a cut): where is Google with it?
            var status = await _transfer.DriveStatusAsync(session.SessionUrl, e.Size, ct);
            if (!await FollowAsync(token, e, status, ct))
            {
                return;
            }
            offset = status.Next;
            DriveUploads.Update(e.Id, x => x with { Offset = offset, OffsetKnown = true });
        }

        var stream = OpenHeld(held, out var changed);
        if (changed)
        {
            MarkGone(held);
            DriveUploads.Remove(e.Id);
            return;
        }
        if (stream is null)
        {
            DriveBackOff(e.Id); // nobody signed in (or another member): their file can't be read now
            return;
        }
        await using (stream)
        {
            var buffer = new byte[(int)Math.Min(session.ChunkBytes, Math.Max(1, e.Size))];
            var shown = _clock();
            while (offset < e.Size)
            {
                var length = (int)Math.Min(buffer.Length, e.Size - offset);
                stream.Seek(offset, SeekOrigin.Begin);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
                var put = await _transfer.DriveChunkAsync(session.SessionUrl, buffer.AsMemory(0, length), offset, e.Size, ct);
                if (put.Status != DrivePutStatus.Continue)
                {
                    await FollowAsync(token, e, put, ct);
                    return;
                }
                if (put.Next <= offset)
                {
                    // A 308 that kept nothing of this chunk (or has no Range): not again at once, in a tight loop. It waits
                    // like a cut and asks Google where it is next time.
                    DriveUploads.Update(e.Id, x => x with { OffsetKnown = false });
                    DriveBackOff(e.Id);
                    _logger.LogDebug("Google kept none of a Drive chunk: the upload waits");
                    return;
                }
                offset = Math.Clamp(put.Next, 0, e.Size);
                DriveUploads.Update(e.Id, x => x with { Offset = offset, OffsetKnown = true, Failures = 0, RetryAt = null });
                lock (_lock)
                {
                    _uploadSent = offset;
                    if (_clock() - shown >= ProgressEvery || offset >= e.Size)
                    {
                        shown = _clock();
                        PublishLocked();
                    }
                }
            }
        }
        // Every byte went and Google still says "go on": ask where it is on the next round.
        DriveUploads.Update(e.Id, x => x with { OffsetKnown = false });
        DriveBackOff(e.Id);
    }

    /// <summary>Acts on a PUT that didn't say "go on"; true only for "go on" (the caller carries on).</summary>
    private async Task<bool> FollowAsync(string token, DriveUploadEntry e, DrivePutResult put, CancellationToken ct)
    {
        switch (put.Status)
        {
            case DrivePutStatus.Continue:
                return true;
            case DrivePutStatus.Done:
                DriveUploads.Update(e.Id, x => x with { DriveFileId = put.DriveFileId, Offset = x.Size, OffsetKnown = true });
                await TellDoneAsync(token, e, put.DriveFileId!, ct);
                return false;
            case DrivePutStatus.Expired:
                DriveUploads.DropSession(e.Id); // a new session on the next round (the server allows five)
                return false;
            default:
                DriveFailed(e.Id, put.Reason ?? "other");
                return false;
        }
    }

    private async Task TellDoneAsync(string token, DriveUploadEntry e, string driveFileId, CancellationToken ct)
    {
        var answer = await _backend.DriveDoneAsync(token, e.Id, driveFileId, ct);
        switch (answer.Outcome)
        {
            case DriveCallOutcome.Done:
            case DriveCallOutcome.AlreadyOnDrive:
            case DriveCallOutcome.Gone:
            case DriveCallOutcome.NotConnected:
                DriveUploads.Remove(e.Id);
                _logger.LogInformation("A file went to Google Drive");
                TaskFilesChanged?.Invoke(); // a task file's card now opens anywhere
                break;
            default: // the server's check failed (it trashed that Drive file): the upload stops as failed
                DriveFailed(e.Id, "other");
                break;
        }
    }

    /// <summary>
    /// A cancelled or kept upload Google had already finished: done goes to the server (it now knows the Drive file, so the
    /// owner can trash it from Storage); a cancelled one's line is stopped by the usual stop. A refused done (the server
    /// trashed that Drive file) is told as failed on the next round.
    /// </summary>
    private async Task FinishMadeAsync(string token, DriveUploadEntry e, string driveFileId, CancellationToken ct)
    {
        var answer = await _backend.DriveDoneAsync(token, e.Id, driveFileId, ct);
        if (answer.Outcome is DriveCallOutcome.Done or DriveCallOutcome.AlreadyOnDrive or DriveCallOutcome.Gone or DriveCallOutcome.NotConnected)
        {
            DriveUploads.Remove(e.Id);
            _logger.LogInformation("A Drive upload stopped after Google had it: the server was told where it is");
            TaskFilesChanged?.Invoke();
            return;
        }
        DriveUploads.Update(e.Id, x => x with { DriveFileId = null });
    }

    private void DriveFailed(string id, string reason)
    {
        _logger.LogWarning("A Drive upload didn't finish ({Reason})", reason);
        DriveUploads.Update(id, x => x with { Failed = true, FailedSent = false, FailReason = reason, RetryAt = null });
        Publish();
    }

    private void DriveBackOff(string id)
    {
        DriveUploads.Update(id, x =>
        {
            var failures = x.Failures + 1;
            var wait = TimeSpan.FromSeconds(Math.Min(DriveMaxRetry.TotalSeconds, DriveFirstRetry.TotalSeconds * Math.Pow(2, Math.Min(failures, 10) - 1)));
            return x with { Failures = failures, RetryAt = _clock() + wait };
        });
    }

    /// <summary>The tray's Cancel / Try again / Keep on this PC on one of the member's own Drive uploads.</summary>
    private void AskDriveLocked(FileAsk ask)
    {
        var id = ask.Id;
        if (DriveUploads.Get(id) is not { } e)
        {
            return;
        }
        switch (ask.Action)
        {
            case FileAsk.DriveCancel when e.Waiting && e.Move:
                // A move the owner asked for (the file was shared long ago): Cancel must not stop sharing it. It acts as
                // Keep on this PC: the server hears "cancelled" for the move, the file stays shared from this PC.
                AskDriveLocked(ask with { Action = FileAsk.DriveKeep });
                break;
            case FileAsk.DriveCancel when e.Waiting:
                // "Upload cancelled. This file wasn't sent.": the upload stops and the file isn't shared any more.
                DriveUploads.Update(id, x => x with { Cancelled = true, FailedSent = false });
                _cancelledUploads.Add(id);
                if (string.Equals(_uploading, id, StringComparison.OrdinalIgnoreCase))
                {
                    _uploadCts?.Cancel();
                }
                if (Store.Get(id) is { } held)
                {
                    Store.Update(held.Id, x => x with { StopAsked = true });
                    foreach (var push in _pushing.GetValueOrDefault(held.Id) ?? [])
                    {
                        push.Cancel();
                    }
                }
                break;
            case FileAsk.DriveRetry when e.Failed && e.FailReason != DriveKeptReason:
                // Google is asked where it is first: a bad range (a 400) would only come back on the same offset.
                DriveUploads.Update(id, x => x with { Failed = false, FailedSent = false, FailReason = null, Failures = 0, RetryAt = null, OffsetKnown = false });
                break;
            case FileAsk.DriveKeep when e.Failed && e.FailedSent:
                DriveUploads.Remove(id); // it stays on this PC, as the server already knows
                break;
            case FileAsk.DriveKeep:
                // Not told yet: the server hears "cancelled" for the upload (the file stays shared from this PC).
                DriveUploads.Update(id, x => x with { Failed = true, FailedSent = false, FailReason = DriveKeptReason, Cancelled = false });
                if (string.Equals(_uploading, id, StringComparison.OrdinalIgnoreCase))
                {
                    _uploadCts?.Cancel();
                }
                break;
        }
    }

    /// <summary>The uploads as the tray shows them (in queue order), plus the ones cancelled in this run.</summary>
    private IReadOnlyList<DriveUploadState>? UploadListing()
    {
        var all = DriveUploads.All();
        if (all.Count == 0 && _cancelledUploads.Count == 0)
        {
            return null;
        }
        var list = new List<DriveUploadState>();
        foreach (var e in all)
        {
            var state = e.Cancelled ? DriveUploadState.Cancelled
                : e.Failed ? (e.FailReason == DriveKeptReason ? null : DriveUploadState.Failed)
                : string.Equals(_uploading, e.Id, StringComparison.OrdinalIgnoreCase) ? DriveUploadState.Uploading
                : DriveUploadState.Waiting;
            if (state is null)
            {
                continue;
            }
            var sent = state == DriveUploadState.Uploading ? _uploadSent : e.Offset;
            list.Add(new DriveUploadState(e.Id, state, Math.Clamp(sent, 0, e.Size), e.Size, e.FailReason));
        }
        foreach (var id in _cancelledUploads.Where(id => !all.Any(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))))
        {
            list.Add(new DriveUploadState(id, DriveUploadState.Cancelled));
        }
        return list.Count == 0 ? null : list;
    }

    // ---- Register: the target, the store choice, the session -----------------------------------------------------------

    /// <summary>
    /// The register <c>target</c> for an outbox file (v18 §3.6), only on a backend with the Drive block: a group or direct
    /// chat by its id (its kind from the list; unknown = no target, so the file simply stays on this PC), the admin chat
    /// (<c>id: null</c>), or a task. A direct chat that isn't started yet ("direct:4") sends none: direct files never go to Drive.
    /// </summary>
    internal FileTarget? TargetFor(OutboxReply item, long? taskId)
    {
        if (_info?.Drive is null)
        {
            return null; // a 1.7 backend: the registration is v1.7's, byte for byte
        }
        if (taskId is { } task)
        {
            return new FileTarget(DriveRules.TaskTarget, task);
        }
        var key = item.ChatKey ?? "";
        if (key == OutboxReply.AdminKey)
        {
            return new FileTarget(DriveRules.AdminTarget, null);
        }
        return ChatKeys.Parse(key) is ("conv", var conv) && ConversationKind?.Invoke(conv) is { } kind
            ? new FileTarget(kind == TeamConversation.DirectKind ? DriveRules.DirectTarget : DriveRules.GroupTarget, conv)
            : null;
    }

    /// <summary>A registration answered with an upload session: the upload goes last in line.</summary>
    private void QueueUpload(string fileId, string name, long size, DriveSession? upload)
    {
        if (upload is null)
        {
            return;
        }
        if (DriveUploads.Add(new DriveUploadEntry(fileId, name, size, _clock()), upload))
        {
            _logger.LogInformation("A shared file waits to upload to Google Drive");
        }
    }

    // ---- Search ----------------------------------------------------------------------------------------------------

    private void AskSearchLocked(FileAsk ask)
    {
        var q = DriveFiles.SearchQuery(ask.Name);
        var kind = ask.Folder ?? "";
        _searchAsk = ask with { Name = q, Folder = kind };
        _search = new DriveSearchReply(q, kind, _search is { } old && old.Query == q && old.Kind == kind ? old.Results : null);
    }

    /// <summary>Runs the search the tray asked for last (an older one is dropped).</summary>
    private async Task RunSearchAsync(string token, CancellationToken ct)
    {
        FileAsk? ask;
        lock (_lock)
        {
            ask = _searchAsk;
            _searchAsk = null;
        }
        if (ask is null)
        {
            return;
        }
        IReadOnlyList<DriveSearchResult>? rows;
        var failed = false;
        try
        {
            rows = await _backend.SearchDriveFilesAsync(token, ask.Name ?? "", ask.Folder is { Length: > 0 } k ? k : null, 50, ct) ?? [];
        }
        catch (Exception e) when (IsDeferred(e, ct) || e is DeviceRejectedException)
        {
            _logger.LogDebug("The Drive search didn't run: {Error}", Describe(e));
            rows = null;
            failed = true;
        }
        lock (_lock)
        {
            if (_searchAsk is null)
            {
                _search = new DriveSearchReply(ask.Name ?? "", ask.Folder ?? "", failed ? _search?.Results : rows, failed);
                PublishLocked();
            }
        }
    }
}
