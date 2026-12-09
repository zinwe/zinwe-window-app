using System.Net;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// v1.7 (CHAT-03) · link preview cards: the answer's rules, the backend call (D9, GET /api/chat/preview/?url=), the
/// service's cache and the pipe's "preview" request. Only a 200 with a title and a site is a card; anything else keeps
/// the plain link, and a 401 on this optional route never means "this PC was removed".
/// </summary>
public sealed class LinkPreviewTests
{
    private const string Url = "https://lumen.in/launch-checklist?x=1&y=two words";
    private readonly FakeBackend _backend = new();

    // ---- The answer ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_card_needs_a_title_and_a_site_and_only_an_https_icon_is_kept()
    {
        Assert.Equal(new LinkPreview("Lumen launch checklist", "lumen.in", "https://lumen.in/i.png"),
            LinkPreviews.Parse("""{"title": " Lumen launch checklist ", "site": "lumen.in", "icon": "https://lumen.in/i.png", "extra": 1}"""));
        Assert.Equal("", LinkPreviews.Parse("""{"title": "T", "site": "s", "icon": "http://lumen.in/i.png"}""")!.Icon);
        Assert.Equal("", LinkPreviews.Parse("""{"title": "T", "site": "s", "icon": "data:image/png;base64,AAAA"}""")!.Icon);
        Assert.Null(LinkPreviews.Parse("""{"title": "", "site": "lumen.in"}"""));
        Assert.Null(LinkPreviews.Parse("""{"title": "T"}"""));
        Assert.Null(LinkPreviews.Parse("""{"title": 5, "site": "s"}"""));
        Assert.Null(LinkPreviews.Parse("""["title", "site"]"""));
        Assert.Null(LinkPreviews.Parse("<html>not json</html>"));
        Assert.Null(LinkPreviews.Parse(""));
        var longOne = LinkPreviews.Parse($$"""{"title": "{{new string('t', 500)}}", "site": "{{new string('s', 500)}}"}""")!;
        Assert.Equal((200, 120), (longOne.Title.Length, longOne.Site.Length));
    }

    [Theory]
    [InlineData("https://zinwe.io/plans", true)]
    [InlineData("http://example.com", true)]
    [InlineData("mailto:asha@acme.in", false)]
    [InlineData("file:///c:/windows/win.ini", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("ftp://example.com/x", false)]
    [InlineData("/api/chat/", false)]
    [InlineData("https://user:pass@example.com/", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_plain_web_addresses_are_ever_asked_about(string? url, bool asked) =>
        Assert.Equal(asked, LinkPreviews.IsPreviewable(url));

    [Theory]
    [InlineData("http://localhost/admin")]
    [InlineData("http://127.0.0.1:8000/x")]
    [InlineData("http://10.0.0.5/a")]
    [InlineData("http://172.16.4.2/")]
    [InlineData("http://172.31.255.1/")]
    [InlineData("http://192.168.1.1/router")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[::ffff:192.168.1.1]/")]
    [InlineData("http://payroll/?token=abc")]
    [InlineData("http://payroll.corp/report")]
    [InlineData("https://nas.local/share")]
    [InlineData("https://wiki.internal/page")]
    [InlineData("https://printer.lan/")]
    [InlineData("https://hr.intranet/x")]
    [InlineData("https://router.home/")]
    [InlineData("https://box.localdomain/")]
    public void Addresses_of_this_pc_or_the_office_network_never_leave_the_pc(string url) =>
        Assert.False(LinkPreviews.IsPreviewable(url));

    [Theory]
    [InlineData("https://example.com/cb?token=abc", false)]
    [InlineData("https://example.com/?access_token=x&y=1", false)]
    [InlineData("https://example.com/app#access_token=x", false)]
    [InlineData("https://example.com/cb?code=4/0AX", false)]
    [InlineData("https://x.io/?api_key=1", false)]
    [InlineData("https://x.io/?apiKey=1", false)]
    [InlineData("https://x.io/reset?password=hunter2", false)]
    [InlineData("https://bucket.s3.amazonaws.com/f.pdf?X-Amz-Signature=aa&X-Amz-Credential=bb", false)]
    [InlineData("https://x.io/?sig=abc", false)]
    [InlineData("https://x.io/?sessionid=abc", false)]
    [InlineData("https://example.com/?q=token", true)] // a value, not a name
    [InlineData("https://example.com/?page=2&sort=new", true)]
    [InlineData("https://example.com/docs#section-2", true)]
    [InlineData("https://example.com/?token=", true)] // nothing in it
    [InlineData("https://8.8.8.8/", true)]
    [InlineData("https://[2606:4700:4700::1111]/", true)]
    [InlineData("https://www.bücher.example/a", true)]
    public void An_address_with_a_secret_in_its_query_is_never_asked_about(string url, bool asked) =>
        Assert.Equal(asked, LinkPreviews.IsPreviewable(url));

    [Fact]
    public void A_very_long_address_is_never_asked_about() =>
        Assert.False(LinkPreviews.IsPreviewable("https://example.com/" + new string('a', LinkPreviews.MaxUrlLength)));

    // ---- The backend call ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_backend_is_asked_with_the_device_token_and_the_address_escaped()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """{"title": "Lumen launch checklist", "site": "lumen.in"}""");
        var card = await _backend.Client().GetLinkPreviewAsync("tok-1", Url, CancellationToken.None);
        Assert.Equal(new LinkPreview("Lumen launch checklist", "lumen.in"), card);
        var seen = Assert.Single(_backend.Requests);
        Assert.Equal((HttpMethod.Get, "/api/chat/preview/", "Device", "tok-1"), (seen.Method, seen.Path, seen.AuthScheme, seen.AuthParameter));
        Assert.Equal("?url=" + Uri.EscapeDataString(Url), seen.Query);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task Any_other_answer_is_no_card_and_a_401_is_not_a_removal(HttpStatusCode status)
    {
        _backend.Respond = _ => FakeBackend.Json(status, """{"title": "T", "site": "s"}""");
        Assert.Null(await _backend.Client().GetLinkPreviewAsync("tok", Url, CancellationToken.None)); // no DeviceRejectedException
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Busy_or_broken_backends_throw_so_the_address_is_asked_again_later(HttpStatusCode status)
    {
        _backend.Respond = _ => FakeBackend.Json(status, "{}");
        await Assert.ThrowsAsync<HttpRequestException>(() => _backend.Client().GetLinkPreviewAsync("tok", Url, CancellationToken.None));
    }

    [Fact]
    public async Task An_oversized_answer_is_no_card()
    {
        var huge = $$"""{"title": "T", "site": "s", "pad": "{{new string('x', BackendClient.MaxPreviewBytes)}}"}""";
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, huge);
        Assert.Null(await _backend.Client().GetLinkPreviewAsync("tok", Url, CancellationToken.None));
    }

    [Fact]
    public async Task An_answer_without_a_length_is_read_no_further_than_the_cap()
    {
        var endless = new CountingStream(BackendClient.MaxPreviewBytes * 16);
        _backend.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endless) };
        Assert.Null(await _backend.Client().GetLinkPreviewAsync("tok", Url, CancellationToken.None));
        Assert.True(endless.Consumed <= BackendClient.MaxPreviewBytes + 1, $"{endless.Consumed} bytes read");

        var body = """{"title": "Lumen launch checklist", "site": "lumen.in"}"""u8.ToArray();
        _backend.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CountingStream(body)) };
        Assert.Equal(new LinkPreview("Lumen launch checklist", "lumen.in"), await _backend.Client().GetLinkPreviewAsync("tok", Url, CancellationToken.None));
    }

    /// <summary>A body with no length (not seekable), handed out in small pieces, counting what was read.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly byte[]? _bytes;
        private readonly long _length;
        private long _at;

        public CountingStream(long length) => _length = length;

        public CountingStream(byte[] bytes)
        {
            _bytes = bytes;
            _length = bytes.Length;
        }

        public long Consumed => _at;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(Math.Min(count, 4096), _length - _at);
            for (var i = 0; i < n; i++)
            {
                buffer[offset + i] = _bytes is null ? (byte)'x' : _bytes[_at + i];
            }
            _at += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- The service's cache ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_card_and_a_no_card_are_remembered_so_the_backend_is_asked_once()
    {
        _backend.Respond = r => r.Query!.Contains("found", StringComparison.Ordinal)
            ? FakeBackend.Json(HttpStatusCode.OK, """{"title": "Found", "site": "a.io"}""")
            : FakeBackend.Json(HttpStatusCode.NotFound, "{}");
        var source = new LinkPreviewSource(_backend.Client(), () => "tok");
        for (var i = 0; i < 3; i++)
        {
            var found = await source.AskAsync("https://a.io/found", CancellationToken.None);
            Assert.Equal((true, "Found", false), (found.Supported, found.Preview?.Title, found.Later));
            var none = await source.AskAsync("https://a.io/none", CancellationToken.None);
            Assert.Equal((true, null, false), (none.Supported, none.Preview, none.Later));
        }
        Assert.Equal(2, _backend.Requests.Count);
        Assert.Equal(2, source.Cached);
    }

    [Fact]
    public async Task Without_a_token_or_a_network_nothing_is_remembered_and_the_tray_asks_later()
    {
        string? token = null;
        var source = new LinkPreviewSource(_backend.Client(), () => token);
        var notConnected = await source.AskAsync(Url, CancellationToken.None);
        Assert.Equal((true, null, true), (notConnected.Supported, notConnected.Preview, notConnected.Later));
        Assert.Empty(_backend.Requests); // not connected: the backend isn't asked

        token = "tok";
        _backend.Respond = _ => throw new HttpRequestException("offline");
        Assert.True((await source.AskAsync(Url, CancellationToken.None)).Later);
        Assert.Equal(0, source.Cached);

        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.OK, """{"title": "Back", "site": "lumen.in"}""");
        Assert.Equal("Back", (await source.AskAsync(Url, CancellationToken.None)).Preview?.Title);
        Assert.Equal(2, _backend.Requests.Count);
    }

    [Fact]
    public async Task Addresses_that_may_not_be_asked_about_never_reach_the_backend()
    {
        var source = new LinkPreviewSource(_backend.Client(), () => "tok");
        foreach (var url in new[] { "file:///c:/x", "mailto:a@b.co", "", null })
        {
            var reply = await source.AskAsync(url, CancellationToken.None);
            Assert.Equal((true, null, false), (reply.Supported, reply.Preview, reply.Later));
        }
        Assert.Empty(_backend.Requests);
    }

    [Fact]
    public async Task Two_asks_at_once_share_one_backend_call()
    {
        using var gate = new ManualResetEventSlim();
        _backend.Respond = _ =>
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            return FakeBackend.Json(HttpStatusCode.OK, """{"title": "Once", "site": "a.io"}""");
        };
        var source = new LinkPreviewSource(_backend.Client(), () => "tok");
        var a = source.AskAsync(Url, CancellationToken.None);
        var b = source.AskAsync(Url, CancellationToken.None);
        await Task.Delay(100);
        gate.Set();
        var replies = await Task.WhenAll(a, b);
        Assert.All(replies, r => Assert.Equal("Once", r.Preview?.Title));
        Assert.Single(_backend.Requests);
    }

    [Fact]
    public async Task The_cache_keeps_the_newest_answers()
    {
        _backend.Respond = _ => FakeBackend.Json(HttpStatusCode.NotFound, "{}");
        var source = new LinkPreviewSource(_backend.Client(), () => "tok");
        for (var i = 0; i < LinkPreviewSource.MaxCached + 5; i++)
        {
            await source.AskAsync($"https://a.io/{i}", CancellationToken.None);
        }
        Assert.Equal(LinkPreviewSource.MaxCached, source.Cached);
    }

    // ---- The pipe --------------------------------------------------------------------------------------------------

    [Fact]
    public void The_preview_request_and_reply_round_trip_and_an_older_service_reads_as_unsupported()
    {
        var request = new PipeProtocol.Request(PipeProtocol.RequestTypes.Preview, Url: Url);
        var line = PipeProtocol.Serialize(request);
        Assert.Contains("\"type\":\"preview\"", line);
        Assert.Contains("\"url\":", line);
        Assert.Equal(request, PipeProtocol.DeserializeRequest(line));

        var reply = new LinkPreviewReply(true, Url, new LinkPreview("T", "lumen.in"));
        Assert.Equal(reply, AgentPipeClient.ParsePreview(PipeProtocol.Serialize(reply)));
        Assert.Equal(new LinkPreviewReply(true, Url, null, true), AgentPipeClient.ParsePreview(PipeProtocol.Serialize(new LinkPreviewReply(true, Url, null, true))));

        // A service from before v1.7 answers "not supported": no previews, the tray stops asking.
        Assert.False(AgentPipeClient.ParsePreview(PipeProtocol.Serialize(PipeProtocol.NotSupported))!.Supported);
        Assert.Null(AgentPipeClient.ParsePreview(null)); // no service: ask again later
        Assert.Null(AgentPipeClient.ParsePreview("{oops"));
    }

    [Fact]
    public void An_older_tray_request_without_a_url_still_reads()
    {
        var old = PipeProtocol.DeserializeRequest("""{"type":"files","focus":null}""");
        Assert.Equal((PipeProtocol.RequestTypes.Files, (string?)null), (old!.Type, old.Url));
    }
}
