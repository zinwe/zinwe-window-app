using System.Text.Json;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Core.Tests;

public sealed class NotificationWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-notif-" + Guid.NewGuid().ToString("N"));
    private readonly NotificationWriter _writer;

    public NotificationWriterTests() => _writer = new NotificationWriter(_dir);

    private static AgentMessage Msg(long id, string title, string severity = "warning") =>
        new(id, title, "body " + id, severity, new DateTimeOffset(2026, 10, 10, (int)(id % 24), 0, 0, TimeSpan.Zero));

    private JsonElement Read() => JsonDocument.Parse(File.ReadAllText(_writer.FilePath)).RootElement;

    [Fact]
    public void Merge_writes_new_messages_in_the_widget_schema()
    {
        var added = _writer.MergeChat([Msg(1, "USB blocked"), Msg(2, "Heads up")]);

        Assert.Equal(2, added);
        var items = Read().GetProperty("Items");
        Assert.Equal(2, items.GetArrayLength());
        var first = items[0];
        Assert.False(string.IsNullOrEmpty(first.GetProperty("Id").GetString()));
        Assert.False(first.GetProperty("Read").GetBoolean());
        Assert.Contains("Title", first.ToString());
    }

    [Fact]
    public void Merge_is_idempotent_by_id()
    {
        _writer.MergeChat([Msg(1, "A")]);
        var addedAgain = _writer.MergeChat([Msg(1, "A"), Msg(2, "B")]);

        Assert.Equal(1, addedAgain); // only the new one
        Assert.Equal(2, Read().GetProperty("Items").GetArrayLength());
    }

    [Fact]
    public void Merge_preserves_a_read_flag_the_widget_set()
    {
        _writer.MergeChat([Msg(1, "A")]);
        // Simulate the widget marking it read.
        var text = File.ReadAllText(_writer.FilePath).Replace("\"Read\": false", "\"Read\": true");
        File.WriteAllText(_writer.FilePath, text);

        _writer.MergeChat([Msg(1, "A"), Msg(2, "B")]); // re-deliver 1, add 2

        var items = Read().GetProperty("Items").EnumerateArray().ToList();
        var one = items.First(i => i.GetProperty("Id").GetString() == "1");
        Assert.True(one.GetProperty("Read").GetBoolean()); // still read
    }

    [Fact]
    public void Empty_merge_writes_nothing()
    {
        Assert.Equal(0, _writer.MergeChat([]));
        Assert.False(File.Exists(_writer.FilePath));
    }

    [Fact]
    public void Member_reply_merges_as_read_and_carries_its_sender()
    {
        _writer.MergeChat([new AgentMessage(5, "", "my reply", "info", DateTimeOffset.UtcNow, "member")]);

        var item = Read().GetProperty("Items")[0];
        Assert.Equal("member", item.GetProperty("Sender").GetString());
        Assert.True(item.GetProperty("Read").GetBoolean()); // the member wrote it, so it's not "unread" to them
    }

    [Fact]
    public void Chat_and_protection_notices_are_tagged_apart()
    {
        _writer.MergeChat([Msg(1, "Hello")]);
        _writer.AddNotices([new AgentMessage(-5, "USB copy blocked", null, "warning", DateTimeOffset.UtcNow)]);

        var items = Read().GetProperty("Items").EnumerateArray().ToList();
        Assert.Equal("chat", items.First(i => i.GetProperty("Id").GetString() == "1").GetProperty("Kind").GetString());
        Assert.Equal("notice", items.First(i => i.GetProperty("Id").GetString() == "-5").GetProperty("Kind").GetString());
    }

    [Fact]
    public void AllReadLocally_is_true_only_once_the_widget_marked_every_id_read()
    {
        _writer.MergeChat([Msg(1, "A"), Msg(2, "B")]);
        Assert.False(_writer.AllReadLocally([1, 2])); // delivered, not opened yet

        var text = File.ReadAllText(_writer.FilePath).Replace("\"Read\": false", "\"Read\": true");
        File.WriteAllText(_writer.FilePath, text); // the member opened the chat

        Assert.True(_writer.AllReadLocally([1, 2]));
        Assert.False(_writer.AllReadLocally([1, 3])); // 3 never reached the widget
    }

    // ---- v1.7 · core C45: a hard-deleted admin card leaves; an edited line takes its new text --------------------

    private List<string?> Ids() => [.. Read().GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Id").GetString())];

    [Fact]
    public void A_line_the_server_no_longer_lists_inside_the_time_it_covers_is_dropped()
    {
        _writer.MergeChat([Msg(1, "Old"), Msg(2, "Task card"), Msg(3, "Hello"), Msg(4, "Newest")]);
        _writer.AddNotices([new AgentMessage(-5, "USB copy blocked", null, "warning", new DateTimeOffset(2026, 10, 10, 3, 30, 0, TimeSpan.Zero))]);

        // The undone approve's card (2) was hard-deleted; the feed's window now starts at 1 (older lines beyond it stay).
        _writer.MergeChat([Msg(4, "Newest"), Msg(3, "Hello"), Msg(1, "Old")]);
        Assert.Equal(["-5", "1", "3", "4"], Ids().Order(StringComparer.Ordinal));

        // A window that no longer reaches line 1 keeps it (the server just didn't send it).
        _writer.MergeChat([Msg(4, "Newest"), Msg(3, "Hello")]);
        Assert.Contains("1", Ids());
        Assert.Contains("-5", Ids()); // notices are never touched
    }

    [Fact]
    public void An_edited_line_takes_the_new_text_and_keeps_its_read_flag()
    {
        _writer.MergeChat([Msg(1, "A")]);
        File.WriteAllText(_writer.FilePath, File.ReadAllText(_writer.FilePath).Replace("\"Read\": false", "\"Read\": true"));

        _writer.MergeChat([Msg(1, "A") with { Body = "Edited words" }]);

        var item = Read().GetProperty("Items")[0];
        Assert.Equal("Edited words", item.GetProperty("Body").GetString());
        Assert.True(item.GetProperty("Read").GetBoolean());
    }

    [Fact]
    public void An_empty_list_drops_nothing()
    {
        _writer.MergeChat([Msg(1, "A"), Msg(2, "B")]);
        _writer.MergeChat([]); // a plan without chat answers []
        Assert.Equal(2, Ids().Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
