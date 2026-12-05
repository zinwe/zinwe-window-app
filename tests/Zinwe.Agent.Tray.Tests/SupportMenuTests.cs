using System.IO;
using System.Windows;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Messages;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.6 HOME-01 (decision D4) · Support on Home: the Help and support rows and words (board WinApp), the issue sheet in
/// its three modes sending its kind, Search help to the browser, Billing to the owner's chat (nothing to Zinwe). The
/// model runs on a temp outbox and temp chat files, so nothing of the member's is read or sent.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class SupportMenuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-support-" + Guid.NewGuid().ToString("N"));

    public SupportMenuTests()
    {
        Directory.CreateDirectory(_dir);
        ChatPrefs.PathOverride = Path.Combine(_dir, "chat-prefs.json");
    }

    public void Dispose()
    {
        ChatPrefs.PathOverride = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    // ---- The rows and words (pure) ------------------------------------------------------------------------------

    [Fact]
    public void Five_rows_in_the_boards_order_with_the_owners_name()
    {
        var rows = SupportMenu.Rows("Ananya");
        Assert.Equal(["problem", "ask", "help", "idea", "billing"], rows.Select(r => r.Key));
        Assert.Equal(["Report a problem", "Ask a question", "Search help", "Request a feature", "Billing question"], rows.Select(r => r.Label));
        Assert.Equal("We add a screenshot and your PC details", rows[0].Sub);
        Assert.Equal("For a quick answer, ask Ananya", rows[1].Sub);
        Assert.Equal("Guides and common questions", rows[2].Sub);
        Assert.Equal("Tell us what would help you", rows[3].Sub);
        Assert.Equal("Billing is handled by Ananya", rows[4].Sub);
        Assert.Equal(["›", "›", "↗", "›", "›"], rows.Select(r => r.Arrow));
        Assert.All(rows, r => Assert.False(string.IsNullOrEmpty(r.Icon)));
        Assert.Equal("Help and support", SupportMenu.Title);
        Assert.Equal("This goes to the Zinwe team, not to your company.", SupportMenu.Hint);
    }

    [Fact]
    public void Each_issue_mode_has_its_title_hint_placeholder_and_kind()
    {
        var ask = SupportMenu.Mode("ask", "Ananya");
        Assert.Equal(("Ask a question", "What do you need help with?", "Your question", "question"), (ask.Title, ask.Placeholder, ask.Aria, ask.Kind));
        Assert.Equal("Ask the Zinwe team anything about the app. For a quick answer, ask Ananya. Your company doesn’t see this.", ask.Hint);

        var idea = SupportMenu.Mode("idea", "Ananya");
        Assert.Equal(("Request a feature", "What would help you?", "Your idea", "idea"), (idea.Title, idea.Placeholder, idea.Aria, idea.Kind));
        Assert.Equal("Tell the Zinwe team what would help you. Your company doesn’t see this.", idea.Hint);

        var problem = SupportMenu.Mode(null, "Ananya");
        Assert.Equal(("Report an issue", "What happened? What did you expect?", "What went wrong", null), (problem.Title, problem.Placeholder, problem.Aria, problem.Kind));
        Assert.Equal("Something not working? Tell the Zinwe team. We add a screenshot and your PC details. Your company doesn’t see this.", problem.Hint);
    }

    [Fact]
    public void Billing_starts_the_question_in_the_owners_chat()
    {
        Assert.Equal("Hi Ananya, I have a billing question: ", SupportMenu.BillingDraft("Ananya"));
        Assert.Equal("Hi, I have a billing question: ", SupportMenu.BillingDraft(null));
    }

    [Fact]
    public void A_question_carries_its_kind_and_a_problem_leaves_it_out_for_an_old_backend()
    {
        // The wire (kind left out when null) is tested in Core (TaskUndoApiTests); here, what the tray builds.
        var question = IssueReport.Build("How do I change my break?", "Home", null, "1.6.0", "Windows", MemberIssueRequest.KindQuestion);
        Assert.Equal("question", question.Kind);
        Assert.Null(IssueReport.Build("It froze", "Home", null, "1.6.0", "Windows").Kind);
    }

    // ---- The model --------------------------------------------------------------------------------------------

    private static AgentStatus Status() => new(AgentState.Connected, "1.6.0", "PC", 1, DateTimeOffset.Now, null,
        Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Skytechno", OwnerName: "Ananya Rao",
        TasksVersion: 1, TodosVersion: 1, ChatVersion: 1, Issues: true);

    private void OnSta(Action<TrayModel> body)
    {
        Exception? error = null;
        if (Application.Current is null)
        {
            var maker = new Thread(() =>
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                new App().InitializeComponent();
            });
            maker.SetApartmentState(ApartmentState.STA);
            maker.Start();
            maker.Join();
        }
        var thread = new Thread(() =>
        {
            try
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                var notes = new NotificationStore(Path.Combine(_dir, "notifications.json"));
                using var watcher = new NotificationWatcher(notes, TimeSpan.FromMinutes(5));
                using var model = new TrayModel(notes, watcher, () => Task.FromResult<string?>(null));
                model.UseOutboxForTests(Path.Combine(_dir, "outbox"));
                model.UseForPreview(Status(), new TasksReply(true, TaskBackend.On, [], DateTimeOffset.Now, 1),
                    new ChatReply(true, TaskBackend.On, [], [], null, DateTimeOffset.Now, 1), null, new TraySettings(), inApp: true,
                    local: new LocalTaskSource(false, _dir));
                body(model);
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new Xunit.Sdk.XunitException(error.ToString());
        }
    }

    private MemberIssueRequest SentIssue() =>
        MessageOutbox.ReadIssue(Assert.Single(new MessageOutbox(Path.Combine(_dir, "outbox")).PendingIssues()))!;

    [Fact]
    public void Ask_a_question_opens_the_issue_sheet_in_its_words_and_sends_kind_question()
    {
        OnSta(model =>
        {
            model.OpenSupport();
            Assert.Equal(Sheet.Support, model.Sheet);
            Assert.Equal("For a quick answer, ask Ananya", model.SupportRows[1].Sub);

            model.SupportGo(SupportMenu.Ask);
            Assert.Equal(Sheet.Issue, model.Sheet);
            Assert.Equal("Ask a question", model.IssueSheet.Title);
            Assert.Equal("Write your question.", model.SendIssue("  ", null));

            Assert.Null(model.SendIssue("How do I add a break?", null));
            var sent = SentIssue();
            Assert.Equal(("question", "How do I add a break?"), (sent.Kind, sent.Description));
        });
    }

    [Fact]
    public void Request_a_feature_sends_kind_idea_and_report_an_issue_from_me_sends_none()
    {
        OnSta(model =>
        {
            model.OpenSupport();
            model.SupportGo(SupportMenu.Idea);
            Assert.Equal("Request a feature", model.IssueSheet.Title);
            Assert.Null(model.SendIssue("Dark mode on the reports", null));
            Assert.Equal("idea", SentIssue().Kind);
            new MessageOutbox(Path.Combine(_dir, "outbox")).Remove([.. new MessageOutbox(Path.Combine(_dir, "outbox")).PendingIssues().Select(i => i.Id)]);

            model.CloseSheet();
            model.OpenIssue(); // Me › Report an issue: a problem, as before
            Assert.Equal("Report an issue", model.IssueSheet.Title);
            Assert.Null(model.SendIssue("It froze", null));
            Assert.Null(SentIssue().Kind);
        });
    }

    [Fact]
    public void Search_help_opens_the_help_centre_and_billing_opens_the_owners_chat_with_the_question_started()
    {
        OnSta(model =>
        {
            var opened = new List<string>();
            model.OpenHelpCentre = opened.Add;

            model.OpenSupport();
            model.SupportGo(SupportMenu.Help);
            Assert.Equal(["https://zinwe.io/help"], opened);
            Assert.Equal(Sheet.None, model.Sheet);

            model.OpenSupport();
            model.SupportGo(SupportMenu.Billing);
            Assert.Equal((Tab.Chat, Sheet.None), (model.Tab, model.Sheet));
            Assert.Equal("Hi Ananya, I have a billing question: ", model.Draft);
            Assert.Empty(new MessageOutbox(Path.Combine(_dir, "outbox")).PendingIssues()); // nothing to Zinwe
        });
    }

    [Fact]
    public void The_help_and_support_sheet_builds_five_rows_of_46_px()
    {
        OnSta(model =>
        {
            model.OpenSupport();
            var sheet = new SheetView { Model = model };
            sheet.Render();
            sheet.Measure(new Size(380, 800));
            sheet.Arrange(new Rect(0, 0, 380, 800));
            var labels = model.SupportRows.Select(r => r.Label + ". ").ToList();
            var rows = Find<System.Windows.Controls.Button>(sheet).Where(b => b.MinHeight == 46 && b.IsVisible
                || labels.Any(l => (System.Windows.Automation.AutomationProperties.GetName(b) ?? "").StartsWith(l, StringComparison.Ordinal))).ToList();
            Assert.All(rows, r => Assert.Equal(46, r.MinHeight));
            Assert.Equal(5, rows.Count);
            Assert.Contains("Search help. Guides and common questions. Opens in your browser",
                rows.Select(r => System.Windows.Automation.AutomationProperties.GetName(r)));
        });
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var stack = new Stack<DependencyObject>([root]);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d is T t)
            {
                yield return t;
            }
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>())
            {
                stack.Push(child);
            }
        }
    }
}
