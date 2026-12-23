using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zinwe.Agent.Core.Chat;

/// <summary>Keeps a secret (a Google session URL) unreadable on disk. The service uses DPAPI; tests use a stand-in.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain);

    /// <summary>The plain bytes, or null when the data can't be read back (another machine or account, damaged).</summary>
    byte[]? Unprotect(byte[] data);
}

/// <summary>
/// DPAPI for the account the service runs as (LocalSystem), with entropy of its own: only this service on this PC reads
/// the session URLs back. The state file itself is in the SYSTEM-only data folder too.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Zinwe.Agent.DriveUploads.v1");

    public byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

    public byte[]? Unprotect(byte[] data)
    {
        try
        {
            return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>
/// One Drive upload this PC owes (v18 §3.6, §3.9.5): a file it registered to Drive, or a move job for a file it holds.
/// <paramref name="Session"/> is the session URL, DPAPI-protected (base64); <paramref name="Offset"/> is what Google
/// confirmed last (asked again with <c>bytes */size</c> after a break); <paramref name="DriveFileId"/> is set once Google
/// finished and the server still has to hear "done".
/// </summary>
public sealed record DriveUploadEntry(
    string Id,
    string Name,
    long Size,
    DateTimeOffset QueuedAt,
    string? Session = null,
    DateTimeOffset? SessionExpiresAt = null,
    long ChunkBytes = DriveSession.DefaultChunkBytes,
    long Offset = 0,
    bool OffsetKnown = false,
    string? DriveFileId = null,
    bool Failed = false,
    bool FailedSent = false,
    string? FailReason = null,
    bool Cancelled = false,
    bool Move = false,
    int Failures = 0,
    DateTimeOffset? RetryAt = null)
{
    [JsonIgnore]
    public bool Waiting => !Failed && !Cancelled;
}

/// <summary>
/// The Drive uploads this PC owes, in order (<c>drive-uploads.json</c> in the service's data folder, SYSTEM +
/// Administrators only). Survives a restart, a sleep and a lost network: the queue goes on where Google says it is.
/// The session URLs are protected with <see cref="ISecretProtector"/> and never written in plain or logged.
/// </summary>
public sealed class DriveUploadStore
{
    private const string FileName = "drive-uploads.json";

    /// <summary>At most this many uploads wait (the server sends ≤ 20 move jobs a heartbeat).</summary>
    public const int MaxEntries = 200;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly string? _path;
    private readonly ISecretProtector _protector;
    private readonly Lock _lock = new();
    private List<DriveUploadEntry>? _entries;

    public DriveUploadStore(string? dataDirectory, ISecretProtector? protector = null)
    {
        _path = dataDirectory is null ? null : Path.Combine(dataDirectory, FileName);
        _protector = protector ?? new DpapiSecretProtector();
    }

    public IReadOnlyList<DriveUploadEntry> All()
    {
        lock (_lock)
        {
            return [.. Load()];
        }
    }

    public DriveUploadEntry? Get(string id)
    {
        lock (_lock)
        {
            return Load().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Queue one upload (last in line); false when it is queued already or the queue is full.</summary>
    public bool Add(DriveUploadEntry entry, DriveSession? session = null)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.Any(e => string.Equals(e.Id, entry.Id, StringComparison.OrdinalIgnoreCase)) || all.Count >= MaxEntries)
            {
                return false;
            }
            var e = entry with { Id = entry.Id.ToLowerInvariant() };
            all.Add(session is null ? e : WithSessionLocked(e, session));
            Save(all);
            return true;
        }
    }

    public bool Update(string id, Func<DriveUploadEntry, DriveUploadEntry> change)
    {
        lock (_lock)
        {
            var all = Load();
            var i = all.FindIndex(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (i < 0)
            {
                return false;
            }
            all[i] = change(all[i]);
            Save(all);
            return true;
        }
    }

    /// <summary>Keep a new session for an upload (protected); the offset is asked of Google again.</summary>
    public bool SetSession(string id, DriveSession session) => Update(id, e => WithSessionLocked(e, session));

    /// <summary>Forget the session (it ran out, or Google no longer knows it): a new one is asked for.</summary>
    public bool DropSession(string id) =>
        Update(id, e => e with { Session = null, SessionExpiresAt = null, Offset = 0, OffsetKnown = false });

    /// <summary>The session of an upload, read back; null when there is none, it ran out or it can't be read.</summary>
    public DriveSession? SessionOf(DriveUploadEntry e)
    {
        if (e.Session is not { Length: > 0 } stored || e.SessionExpiresAt is not { } at)
        {
            return null;
        }
        try
        {
            var plain = _protector.Unprotect(Convert.FromBase64String(stored));
            return plain is not null && DriveSession.SessionUri(Encoding.UTF8.GetString(plain)) is { } url
                ? new DriveSession(url, at, DriveSession.NormalChunk(e.ChunkBytes))
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public DriveUploadEntry? Remove(string id)
    {
        lock (_lock)
        {
            var all = Load();
            var gone = all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (gone is not null)
            {
                all.Remove(gone);
                Save(all);
            }
            return gone;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Save([]);
        }
    }

    private DriveUploadEntry WithSessionLocked(DriveUploadEntry e, DriveSession session) => e with
    {
        Session = Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(session.SessionUrl.OriginalString))),
        SessionExpiresAt = session.ExpiresAt,
        ChunkBytes = session.ChunkBytes,
        Offset = 0,
        OffsetKnown = false,
    };

    private List<DriveUploadEntry> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }
        _entries = [];
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                // Read back after a start (a restart, a power cut, a stop mid-chunk): no offset is trusted until Google
                // answers the `bytes */size` query (v18 §3.6), as it may hold more than this file last wrote down.
                _entries = JsonSerializer.Deserialize<List<DriveUploadEntry>>(File.ReadAllText(_path), Json)?
                    .Where(e => e is not null && ChatFiles.IsValidId(e.Id) && e.Size > 0).Take(MaxEntries)
                    .Select(e => e with { OffsetKnown = false }).ToList() ?? [];
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _entries = [];
        }
        return _entries;
    }

    private void Save(List<DriveUploadEntry> entries)
    {
        _entries = entries;
        if (_path is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // kept in memory; written on the next change
        }
    }
}
