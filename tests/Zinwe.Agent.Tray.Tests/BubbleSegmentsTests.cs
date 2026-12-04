using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>v1.6 (CHAT-01): the pieces a selectable chat bubble draws, from mentions and links merged.</summary>
public sealed class BubbleSegmentsTests
{
    private static readonly string[] Names = ["Priya Nair", "Emily Carter"];

    private static IReadOnlyList<BubbleSeg> Segs(string body, IEnumerable<string>? names = null) =>
        BubbleSegments.Segments(body, names ?? Names);

    [Theory]
    [InlineData("Thanks @Priya Nair, see https://zinwe.io/plans. Call +91 98204 11573 or mail hr@kitecrest.in!")]
    [InlineData("@Emily www.example.com/@Priya @Unknown text")]
    [InlineData("Line one\nline two @Priya")]
    [InlineData("no specials at all")]
    [InlineData("@")]
    public void Every_character_is_covered_exactly_once_in_order(string body)
    {
        Assert.Equal(body, string.Concat(Segs(body).Select(s => s.Text)));
    }

    [Fact]
    public void Mentions_and_links_come_out_in_order_with_their_kinds()
    {
        var segs = Segs("Thanks @Priya Nair, see https://zinwe.io/plans. Call +91 98204 11573 or mail hr@kitecrest.in!");
        Assert.Equal(
            [BubbleSegKind.Text, BubbleSegKind.Mention, BubbleSegKind.Text, BubbleSegKind.Url, BubbleSegKind.Text, BubbleSegKind.Phone,
             BubbleSegKind.Text, BubbleSegKind.Email, BubbleSegKind.Text],
            segs.Select(s => s.Kind));
        Assert.Equal("@Priya Nair", segs[1].Text);
        Assert.Equal("Priya Nair", segs[1].Target);
        Assert.Equal("https://zinwe.io/plans", segs[3].Text);
        Assert.Equal("+919820411573", segs[5].CopyValue); // a number is copied as digits
        Assert.Equal("hr@kitecrest.in", segs[7].CopyValue); // an address as written (not mailto:)
        Assert.Equal(("Copy link", "Copy number", "Copy email address"), (segs[3].CopyLabel, segs[5].CopyLabel, segs[7].CopyLabel));
    }

    [Fact]
    public void A_mention_inside_a_link_stays_part_of_the_link()
    {
        var segs = Segs("see www.example.com/@Priya now");
        Assert.DoesNotContain(segs, s => s.Kind == BubbleSegKind.Mention);
        Assert.Contains(segs, s => s.Kind == BubbleSegKind.Url && s.Text == "www.example.com/@Priya");
    }

    [Fact]
    public void An_email_next_to_punctuation_keeps_the_punctuation_as_text()
    {
        var segs = Segs("Send it to (hr@kitecrest.in).");
        Assert.Equal(["Send it to (", "hr@kitecrest.in", ")."], segs.Select(s => s.Text));
        Assert.Equal(BubbleSegKind.Email, segs[1].Kind);
        Assert.DoesNotContain(segs, s => s.Kind == BubbleSegKind.Mention); // "@kitecrest" is not a mention
    }

    [Fact]
    public void An_empty_body_has_no_pieces_and_no_names_means_no_mentions()
    {
        Assert.Empty(BubbleSegments.Segments("", Names));
        Assert.Empty(BubbleSegments.Segments(null, Names));
        Assert.DoesNotContain(BubbleSegments.Segments("Hi @Priya", null), s => s.Kind == BubbleSegKind.Mention);
    }

    [Fact]
    public void Only_links_emails_and_phones_are_tokens()
    {
        var segs = Segs("@Priya https://a.io 9810000000 a@b.co plain");
        Assert.Equal([false, false, true, false, true, false, true, false], segs.Select(s => s.IsToken));
    }
}
