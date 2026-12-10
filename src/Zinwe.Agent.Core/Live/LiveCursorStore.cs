using System.Text;
using System.Text.Json;

namespace Zinwe.Agent.Core.Live;

/// <summary>
/// The resume point (§3.8): the last applied frame's <c>cursor</c> and the subject it belongs to, in
/// <c>live-state.json</c> next to the other caches. A new subject (another member on this PC) starts from the ticket's head.
/// </summary>
public sealed class LiveCursorStore(string directory)
{
    public const string FileName = "live-state.json";

    private readonly Lock _lock = new();

    private string PathName => System.IO.Path.Combine(directory, FileName);

    public (string? Subject, string? Cursor) Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(PathName))
                {
                    return (null, null);
                }
                using var doc = JsonDocument.Parse(File.ReadAllText(PathName));
                return (LiveJson.Text(doc.RootElement, "subject"), LiveJson.Text(doc.RootElement, "cursor"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return (null, null);
            }
        }
    }

    public void Save(string? subject, string cursor)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(directory);
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("subject", subject);
                    writer.WriteString("cursor", cursor);
                    writer.WriteEndObject();
                }
                var temp = PathName + ".tmp";
                File.WriteAllText(temp, Encoding.UTF8.GetString(stream.ToArray()));
                File.Move(temp, PathName, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // best effort: a lost cursor only means a longer replay (or a resync) next time
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            try
            {
                File.Delete(PathName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // best effort
            }
        }
    }
}
