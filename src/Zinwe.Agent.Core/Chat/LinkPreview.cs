using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zinwe.Agent.Core.Backend;

namespace Zinwe.Agent.Core.Chat;

// v1.7 (CHAT-03) · link preview cards in chat bubbles. The tray makes no network calls: it asks the service over the pipe
// ("preview"), and the service asks the backend's SSRF-guarded GET /api/chat/preview/?url= (DECISIONS L33: private IPs
// blocked, 3 s timeout, 512 KB cap, title + site + icon only). A 200 with a title and a site is a card; anything else
// (404, the route not built yet, an older backend or service) is "no card", and the bubble keeps the plain link with
// its inline Copy (the same rule as the web, zinwe-frontend src/lib/chatPreviewModel.ts).

/// <summary>A link's preview card: its page title, the site's name and (optional) an https icon address.</summary>
public sealed record LinkPreview(string Title, string Site, string Icon = "");

/// <summary>
/// The service's answer to a "preview" request. <paramref name="Supported"/> false = a service without previews (the
/// tray stops asking). <paramref name="Preview"/> null = no card for <paramref name="Url"/>, remembered by the tray
/// unless <paramref name="Later"/> (the backend couldn't be asked: offline, not connected, busy), when it asks again later.
/// </summary>
public sealed record LinkPreviewReply(bool Supported, string Url = "", LinkPreview? Preview = null, bool Later = false);

/// <summary>The rules both sides share: which addresses may be asked about, and how an answer is read.</summary>
public static class LinkPreviews
{
    /// <summary>The longest address the tray asks about (a longer one keeps the plain link).</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// Only an absolute http or https address, without a user name or password in it, and not too long. Everything else
    /// (mailto:, file:, a typo) never leaves the PC. Nor does an address that names this PC or the office network (the
    /// server can't fetch it anyway, and its query would land in the server's logs): an IP address that is loopback,
    /// private, link-local, shared (100.64/10) or unspecified; a host with no dot ("payroll", "localhost"); a host under
    /// an intranet name (.local, .internal, .corp, .lan, .home, .intranet, .localdomain, .localhost, .arpa). Nor an address
    /// whose query or fragment carries a token-like value (token, key, secret, password, signature, session, code, …).
    /// </summary>
    public static bool IsPreviewable(string? url) =>
        url is { Length: > 0 and <= MaxUrlLength }
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && uri.UserInfo.Length == 0
        && uri.Host.Length > 0
        && IsPublicHost(uri)
        && !HasSecretParameter(uri.Query)
        && !HasSecretParameter(uri.Fragment);

    private static readonly string[] IntranetSuffixes =
        [".local", ".localhost", ".internal", ".intranet", ".corp", ".lan", ".home", ".localdomain", ".arpa", ".private"];

    private static bool IsPublicHost(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return System.Net.IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IsPublicAddress(ip);
        }
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.', StringComparison.Ordinal)
            && !IntranetSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary>False for loopback, private, link-local, shared (CGNAT), unspecified, multicast and unique-local addresses.</summary>
    internal static bool IsPublicAddress(System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        if (System.Net.IPAddress.IsLoopback(ip))
        {
            return false;
        }
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] is >= 64 and <= 127));
        }
        var v6 = ip.GetAddressBytes();
        return !(ip.Equals(System.Net.IPAddress.IPv6None) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast
            || (v6[0] & 0xFE) == 0xFC); // fc00::/7 unique local
    }

    private static readonly string[] SecretWords = ["token", "secret", "password", "passwd", "signature", "apikey", "api_key", "session", "credential"];
    private static readonly string[] SecretNames = ["key", "sig", "sid", "code", "auth", "otp", "pwd", "pass", "jwt"];

    /// <summary>A query or fragment ("?a=1&amp;token=…", "#access_token=…") with a parameter whose name looks like a secret.</summary>
    internal static bool HasSecretParameter(string part)
    {
        if (part.Length <= 1)
        {
            return false;
        }
        foreach (var pair in part[1..].Split('&', ';'))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || eq == pair.Length - 1)
            {
                continue; // no value: nothing to leak
            }
            var name = Uri.UnescapeDataString(pair[..eq]).Trim().ToLowerInvariant();
            if (SecretNames.Contains(name) || SecretWords.Any(w => name.Contains(w, StringComparison.Ordinal))
                || name.StartsWith("x-amz-", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The backend's 200 body → a card, or null when it lacks a title or a site. Title cut to 200 and site to 120
    /// characters; an icon that isn't https is dropped (the card then shows the site's first letter). Never throws.
    /// </summary>
    public static LinkPreview? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var title = Clip(Str(doc.RootElement, "title"), 200);
            var site = Clip(Str(doc.RootElement, "site"), 120);
            if (title.Length == 0 || site.Length == 0)
            {
                return null;
            }
            var icon = Str(doc.RootElement, "icon").Trim();
            return new LinkPreview(title, site, icon.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? icon : "");
        }
        catch (JsonException)
        {
            return null;
        }

        static string Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        static string Clip(string s, int max)
        {
            s = s.Trim();
            return s.Length > max ? s[..max] : s;
        }
    }
}

/// <summary>
/// Service side: answers the tray's "preview" requests from a small cache, asking the backend once per address. A found
/// card and a "no card" are both remembered; a network failure, a timeout or no device token (the PC isn't connected)
/// is not, so the next ask tries again. Two asks for the same address at once share one backend call.
/// </summary>
public sealed class LinkPreviewSource
{
    /// <summary>How many answers are kept (oldest out first).</summary>
    public const int MaxCached = 300;

    /// <summary>How long one backend ask may take (the pipe gives a request 5 s; the server's own fetch stops at 3 s).</summary>
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(4);

    private readonly BackendClient _backend;
    private readonly Func<string?> _deviceToken;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkPreview?> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly ConcurrentDictionary<string, Task<(bool Settled, LinkPreview? Card)>> _pending = new(StringComparer.Ordinal);

    public LinkPreviewSource(BackendClient backend, Func<string?> deviceToken, ILogger? logger = null)
    {
        _backend = backend;
        _deviceToken = deviceToken;
        _logger = logger;
    }

    /// <summary>The answers held now (tests).</summary>
    public int Cached
    {
        get
        {
            lock (_gate)
            {
                return _cache.Count;
            }
        }
    }

    /// <summary>The reply for <paramref name="url"/>: a card, or "no card" (also for an address that may not be asked about).</summary>
    public async Task<LinkPreviewReply> AskAsync(string? url, CancellationToken ct)
    {
        if (!LinkPreviews.IsPreviewable(url))
        {
            return new LinkPreviewReply(true, url ?? "");
        }
        lock (_gate)
        {
            if (_cache.TryGetValue(url!, out var known))
            {
                return new LinkPreviewReply(true, url!, known);
            }
        }
        var ask = _pending.GetOrAdd(url!, u => FetchAsync(u));
        try
        {
            var (settled, card) = await ask.WaitAsync(ct);
            if (settled)
            {
                Remember(url!, card);
            }
            return new LinkPreviewReply(true, url!, card, Later: !settled);
        }
        finally
        {
            if (ask.IsCompleted)
            {
                _pending.TryRemove(new KeyValuePair<string, Task<(bool, LinkPreview?)>>(url!, ask));
            }
        }
    }

    private async Task<(bool Settled, LinkPreview? Card)> FetchAsync(string url)
    {
        await Task.Yield(); // never run the backend call inside GetOrAdd
        if (_deviceToken() is not { Length: > 0 } token)
        {
            return (false, null);
        }
        using var cts = new CancellationTokenSource(AskTimeout);
        try
        {
            return (true, await _backend.GetLinkPreviewAsync(token, url, cts.Token));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            _logger?.LogDebug("Link preview not fetched ({Kind}); asked again next time.", e.GetType().Name); // never the address
            return (false, null);
        }
    }

    private void Remember(string url, LinkPreview? card)
    {
        lock (_gate)
        {
            if (_cache.ContainsKey(url))
            {
                return;
            }
            while (_cache.Count >= MaxCached && _order.TryDequeue(out var oldest))
            {
                _cache.Remove(oldest);
            }
            _cache[url] = card;
            _order.Enqueue(url);
        }
    }
}
