using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// What a piece of a chat bubble is: plain words, an "@Name", a link, email address or phone number, and (v1.7, CHAT-03,
/// <see cref="SmartBubbles"/>) a sign-in code or a street address.
/// </summary>
public enum BubbleSegKind
{
    Text,
    Mention,
    Url,
    Email,
    Phone,
    Otp,
    Address,
}

/// <summary>
/// One piece of a chat bubble's text. <paramref name="Target"/>: what opening it does (a link or <c>mailto:</c>), the
/// digits of a phone number or sign-in code, or the name an "@Name" points at; empty for plain words.
/// <paramref name="Chipped"/> (v1.7, CHAT-03, DECISIONS L44): a chip or box under the words carries this token's Copy, so
/// the words show it in the link colour without the small inline Copy button.
/// </summary>
public sealed record BubbleSeg(BubbleSegKind Kind, string Text, string Target = "", bool Chipped = false)
{
    /// <summary>A link, email address, phone number, sign-in code or address: drawn in the link colour, with a Copy (CHAT-01).</summary>
    public bool IsToken => Kind is BubbleSegKind.Url or BubbleSegKind.Email or BubbleSegKind.Phone or BubbleSegKind.Otp or BubbleSegKind.Address;

    /// <summary>
    /// What the Copy button next to a token puts on the clipboard: the link, email or street address as written, the
    /// digits of a phone number or a sign-in code.
    /// </summary>
    public string CopyValue => Kind is BubbleSegKind.Phone or BubbleSegKind.Otp ? Target : Text;

    /// <summary>The words of the Copy button's tooltip and Narrator name.</summary>
    public string CopyLabel => Kind switch
    {
        BubbleSegKind.Url => "Copy link",
        BubbleSegKind.Email => "Copy email address",
        BubbleSegKind.Otp => "Copy code",
        BubbleSegKind.Address => "Copy address",
        _ => "Copy number",
    };
}

/// <summary>
/// v1.6 (CHAT-01) · splits a chat bubble's text into the pieces the selectable bubble draws: the "@Name" mentions of
/// <see cref="Mentions.Find"/> and the links, emails and phone numbers of <see cref="ChatLinks.Tokens"/>, merged into
/// one ordered list that covers every character exactly once. A mention inside a link stays part of the link. Pure.
/// </summary>
public static class BubbleSegments
{
    public static IReadOnlyList<BubbleSeg> Segments(string? body, IEnumerable<string?>? mentionNames = null)
    {
        var segs = new List<BubbleSeg>();
        if (string.IsNullOrEmpty(body))
        {
            return segs;
        }
        // Where each link token sits (the tokens round-trip the text, so their lengths add up to positions).
        var tokens = new List<(int Start, ChatLinkToken Token)>();
        var pos = 0;
        foreach (var t in ChatLinks.Tokens(body))
        {
            tokens.Add((pos, t));
            pos += t.Text.Length;
        }
        var links = tokens.Where(x => x.Token.Kind != ChatLinkKind.Text).Select(x => (x.Start, End: x.Start + x.Token.Text.Length)).ToList();
        var mentions = mentionNames is null
            ? []
            : Mentions.Find(body, mentionNames).Where(m => !links.Any(l => m.Start < l.End && l.Start < m.Start + m.Length)).ToList();

        foreach (var (start, token) in tokens)
        {
            if (token.Kind != ChatLinkKind.Text)
            {
                segs.Add(new BubbleSeg(token.Kind switch
                {
                    ChatLinkKind.Url => BubbleSegKind.Url,
                    ChatLinkKind.Email => BubbleSegKind.Email,
                    _ => BubbleSegKind.Phone,
                }, token.Text, token.Target));
                continue;
            }
            // Plain text: cut out the mentions that fall inside it.
            var end = start + token.Text.Length;
            var at = start;
            foreach (var m in mentions.Where(m => m.Start >= start && m.Start + m.Length <= end))
            {
                if (m.Start > at)
                {
                    segs.Add(new BubbleSeg(BubbleSegKind.Text, body[at..m.Start]));
                }
                segs.Add(new BubbleSeg(BubbleSegKind.Mention, body.Substring(m.Start, m.Length), m.Name));
                at = m.Start + m.Length;
            }
            if (end > at)
            {
                segs.Add(new BubbleSeg(BubbleSegKind.Text, body[at..end]));
            }
        }
        return segs;
    }
}
