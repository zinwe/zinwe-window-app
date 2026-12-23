using System.Globalization;
using System.Text.Json;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// WN6 golden · a FROZEN copy of what a released 1.5.1 agent (window-app 980315e, the prod base) and a 1.7 agent
/// (95d746c) do with a file before downloading it: <c>ChatFiles.FromJson</c> (the fields the download path reads),
/// <c>ChatFile.AvailableAt</c>, <c>ChatFiles.TicketFromJson</c> and <c>ChatFiles.RelayUri</c>. The logic is the same in both
/// builds and is copied here line for line, so a v1.8 server change that would break those agents fails this test even
/// after today's reader moves on. NEVER edit this file to make a test pass: old agents can't be changed.
/// </summary>
internal static class FrozenAgentReader
{
    /// <summary>The parts of 1.5.1 / 1.7 FileJSON the download path uses.</summary>
    internal sealed record File15(string Id, long Size, DateTimeOffset? ExpiresAt, bool Expired, string? Url, bool? Available, string? State)
    {
        // ChatFile.AvailableAt (980315e / 95d746c), verbatim.
        public bool AvailableAt(DateTimeOffset now)
        {
            if (Available is not null || State is not null)
            {
                return Available != false && (State is null || string.Equals(State, "ok", StringComparison.OrdinalIgnoreCase));
            }
            return !Expired && Url is not null && (ExpiresAt is not { } e || e > now);
        }
    }

    internal sealed record Ticket15(Uri Url, Uri? InlineUrl, Uri? StatusUrl, DateTimeOffset ExpiresAt);

    // ChatFiles.FromJson(JsonElement) (980315e / 95d746c): the id rule and the fields above, verbatim.
    public static File15? FromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object
                || (Text(e, "id") ?? Number(e, "id")?.ToString(CultureInfo.InvariantCulture)) is not { Length: > 0 } id)
            {
                return null;
            }
            return new File15(
                id,
                Number(e, "size") is { } size ? Math.Max(0, size) : 0,
                Time(e, "expires_at") ?? Time(e, "expiresAt"),
                Bool(e, "expired") ?? false,
                Text(e, "url"),
                Bool(e, "available"),
                Text(e, "state") is { Length: > 0 } state ? state.ToLowerInvariant() : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ChatFiles.TicketFromJson (980315e / 95d746c), verbatim but for the sha256 field the download check reads later.
    public static Ticket15? TicketFromJson(string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object || RelayUri(Text(e, "url")) is not { } url)
            {
                return null;
            }
            return new Ticket15(url, RelayUri(Text(e, "inline_url")), RelayUri(Text(e, "status_url")), Time(e, "expires_at") ?? now.AddMinutes(15));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ChatFiles.RelayUri (980315e / 95d746c), verbatim.
    public static Uri? RelayUri(string? url) =>
        url is { Length: > 0 } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            ? uri
            : null;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt64(out var n) => n,
                JsonValueKind.Number when v.TryGetDouble(out var d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
                JsonValueKind.String when long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                _ => null,
            }
            : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var at) ? at : null;
}
