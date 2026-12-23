using System.IO;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 (CHAT-03) · the tray's preview cards: asked of the service once per address, two at a time, remembered for the
/// session; "ask later" after 2 minutes; a service without previews stops all asking; one redraw when the asks in hand
/// are done and a card came in.
/// </summary>
public sealed class LinkPreviewStoreTests
{
    private readonly Dictionary<string, TaskCompletionSource<LinkPreviewReply?>> _asks = [];
    private readonly List<string> _asked = [];
    private DateTimeOffset _now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private LinkPreviewStore Store()
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null); // Changed fires on the answering thread here
        try
        {
            return new LinkPreviewStore(url =>
            {
                _asked.Add(url);
                var tcs = new TaskCompletionSource<LinkPreviewReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _asks[url] = tcs;
                return tcs.Task;
            }, () => _now);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private static async Task Settle(LinkPreviewStore store, Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) // up to 5 s: a busy PC is slow, never wrong
        {
            await Task.Delay(5);
        }
        Assert.True(done());
    }

    [Fact]
    public async Task An_address_is_asked_once_and_its_card_kept()
    {
        var store = Store();
        var changed = 0;
        store.Changed += () => changed++;
        Assert.Null(store.Lookup("https://lumen.in/a"));
        Assert.Null(store.Lookup("https://lumen.in/a")); // asked already
        Assert.Equal(["https://lumen.in/a"], _asked);

        _asks["https://lumen.in/a"].SetResult(new LinkPreviewReply(true, "https://lumen.in/a", new LinkPreview("A", "lumen.in")));
        await Settle(store, () => changed == 1);
        Assert.Equal("A", store.Lookup("https://lumen.in/a")?.Title);
        Assert.Equal(1, store.Version);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task No_card_is_kept_too_and_never_redraws()
    {
        var store = Store();
        var changed = 0;
        store.Changed += () => changed++;
        store.Lookup("https://a.io/x");
        _asks["https://a.io/x"].SetResult(new LinkPreviewReply(true, "https://a.io/x"));
        await Settle(store, () => store.Asked == 1 && store.InFlight == 0);
        Assert.Null(store.Lookup("https://a.io/x"));
        Assert.Single(_asked);
        Assert.Equal(0, changed);
        Assert.Equal(0, store.Version);
    }

    [Fact]
    public async Task Two_asks_run_at_once_and_one_redraw_comes_when_all_are_in()
    {
        var store = Store();
        var changed = 0;
        store.Changed += () => changed++;
        foreach (var u in new[] { "https://a.io/1", "https://a.io/2", "https://a.io/3" })
        {
            store.Lookup(u);
        }
        Assert.Equal(["https://a.io/1", "https://a.io/2"], _asked); // the third waits
        _asks["https://a.io/1"].SetResult(new LinkPreviewReply(true, "https://a.io/1", new LinkPreview("One", "a.io")));
        await Settle(store, () => _asked.Count == 3);
        Assert.Equal(0, changed); // still asking
        _asks["https://a.io/2"].SetResult(new LinkPreviewReply(true, "https://a.io/2"));
        _asks["https://a.io/3"].SetResult(new LinkPreviewReply(true, "https://a.io/3", new LinkPreview("Three", "a.io")));
        await Settle(store, () => changed == 1);
        await Task.Delay(20);
        Assert.Equal(1, changed);
        Assert.Equal(2, store.Version);
    }

    [Fact]
    public async Task A_service_without_previews_stops_all_asking()
    {
        var store = Store();
        store.Lookup("https://a.io/1");
        _asks["https://a.io/1"].SetResult(new LinkPreviewReply(false));
        await Settle(store, () => store.Unsupported);
        Assert.Null(store.Lookup("https://a.io/2"));
        Assert.Single(_asked);
    }

    [Fact]
    public async Task Ask_later_and_no_service_are_asked_again_after_two_minutes()
    {
        var store = Store();
        store.Lookup("https://a.io/1");
        store.Lookup("https://a.io/2");
        _asks["https://a.io/1"].SetResult(new LinkPreviewReply(true, "https://a.io/1", null, Later: true)); // backend offline
        _asks["https://a.io/2"].SetResult(null); // no service
        // L80(7): wait until both answers are taken in (in flight back to 0, under the store's lock), not a fixed delay:
        // on a busy PC the 20 ms wait raced the answering thread.
        await Settle(store, () => store.Asked == 2 && store.InFlight == 0);
        store.Lookup("https://a.io/1");
        store.Lookup("https://a.io/2");
        Assert.Equal(2, _asked.Count); // not yet

        _now += LinkPreviewStore.RetryAfter;
        store.Lookup("https://a.io/1");
        store.Lookup("https://a.io/2");
        Assert.Equal(4, _asked.Count);
    }

    [Fact]
    public void Addresses_that_may_not_be_asked_about_never_go_to_the_service()
    {
        var store = Store();
        foreach (var u in new[] { "mailto:a@b.co", "file:///c:/x", "", "javascript:alert(1)" })
        {
            Assert.Null(store.Lookup(u));
        }
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_failing_pipe_is_like_no_service()
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        LinkPreviewStore store;
        try
        {
            store = new LinkPreviewStore(_ => throw new IOException("pipe broke"), () => _now);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        Assert.Null(store.Lookup("https://a.io/1"));
        await Task.Delay(20);
        Assert.Null(store.Lookup("https://a.io/1")); // waits for the retry, no crash
        Assert.Equal(1, store.Asked);
        Assert.False(store.Unsupported);
    }
}
