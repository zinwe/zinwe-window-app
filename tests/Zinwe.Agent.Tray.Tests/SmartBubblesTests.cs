using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 (CHAT-03) · the smart-bubble classifier (pure): which kinds a line holds, which chips it gets (WinChat board,
/// DECISIONS L44), the four-chip limit, the link card only with the server's preview, and that every kind degrades to
/// text: the words of the line always stay, in order.
/// </summary>
public sealed class SmartBubblesTests
{
    private static readonly LinkPreview Lumen = new("Lumen launch checklist", "lumen.in");

    private static string Words(SmartParts p) => string.Concat(p.Segs.Select(s => s.Text));

    private static IEnumerable<string> Labels(SmartParts p) => p.Chips.Select(c => c.Label);

    // ---- The board's lines ------------------------------------------------------------------------------------------

    [Fact]
    public void A_sign_in_code_gets_its_box_and_no_chip()
    {
        var p = SmartBubbles.Of("To see it on staging, sign in with the one-time code 482913.");
        Assert.Equal("482913", p.Otp);
        var code = Assert.Single(p.Segs, s => s.Kind == BubbleSegKind.Otp);
        Assert.Equal(("482913", "482913", true), (code.Text, code.CopyValue, code.Chipped));
        Assert.Empty(p.Chips);
        Assert.False(p.IsPlain);
        Assert.Equal("To see it on staging, sign in with the one-time code 482913.", Words(p));
    }

    [Fact]
    public void A_number_and_an_email_get_copy_number_write_email_and_copy_email()
    {
        var p = SmartBubbles.Of("I’m in. For the print files call Meera on +91 98450 22017 or write to meera@inkworks.in.");
        Assert.Equal(["Copy number", "Write email", "Copy email"], Labels(p));
        Assert.Equal(("+919845022017", SmartChipAct.Copy), (p.Chips[0].Value, p.Chips[0].Act));
        Assert.Equal(("mailto:meera@inkworks.in", SmartChipAct.Open), (p.Chips[1].Value, p.Chips[1].Act));
        Assert.Equal(("meera@inkworks.in", SmartChipAct.Copy), (p.Chips[2].Value, p.Chips[2].Act));
        Assert.Equal("Copy number +91 98450 22017", p.Chips[0].Aria);
        Assert.All(p.Segs.Where(s => s.Kind is BubbleSegKind.Phone or BubbleSegKind.Email), s => Assert.True(s.Chipped)); // no inline Copy
    }

    [Fact]
    public void An_address_gets_open_map_and_copy_address()
    {
        const string line = "Brightway moved Monday’s review to their office: 4th Floor, Prestige Tower, MG Road, Bengaluru 560001.";
        var p = SmartBubbles.Of(line);
        var address = Assert.Single(p.Segs, s => s.Kind == BubbleSegKind.Address);
        Assert.Equal("4th Floor, Prestige Tower, MG Road, Bengaluru 560001", address.Text);
        Assert.Equal(["Open map", "Copy address"], Labels(p));
        Assert.Equal(SmartBubbles.MapsSearch + Uri.EscapeDataString(address.Text), p.Chips[0].Value);
        Assert.StartsWith("https://www.google.com/maps/search/?api=1&query=4th%20Floor", p.Chips[0].Value, StringComparison.Ordinal);
        Assert.Equal(SmartChipAct.Open, p.Chips[0].Act);
        Assert.Equal(address.Text, p.Chips[1].Value);
        Assert.Null(p.Otp); // "560001" is the postal code, not a sign-in code
        Assert.Equal(line, Words(p));
    }

    [Fact]
    public void A_link_gets_its_card_and_copy_link_only_when_the_server_gave_a_preview()
    {
        const string line = "The launch steps are on https://lumen.in/launch-checklist. Have a look?";
        var asked = new List<string>();
        var with = SmartBubbles.Of(line, preview: url =>
        {
            asked.Add(url);
            return Lumen;
        });
        Assert.Equal(["https://lumen.in/launch-checklist"], asked);
        Assert.Equal(new SmartLink("https://lumen.in/launch-checklist", Lumen), with.Link);
        Assert.Equal(["Copy link"], Labels(with));
        Assert.True(Assert.Single(with.Segs, s => s.Kind == BubbleSegKind.Url).Chipped);

        // No card (none yet, a 404, an older backend): the plain link with its v1.6 inline Copy, exactly as before.
        var without = SmartBubbles.Of(line, preview: _ => null);
        Assert.Null(without.Link);
        Assert.Empty(without.Chips);
        Assert.True(without.IsPlain);
        Assert.False(Assert.Single(without.Segs, s => s.Kind == BubbleSegKind.Url).Chipped);
        Assert.Equal("https://lumen.in/launch-checklist", without.PreviewUrl);
        Assert.Equal(BubbleSegments.Segments(line).Select(s => (s.Kind, s.Text)), without.Segs.Select(s => (s.Kind, s.Text)));
    }

    [Fact]
    public void A_www_link_is_asked_as_https_and_a_mail_link_never()
    {
        Assert.Equal("https://www.zinwe.io/plans", SmartBubbles.Of("see www.zinwe.io/plans").PreviewUrl);
        Assert.Null(SmartBubbles.Of("mail a@b.co").PreviewUrl);
    }

    [Fact]
    public void A_fenced_code_block_comes_out_of_the_words_into_its_box()
    {
        var p = SmartBubbles.Of("Looks good. The headline style from the build:\n```css\n.hero h1 {\n  font-size: 56px;\n}\n```");
        Assert.Equal(new SmartCode("CSS", ".hero h1 {\n  font-size: 56px;\n}"), p.Code);
        Assert.Equal("Looks good. The headline style from the build:", Words(p));
        Assert.Contains("```css", p.Body, StringComparison.Ordinal); // Copy with no selection still takes the line as sent

        var only = SmartBubbles.Of("```\nnpm run build\n```");
        Assert.Equal(new SmartCode("Code", "npm run build"), only.Code);
        Assert.Empty(only.Segs);
    }

    [Theory]
    [InlineData("``` ```")]
    [InlineData("an unclosed ```fence")]
    [InlineData("plain words, nothing smart")]
    public void Nothing_smart_degrades_to_the_v16_bubble(string line)
    {
        var p = SmartBubbles.Of(line);
        Assert.True(p.IsPlain);
        Assert.Null(p.Code);
        Assert.Equal(line, Words(p));
    }

    [Theory]
    [InlineData("To see it on staging, sign in with the one-time code 482913.")]
    [InlineData("I’m in. For the print files call Meera on +91 98450 22017 or write to meera@inkworks.in.")]
    [InlineData("Brightway moved Monday’s review to their office: 4th Floor, Prestige Tower, MG Road, Bengaluru 560001.")]
    [InlineData("@Priya Nair your OTP is 1234, call 98204 11573 or see https://zinwe.io/x")]
    [InlineData("Meet at 14 MG Road, Indiranagar, Bengaluru. Bring hr@kitecrest.in's letter")]
    public void Every_kind_keeps_the_words_in_order(string line) =>
        Assert.Equal(line, Words(SmartBubbles.Of(line, ["Priya Nair"], _ => Lumen)));

    // ---- Collisions and limits ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Your OTP is 123456", "123456")]
    [InlineData("verification code: 482 913", "482913")]
    [InlineData("PIN 4821 for the door", "4821")]
    [InlineData("code 98204 11573", null)] // a phone number, not a code
    [InlineData("see https://zinwe.io/code/123456", null)] // inside a link
    [InlineData("the code has 2 bugs", null)]
    [InlineData("order 123456 shipped", null)] // no code word
    [InlineData("code 123456789", null)] // too long for a code
    public void A_sign_in_code_needs_its_word_and_never_takes_a_number_or_a_link(string line, string? otp) =>
        Assert.Equal(otp, SmartBubbles.Of(line).Otp);

    [Fact]
    public void A_number_and_a_code_in_one_line_each_get_their_part()
    {
        var p = SmartBubbles.Of("Call 98204 11573, code 4821");
        Assert.Equal("4821", p.Otp);
        Assert.Equal(["Copy number"], Labels(p));
    }

    [Theory]
    [InlineData("3 tasks on the way, 2 done, 1 left")]
    [InlineData("I walked 5 km on the road today")]
    [InlineData("12 Baker Street")]
    public void Ordinary_sentences_are_not_addresses(string line) =>
        Assert.DoesNotContain(SmartBubbles.Of(line).Segs, s => s.Kind == BubbleSegKind.Address);

    [Fact]
    public void An_address_without_a_postal_code_needs_two_commas_and_a_place()
    {
        var p = SmartBubbles.Of("Meet at 14 MG Road, Indiranagar, Bengaluru. Bring the files");
        Assert.Equal("14 MG Road, Indiranagar, Bengaluru", Assert.Single(p.Segs, s => s.Kind == BubbleSegKind.Address).Text);
    }

    [Fact]
    public void At_most_four_chips_and_the_rest_keep_their_inline_copy()
    {
        var p = SmartBubbles.Of("Call 9820411573 or 9820411574, mail a@b.co or c@d.co");
        Assert.Equal(["Copy number", "Copy number", "Write email", "Copy email"], Labels(p));
        var late = p.Segs.Single(s => s.Kind == BubbleSegKind.Email && s.Text == "c@d.co");
        Assert.False(late.Chipped); // drawn with the v1.6 Copy button
        Assert.Equal("Copy email address", late.CopyLabel);
    }

    [Fact]
    public void The_same_number_twice_gets_one_chip()
    {
        var p = SmartBubbles.Of("Call 98204 11573. Again: 98204 11573");
        Assert.Equal(["Copy number"], Labels(p));
        Assert.All(p.Segs.Where(s => s.Kind == BubbleSegKind.Phone), s => Assert.True(s.Chipped));
    }

    [Fact]
    public void Mentions_stay_bold_names_next_to_the_smart_parts()
    {
        var p = SmartBubbles.Of("@Priya Nair the code is 7781", ["Priya Nair"]);
        Assert.Equal([BubbleSegKind.Mention, BubbleSegKind.Text, BubbleSegKind.Otp], p.Segs.Select(s => s.Kind));
    }

    [Theory]
    [InlineData("", "Code")]
    [InlineData("css", "CSS")]
    [InlineData("json", "JSON")]
    [InlineData("python", "Python")]
    [InlineData("cs", "C#")]
    [InlineData("cpp", "C++")]
    public void Code_block_headers_name_the_language(string lang, string label) => Assert.Equal(label, SmartBubbles.LangLabel(lang));

    [Theory]
    [InlineData("https://www.google.com/maps/search/?api=1&query=MG%20Road", true)]
    [InlineData("http://example.com", true)]
    [InlineData("mailto:meera@inkworks.in", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///c:/windows/system32/calc.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("", false)]
    public void Only_web_links_and_email_ever_open_outside_the_app(string target, bool opens) =>
        Assert.Equal(opens, ChatLinks.CanOpen(target));

    // ---- Long threads ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(10, 0, 0)]
    [InlineData(ThreadWindow.Lines, 0, 0)]
    [InlineData(500, 0, 500 - ThreadWindow.Lines)]
    [InlineData(500, 1, 500 - 2 * ThreadWindow.Lines)]
    [InlineData(500, 500 / ThreadWindow.Lines, 0)]
    [InlineData(500, -1, 500 - ThreadWindow.Lines)]
    public void Long_threads_draw_their_newest_window(int total, int pages, int start) =>
        Assert.Equal(start, ThreadWindow.Start(total, pages));

    [Theory]
    [InlineData(500, 499, 0)]
    [InlineData(500, 500 - ThreadWindow.Lines, 0)]
    [InlineData(500, 500 - ThreadWindow.Lines - 1, 1)]
    [InlineData(500, 0, 499 / ThreadWindow.Lines)]
    [InlineData(500, 600, 0)]
    public void A_quoted_line_far_back_says_how_many_windows_to_draw(int total, int index, int pages)
    {
        Assert.Equal(pages, ThreadWindow.PagesFor(total, index));
        if (index < total)
        {
            Assert.True(ThreadWindow.Start(total, pages) <= index);
        }
    }
}
