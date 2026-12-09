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
    string? PreviewUrl,
    IReadOnlyList<SmartCode>? MoreCodes = null)
{
    /// <summary>Nothing under the words: the bubble is exactly the v1.6 one.</summary>
    public bool IsPlain => Code is null && Link is null && Otp is null && Chips.Count == 0;

    /// <summary>
    /// Every code box of the bubble, in the order written: <see cref="Code"/> (the first fenced block), then
    /// <see cref="MoreCodes"/>. At most <see cref="SmartBubbles.MaxFences"/> (DECISIONS L66, the web's MAX_FENCES).
    /// </summary>
    public IReadOnlyList<SmartCode> Codes => Code is null ? [] : [Code, .. MoreCodes ?? []];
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

    /// <summary>
    /// At most this many fenced blocks of one line become code boxes; later ones stay in the words as written. The same
    /// number as the web (classify.ts MAX_FENCES = 3, DECISIONS L66).
    /// </summary>
    public const int MaxFences = 3;

    /// <summary>Google Maps' search address (L44: "Open map" opens it in the default browser).</summary>
    public const string MapsSearch = "https://www.google.com/maps/search/?api=1&query=";

    // The board's chip icons (24-unit, stroked).
    public const string IcoCopy = "M10 9h9a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1h-9a1 1 0 0 1-1-1v-9a1 1 0 0 1 1-1zM15 9V5a1 1 0 0 0-1-1H5a1 1 0 0 0-1 1v9a1 1 0 0 0 1 1h4";
    public const string IcoMail = "M4 6h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1zM3.5 7.5l8.5 6 8.5-6";
    public const string IcoPin = "M12 21s-7-6.2-7-11a7 7 0 0 1 14 0c0 4.8-7 11-7 11zM12 12.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z";
    public const string IcoOpen = "M14 5h5v5M19 5l-8 8M11 7H6a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h10a1 1 0 0 0 1-1v-5";

    /// <summary>
    /// ```lang, then the code, then ``` (the first block in a line). A language tag counts only when a line break follows
    /// it (as on the web, classify.ts FENCE): ```npm install``` is all code, never language "NPM" and code "install".
    /// </summary>
    [GeneratedRegex(@"```(?:([A-Za-z0-9_+#.-]{1,20})[ \t]*\r?\n|[ \t]*\r?\n)?([\s\S]*?)```", RegexOptions.CultureInvariant)]
    private static partial Regex Fence();

    /// <summary>
    /// A sign-in code: 4 to 8 digits (or "123 456") within a few words after the web's OTP words (classify.ts OTP):
    /// "OTP", "passcode", "verification (code)", or sign-in / log-in / security / auth / one-time / access / confirmation
    /// followed by code / pin / password. A bare "code" or "PIN" is not enough: error, promo, zip, PIN (postal), room and
    /// invoice codes are numbers too.
    /// </summary>
    [GeneratedRegex(@"\b(?:otp|passcode|verification(?:\s+code)?|(?:sign[ -]?in|log[ -]?in|security|auth(?:entication)?|one[ -]time|access|confirmation)\s+(?:code|pin|password))\b[^\d\n]{0,24}?(\d{3}[ -]?\d{3}|\d{4,8})\b(?![\d-]?\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtpPattern();

    /// <summary>
    /// A house number ("4th", "12B", "221"), then a street NAME of 1 to 4 words that each start with a capital or a digit
    /// (a word may end in a comma: "4th Floor, Prestige Tower, MG Road"), then a street word. The web's STREET rule
    /// (classify.ts), with the ordinal and the comma the WinChat board's address needs: "2 dr visits" and "5 ct of paper"
    /// are not streets.
    /// </summary>
    [GeneratedRegex(@"\b\d{1,5}(?:st|nd|rd|th|ST|ND|RD|TH|[A-Za-z])?,?[ \t]+(?:[A-Z0-9][A-Za-z0-9.'&-]*,?[ \t]+){1,4}?(?i:street|st|road|rd|avenue|ave|lane|ln|boulevard|blvd|drive|dr|marg|nagar|colony|sector|plaza|highway|hwy|way|court|ct)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Street();

    /// <summary>At most this many street matches are tried on one line (a long line of "1 A St 1 A St …" stays cheap).</summary>
    internal const int MaxStreetTries = 3;

    [GeneratedRegex(@"\b\d{5,6}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Postal();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Blank();

    /// <summary>How many classified lines are kept (a thread drawn again reads its lines from here, not again).</summary>
    internal const int MaxCached = 2000;

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, SmartParts> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();

    /// <summary>Lines classified, not read from the cache (tests).</summary>
    internal static int Classified;

    /// <summary>
    /// The smart parts of <paramref name="body"/>. <paramref name="names"/> = the people an "@Name" may point at;
    /// <paramref name="preview"/> = the preview card the tray holds for a link address (null: none yet, or none at all;
    /// it is asked every time, so a card not known yet is asked for). A line read before (same words, names and card) is
    /// answered from a small cache: a thread drawn again does not classify its lines again.
    /// </summary>
    public static SmartParts Of(string? body, IEnumerable<string?>? names = null, Func<string, LinkPreview?>? preview = null)
    {
        body ??= "";
        var list = names?.ToList();
        var key = body + "\u0001" + (list is null ? "\u0002" : string.Join("\u0003", list));
        var plain = Cached(key, () => Read(body, list, null));
        if (plain.PreviewUrl is not { } url || preview?.Invoke(url) is not { } card)
        {
            return plain;
        }
        return Cached(key + "\u0004" + card.Title + "\u0005" + card.Site + "\u0005" + card.Icon, () => Read(body, list, card));
    }

    /// <summary>The first web address of a line that may get a card (what <see cref="SmartParts.PreviewUrl"/> says), from the cache.</summary>
    public static string? PreviewUrlOf(string? body, IEnumerable<string?>? names = null) => Of(body, names).PreviewUrl;

    private static SmartParts Cached(string key, Func<SmartParts> read)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var known))
            {
                return known;
            }
        }
        var parts = read();
        lock (CacheGate)
        {
            if (Cache.TryAdd(key, parts))
            {
                CacheOrder.Enqueue(key);
                while (Cache.Count > MaxCached && CacheOrder.TryDequeue(out var oldest))
                {
                    Cache.Remove(oldest);
                }
            }
        }
        return parts;
    }

    private static SmartParts Read(string body, IReadOnlyList<string?>? names, LinkPreview? card)
    {
        Interlocked.Increment(ref Classified);
        var text = body;
        var codes = new List<SmartCode>();
        if (body.Contains("```", StringComparison.Ordinal))
        {
            // Up to MaxFences blocks become boxes (L66, as the web's classify.ts): an empty block stays in the words and
            // doesn't count; a block past the third stays in the words as written.
            var kept = new System.Text.StringBuilder();
            var last = 0;
            foreach (Match fence in Fence().Matches(body))
            {
                if (codes.Count >= MaxFences)
                {
                    break;
                }
                var inner = fence.Groups[2].Value.TrimEnd();
                if (inner.Trim().Length == 0)
                {
                    continue;
                }
                codes.Add(new SmartCode(LangLabel(fence.Groups[1].Value), inner.TrimStart('\r', '\n')));
                var before = body[last..fence.Index];
                var after = body[(fence.Index + fence.Length)..];
                if ((before.EndsWith(' ') || before.EndsWith('\t')) && (after.StartsWith(' ') || after.StartsWith('\t')))
                {
                    before = before[..^1]; // "Run ```x``` now": one space
                }
                kept.Append(before);
                last = fence.Index + fence.Length;
            }
            if (codes.Count > 0)
            {
                text = Blank().Replace(kept.Append(body[last..]).ToString(), "\n\n").Trim();
            }
        }
        var code = codes.Count > 0 ? codes[0] : null;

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
        SmartLink? link = previewUrl is not null && card is not null ? new SmartLink(previewUrl, card) : null;

        // At most MaxChips chips a bubble, "Copy link" counted: a carded link's chip always comes, so the others share
        // what is left (a sign-in code has its own box, not a chip).
        var room = MaxChips - (link is null ? 0 : 1);
        var others = 0;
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
            var always = s.Kind is BubbleSegKind.Otp or BubbleSegKind.Url;
            if (always || others + add.Length <= room)
            {
                chips.AddRange(add);
                others += always ? 0 : add.Length;
                chipped.Add(key);
                segs[i] = s with { Chipped = true };
            }
        }
        return new SmartParts(body, segs, code, link, otp, chips, previewUrl, codes.Count > 1 ? [.. codes.Skip(1)] : null);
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
    /// them ("14 MG Road, Indiranagar, Bengaluru"). Never across a link, email or number. Null when there is none. At
    /// most <see cref="MaxStreetTries"/> street matches are tried a line, with no substrings made (a teammate's very long
    /// line can't make a thread slow to draw).
    /// </summary>
    internal static (int Start, int Length)? FindAddress(string text, IReadOnlyList<(int Start, int End)>? taken = null)
    {
        var lineEnd = -1;
        var tries = 0;
        foreach (Match street in Street().Matches(text))
        {
            var start = street.Index;
            if (start >= lineEnd)
            {
                // A new line: its own tries.
                lineEnd = text.IndexOf('\n', start);
                if (lineEnd < 0)
                {
                    lineEnd = text.Length;
                }
                tries = 0;
            }
            if (++tries > MaxStreetTries)
            {
                continue;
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
                if (!CommasAndPlace(text, start, afterStreet, end))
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

    /// <summary>
    /// [start, end) holds two commas or more, and after the street (<paramref name="afterStreet"/>) a comma is followed
    /// by a capitalised place name of two letters or more ("…, Bengaluru").
    /// </summary>
    private static bool CommasAndPlace(string text, int start, int afterStreet, int end)
    {
        var commas = 0;
        var place = false;
        for (var i = start; i < end; i++)
        {
            if (text[i] != ',')
            {
                continue;
            }
            commas++;
            if (place || i < afterStreet)
            {
                continue;
            }
            var j = i + 1;
            while (j < end && char.IsWhiteSpace(text[j]))
            {
                j++;
            }
            var stop = text.IndexOf(',', j, end - j);
            place = j < end && char.IsUpper(text[j]) && (stop < 0 ? end : stop) - j > 1;
        }
        return commas >= 2 && place;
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
