using System.Text.RegularExpressions;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>What a chip under a smart bubble does: copy its value, or open it (a map or a new email) outside the app.</summary>
public enum SmartChipAct
{
    Copy,
    Open,
}

/// <summary>
/// One chip under a bubble (WinChat board, <c>.z7-chip</c>): its words, what it copies or opens, its Narrator name and
/// its 24-unit icon.
/// </summary>
public sealed record SmartChip(string Label, string Value, string Aria, SmartChipAct Act, string Icon);

/// <summary>A fenced code block (```lang … ```): the language shown in its header ("Code" when none) and the code.</summary>
public sealed record SmartCode(string Lang, string Text);

/// <summary>A link with the server's preview card (title, site).</summary>
public sealed record SmartLink(string Url, LinkPreview Preview);

/// <summary>
/// v1.7 (CHAT-03) · a chat line read for its smart parts. <see cref="Segs"/> = the words drawn (a fenced code block taken
/// out), <see cref="Code"/> / <see cref="Link"/> / <see cref="Otp"/> = the boxes under them, <see cref="Chips"/> = the chips
/// last. <see cref="Body"/> stays the message as sent: what Copy with no selection takes, and what an older app shows.
/// </summary>
public sealed record SmartParts(
    string Body,
    IReadOnlyList<BubbleSeg> Segs,
    SmartCode? Code,
    SmartLink? Link,
    string? Otp,
    IReadOnlyList<SmartChip> Chips,
    string? PreviewUrl)
{
    /// <summary>Nothing under the words: the bubble is exactly the v1.6 one.</summary>
    public bool IsPlain => Code is null && Link is null && Otp is null && Chips.Count == 0;
}

/// <summary>
/// v1.7 (CHAT-03) · the smart-bubble classifier (pure; tested). The same kinds as the web (zinwe-frontend
/// <c>src/dashboard/chat/classify.ts</c>): links (a preview card only when the server gave one), phone numbers, email
/// addresses, sign-in codes (OTP), street addresses, fenced code blocks and "@Name" mentions. The chips follow the
/// WinChat board and DECISIONS L44: a phone gets "Copy number"; an email "Write email" + "Copy email"; an address
/// "Open map" (Google Maps in the browser) + "Copy address"; a link with a card "Copy link"; a sign-in code its own box
/// with "Copy code"; a code block a header with "Copy". At most four chips a bubble: a token past that keeps the v1.6
/// inline Copy button. Every kind degrades to text: the words always stay in the bubble, and a link without a card stays
/// a plain link with its inline Copy.
/// </summary>
public static partial class SmartBubbles
{
    /// <summary>At most this many chips under one bubble (a link card's "Copy link" always comes with its card).</summary>
    public const int MaxChips = 4;

    /// <summary>Google Maps' search address (L44: "Open map" opens it in the default browser).</summary>
    public const string MapsSearch = "https://www.google.com/maps/search/?api=1&query=";

    // The board's chip icons (24-unit, stroked).
    public const string IcoCopy = "M10 9h9a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-9a1 1 0 0 1-1-1v-9a1 1 0 0 1 1-1zM15 9V5a1 1 0 0 0-1-1H5a1 1 0 0 0-1 1v9a1 1 0 0 0 1 1h4";
    public const string IcoMail = "M4 6h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1zM3.5 7.5l8.5 6 8.5-6";
    public const string IcoPin = "M12 21s-7-6.2-7-11a7 7 0 0 1 14 0c0 4.8-7 11-7 11zM12 12.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z";
    public const string IcoOpen = "M14 5h5v5M19 5l-8 8M11 7H6a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h10a1 1 0 0 0 1-1v-5";

    /// <summary>```lang, then the code, then ``` (the first block in a line).</summary>
    [GeneratedRegex(@"```([A-Za-z0-9_+#.-]{0,20})[ \t]*\r?\n?([\s\S]*?)```", RegexOptions.CultureInvariant)]
    private static partial Regex Fence();

    /// <summary>A sign-in code: 4 to 8 digits (or "123 456") within a few words after "code", "OTP", "PIN", "passcode" or "verification".</summary>
    [GeneratedRegex(@"\b(?:code|otp|pin|passcode|verification)\b[^\d\n]{0,24}?(\d{3}[ -]?\d{3}|\d{4,8})\b(?![\d-]?\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtpPattern();

    /// <summary>A house number ("4th", "12B", "221") then, within 40 characters, a street word.</summary>
    [GeneratedRegex(@"\b\d{1,5}(?:st|nd|rd|th|[A-Za-z])?,?\s+[^\n]{0,40}?\b(?:street|st|road|rd|avenue|ave|lane|ln|boulevard|blvd|drive|dr|marg|nagar|colony|sector|plaza|highway|hwy|way|court|ct)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Street();

    [GeneratedRegex(@"\b\d{5,6}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Postal();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Blank();

    /// <summary>
    /// The smart parts of <paramref name="body"/>. <paramref name="names"/> = the people an "@Name" may point at;
    /// <paramref name="preview"/> = the preview card the tray holds for a link address (null: none yet, or none at all).
    /// </summary>
    public static SmartParts Of(string? body, IEnumerable<string?>? names = null, Func<string, LinkPreview?>? preview = null)
    {
        body ??= "";
        var text = body;
        SmartCode? code = null;
        if (body.Contains("```", StringComparison.Ordinal) && Fence().Match(body) is { Success: true } fence)
        {
            var inner = fence.Groups[2].Value.TrimEnd();
            if (inner.Trim().Length > 0)
            {
                code = new SmartCode(LangLabel(fence.Groups[1].Value), inner.TrimStart('\r', '\n'));
                text = Blank().Replace(body[..fence.Index] + body[(fence.Index + fence.Length)..], "\n\n").Trim();
            }
        }

        var segs = BubbleSegments.Segments(text, names).ToList();
        var taken = Taken(segs);
        var address = FindAddress(text, taken);
        if (address is { } a)
        {
            Split(segs, a.Start, a.Length, BubbleSegKind.Address, text.Substring(a.Start, a.Length));
            taken.Add((a.Start, a.Start + a.Length));
        }
        string? otp = null;
        foreach (Match m in OtpPattern().Matches(text))
        {
            var g = m.Groups[1];
            if (!taken.Any(t => g.Index < t.End && t.Start < g.Index + g.Length))
            {
                otp = new string(g.Value.Where(char.IsAsciiDigit).ToArray());
                Split(segs, g.Index, g.Length, BubbleSegKind.Otp, otp);
                break; // one code a bubble
            }
        }

        // The one link a card may be asked for: the first web address (L33: one card a bubble, as on the board).
        var previewUrl = segs.FirstOrDefault(s => s.Kind == BubbleSegKind.Url && LinkPreviews.IsPreviewable(s.Target))?.Target;
        SmartLink? link = previewUrl is not null && preview?.Invoke(previewUrl) is { } card ? new SmartLink(previewUrl, card) : null;

        var chips = new List<SmartChip>();
        var chipped = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            var key = s.Kind + "\n" + s.CopyValue;
            var carries = s.Kind switch
            {
                BubbleSegKind.Otp => true, // its own box
                BubbleSegKind.Url => link is not null && s.Target == link.Url,
                BubbleSegKind.Email or BubbleSegKind.Address or BubbleSegKind.Phone => true,
                _ => false,
            };
            if (!carries)
            {
                continue;
            }
            if (chipped.Contains(key))
            {
                segs[i] = s with { Chipped = true }; // the same number twice: one chip
                continue;
            }
            SmartChip[] add = s.Kind switch
            {
                BubbleSegKind.Phone => [new SmartChip("Copy number", s.Target, "Copy number " + s.Text, SmartChipAct.Copy, IcoCopy)],
                BubbleSegKind.Email =>
                [
                    new SmartChip("Write email", "mailto:" + s.Text, "Write an email to " + s.Text, SmartChipAct.Open, IcoMail),
                    new SmartChip("Copy email", s.Text, "Copy email " + s.Text, SmartChipAct.Copy, IcoCopy),
                ],
                BubbleSegKind.Address =>
                [
                    new SmartChip("Open map", MapsSearch + Uri.EscapeDataString(Flat(s.Text)), "Open a map of " + Flat(s.Text), SmartChipAct.Open, IcoPin),
                    new SmartChip("Copy address", Flat(s.Text), "Copy address " + Flat(s.Text), SmartChipAct.Copy, IcoCopy),
                ],
                BubbleSegKind.Url => [new SmartChip("Copy link", s.Text, "Copy link " + s.Text, SmartChipAct.Copy, IcoCopy)],
                _ => Array.Empty<SmartChip>(),
            };
            // A link card's chip and a sign-in code's box always come; the others while there is room for all of theirs.
            if (s.Kind is BubbleSegKind.Otp or BubbleSegKind.Url || chips.Count + add.Length <= MaxChips)
            {
                chips.AddRange(add);
                chipped.Add(key);
                segs[i] = s with { Chipped = true };
            }
        }
        return new SmartParts(body, segs, code, link, otp, chips, previewUrl);
    }

    /// <summary>The header word of a code block: "Code" with no language, "CSS" / "JSON" for the short ones, else "Python".</summary>
    internal static string LangLabel(string lang)
    {
        lang = lang.Trim();
        return lang.Length switch
        {
            0 => "Code",
            _ when lang.Equals("cs", StringComparison.OrdinalIgnoreCase) || lang.Equals("csharp", StringComparison.OrdinalIgnoreCase) => "C#",
            _ when lang.Equals("cpp", StringComparison.OrdinalIgnoreCase) => "C++",
            <= 4 => lang.ToUpperInvariant(),
            _ => char.ToUpperInvariant(lang[0]) + lang[1..],
        };
    }

    /// <summary>An address on one line, for the map search and the clipboard.</summary>
    private static string Flat(string address) => Regex.Replace(address.Trim(), @"\s*\r?\n\s*", ", ");

    /// <summary>Where the links, emails and phone numbers sit (an address or a code never overlaps one).</summary>
    private static List<(int Start, int End)> Taken(List<BubbleSeg> segs)
    {
        var taken = new List<(int, int)>();
        var at = 0;
        foreach (var s in segs)
        {
            if (s.Kind is BubbleSegKind.Url or BubbleSegKind.Email or BubbleSegKind.Phone)
            {
                taken.Add((at, at + s.Text.Length));
            }
            at += s.Text.Length;
        }
        return taken;
    }

    /// <summary>
    /// A street address in the text: from a house number with a street word after it, to the postal code (5 or 6 digits)
    /// on that line, else to the end of the sentence when that part has two commas and a capitalised place name after
    /// them ("14 MG Road, Indiranagar, Bengaluru"). Never across a link, email or number. Null when there is none.
    /// </summary>
    internal static (int Start, int Length)? FindAddress(string text, IReadOnlyList<(int Start, int End)>? taken = null)
    {
        foreach (Match street in Street().Matches(text))
        {
            var start = street.Index;
            var lineEnd = text.IndexOf('\n', start);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }
            var afterStreet = street.Index + street.Length;
            int end;
            var postal = Postal().Match(text, afterStreet, lineEnd - afterStreet);
            if (postal.Success && postal.Index - start <= 160)
            {
                end = postal.Index + postal.Length;
            }
            else
            {
                end = SentenceEnd(text, afterStreet, lineEnd);
                var span = text[start..end];
                var commas = span.Count(c => c == ',');
                var place = span[street.Length..].Split(',').Skip(1).Any(p => p.TrimStart() is { Length: > 1 } w && char.IsUpper(w[0]));
                if (commas < 2 || !place)
                {
                    continue;
                }
            }
            while (end > start && (char.IsWhiteSpace(text[end - 1]) || text[end - 1] is '.' or ',' or ';' or ':'))
            {
                end--;
            }
            var length = end - start;
            if (length is < 8 or > 200 || (taken?.Any(t => start < t.End && t.Start < end) ?? false))
            {
                continue;
            }
            return (start, length);
        }
        return null;
    }

    /// <summary>The end of the sentence at or after <paramref name="from"/>: a full stop, ! or ? before a space or the line's end.</summary>
    private static int SentenceEnd(string text, int from, int lineEnd)
    {
        for (var i = from; i < lineEnd; i++)
        {
            if (text[i] is '.' or '!' or '?' && (i + 1 >= lineEnd || char.IsWhiteSpace(text[i + 1])))
            {
                return i;
            }
        }
        return lineEnd;
    }

    /// <summary>Cuts the plain-text piece holding [start, start+length) into words, the token, words.</summary>
    private static void Split(List<BubbleSeg> segs, int start, int length, BubbleSegKind kind, string target)
    {
        var at = 0;
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            var end = at + s.Text.Length;
            if (start >= at && start + length <= end)
            {
                if (s.Kind != BubbleSegKind.Text)
                {
                    return; // inside a mention: leave it
                }
                var parts = new List<BubbleSeg>();
                if (start > at)
                {
                    parts.Add(new BubbleSeg(BubbleSegKind.Text, s.Text[..(start - at)]));
                }
                parts.Add(new BubbleSeg(kind, s.Text.Substring(start - at, length), target));
                if (start + length < end)
                {
                    parts.Add(new BubbleSeg(BubbleSegKind.Text, s.Text[(start - at + length)..]));
                }
                segs.RemoveAt(i);
                segs.InsertRange(i, parts);
                return;
            }
            at = end;
        }
    }
}
