using Zinwe.Agent.Core.Backend;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>One row of the Help and support sheet: what it says, its icon (a 24 × 24 path) and its arrow.</summary>
public sealed record SupportRow(string Key, string Label, string Sub, string Icon, string Arrow);

/// <summary>What the issue sheet says and sends in one mode: Report a problem, Ask a question, Request a feature.</summary>
public sealed record IssueMode(string Key, string Title, string Hint, string Placeholder, string Aria, string Empty, string? Kind);

/// <summary>
/// v1.6 HOME-01 (decision D4, board WinApp "Help and support") · the member's Support on Home: one tap opens five rows,
/// each one more tap. Report a problem, Ask a question and Request a feature go to the Zinwe team (the issue sheet,
/// with its kind); Search help opens the help centre in the browser; Billing goes to the owner's chat, nothing to Zinwe.
/// Pure, so the rows and words are unit-tested.
/// </summary>
public static class SupportMenu
{
    public const string Problem = "problem";
    public const string Ask = "ask";
    public const string Help = "help";
    public const string Idea = "idea";
    public const string Billing = "billing";

    public const string HelpUrl = "https://zinwe.io/help";

    public const string Title = "Help and support";
    public const string Hint = "This goes to the Zinwe team, not to your company.";

    /// <summary>The five rows, in the board's order.</summary>
    public static IReadOnlyList<SupportRow> Rows(string owner) =>
    [
        new(Problem, "Report a problem", "We add a screenshot and your PC details", "M12 3 2 20h20zM12 10v4M12 17h.01", "›"),
        new(Ask, "Ask a question", $"For a quick answer, ask {owner}", "M21 12a8 8 0 0 1-11.6 7.1L4 20l1-4.6A8 8 0 1 1 21 12z", "›"),
        new(Help, "Search help", "Guides and common questions", "M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM20 20l-4-4", "↗"),
        new(Idea, "Request a feature", "Tell us what would help you",
            "M9 18h6M10 21h4M12 3a6 6 0 0 0-4 10.5c.6.6 1 1.4 1 2.5h6c0-1.1.4-1.9 1-2.5A6 6 0 0 0 12 3z", "›"),
        new(Billing, "Billing question", $"Billing is handled by {owner}", "M3 6h18v12H3zM3 10h18M7 15h3", "›"),
    ];

    /// <summary>What Billing puts in the owner's chat, ready to finish and send (no name known: "Hi, …").</summary>
    public static string BillingDraft(string? ownerFirst) =>
        string.IsNullOrWhiteSpace(ownerFirst) ? "Hi, I have a billing question: " : $"Hi {ownerFirst.Trim()}, I have a billing question: ";

    /// <summary>The issue sheet's words in a mode (anything else: Report a problem). Problem sends no kind (an old backend's default).</summary>
    public static IssueMode Mode(string? key, string owner) => key switch
    {
        Ask => new(Ask, "Ask a question",
            $"Ask the Zinwe team anything about the app. For a quick answer, ask {owner}. Your company doesn’t see this.",
            "What do you need help with?", "Your question", "Write your question.", MemberIssueRequest.KindQuestion),
        Idea => new(Idea, "Request a feature", "Tell the Zinwe team what would help you. Your company doesn’t see this.",
            "What would help you?", "Your idea", "Tell us your idea.", MemberIssueRequest.KindIdea),
        _ => new(Problem, "Report an issue",
            "Something not working? Tell the Zinwe team. We add a screenshot and your PC details. Your company doesn’t see this.",
            "What happened? What did you expect?", "What went wrong", "Tell us what went wrong.", null),
    };
}
