using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Policy;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 (CHAT-03) · smart bubbles in the tray, as on the OK'd WinChat board (<c>chatSmart</c>, <c>chat</c>): the parts each
/// kind draws, what their chips do, the link card only after the service's preview answer, long threads drawn in windows
/// (L31: 500 lines under 1 s) in the admin, team and task chats, and the screens in light and dark. The admin chat comes
/// from a temp notifications file. ZINWE_V17_SHOTS=&lt;folder&gt; saves full-window PNGs.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class V17SmartBubbleTests(ITestOutputHelper output) : IDisposable
{
    private const long Me = 4, Karan = 5;
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zinwe-v17-" + Guid.NewGuid().ToString("N"));

    private static readonly string[] Smart =
    [
        "The launch steps are on https://lumen.in/launch-checklist. Have a look?",
        "Looks good. The headline style from the build, if you want to match the mock:\n```css\n.hero h1 {\n  font-size: 56px;\n  letter-spacing: -0.02em;\n}\n```",
        "To see it on staging, sign in with the one-time code 482913.",
        "I’m in. For the print files call Meera on +91 98450 22017 or write to meera@inkworks.in.",
    ];

    private const string Address = "Brightway moved Monday’s review to their office: 4th Floor, Prestige Tower, MG Road, Bengaluru 560001.";

    public void Dispose()
    {
        ChatPrefs.PathOverride = null;
        ChatLinks.OpenedForTests = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    // ---- The parts -------------------------------------------------------------------------------------------------

    [Fact]
    public void A_line_with_nothing_smart_is_the_same_v16_bubble()
    {
        OnSta(_ =>
        {
            var el = SmartBubble.Build("Noted. I’ll take the 9:10 metro.");
            var words = Assert.IsType<BubbleText>(el);
            Assert.Equal("Noted. I’ll take the 9:10 metro.", words.Body);
            var link = Assert.IsType<BubbleText>(SmartBubble.Build("see https://zinwe.io/plans", preview: _ => null));
            Assert.Single(((TextBlock)link.Child).Inlines.OfType<InlineUIContainer>()); // the plain link keeps its v1.6 Copy
        });
    }

    [Fact]
    public void Each_kind_draws_its_part_under_the_words_and_chipped_tokens_lose_their_inline_copy()
    {
        OnSta(_ =>
        {
            var card = new LinkPreview("Lumen launch checklist", "lumen.in");
            var link = Parts(SmartBubble.Build(Smart[0], preview: _ => card));
            Assert.Equal(["Copy link"], Chips(link.El).Select(c => c.Label));
            var linkCard = Assert.Single(LogicalDescendants<Button>(link.El), b => b.Tag is SmartLink);
            Assert.Equal("Open Lumen launch checklist on lumen.in in your browser", System.Windows.Automation.AutomationProperties.GetName(linkCard));
            Assert.Empty(Inline(link.Words).OfType<InlineUIContainer>());

            var code = Parts(SmartBubble.Build(Smart[1]));
            Assert.Contains(LogicalDescendants<TextBlock>(code.El), t => t.Text == "CSS");
            Assert.Contains(LogicalDescendants<TextBlock>(code.El), t => t.Text.StartsWith(".hero h1 {", StringComparison.Ordinal));
            Assert.Equal("Looks good. The headline style from the build, if you want to match the mock:", Text(code.Words));

            // L66: three fenced blocks draw three code boxes in one bubble, in the order written.
            var fence = "```";
            var three = Parts(SmartBubble.Build($"{fence}a1{fence} and {fence}b2{fence} and {fence}c3{fence}"));
            Assert.Equal(["a1", "b2", "c3"], LogicalDescendants<TextBlock>(three.El).Select(x => x.Text).Where(x => x is "a1" or "b2" or "c3"));

            var otp = Parts(SmartBubble.Build(Smart[2]));
            Assert.Equal(["Copy code"], Chips(otp.El).Select(c => c.Label));
            Assert.Equal("482913", string.Concat(LogicalDescendants<TextBlock>(otp.El).Where(t => t.FontSize == 18).Select(t => t.Text)));
            Assert.Empty(Inline(otp.Words).OfType<InlineUIContainer>());

            var phoneMail = Parts(SmartBubble.Build(Smart[3]));
            Assert.Equal(["Copy number", "Write email", "Copy email"], Chips(phoneMail.El).Select(c => c.Label));
            Assert.Equal(2, Inline(phoneMail.Words).OfType<Hyperlink>().Count()); // still links, no Copy buttons
            Assert.All(Inline(phoneMail.Words).OfType<Hyperlink>(), h => Assert.Null(h.TextDecorations)); // no underline (board)
            Assert.Empty(Inline(phoneMail.Words).OfType<InlineUIContainer>());
            var fifth = Parts(SmartBubble.Build("Call 9820411573 or 9820411574, mail a@b.co or c@d.co")); // c@d.co: no chip left
            var late = Inline(fifth.Words).OfType<Hyperlink>().Single(h => ((Run)h.Inlines.FirstInline).Text == "c@d.co");
            Assert.NotNull(late.TextDecorations); // the v1.6 link and its Copy, unchanged
            Assert.Single(Inline(fifth.Words).OfType<InlineUIContainer>());

            var address = Parts(SmartBubble.Build(Address));
            Assert.Equal(["Open map", "Copy address"], Chips(address.El).Select(c => c.Label));
        });
    }

    [Fact]
    public void Open_map_write_email_and_the_card_open_outside_the_app_and_copy_chips_say_copied()
    {
        OnSta(_ =>
        {
            var opened = new List<string>();
            ChatLinks.OpenedForTests = opened.Add;
            var address = SmartBubble.Build(Address);
            Click(ChipButton(address, "Open map"));
            Assert.Equal([SmartBubbles.MapsSearch + Uri.EscapeDataString("4th Floor, Prestige Tower, MG Road, Bengaluru 560001")], opened);

            Click(ChipButton(SmartBubble.Build(Smart[3]), "Write email"));
            Assert.Equal("mailto:meera@inkworks.in", opened[^1]);

            var card = SmartBubble.Build(Smart[0], preview: _ => new LinkPreview("Lumen", "lumen.in"));
            Click(LogicalDescendants<Button>(card).Single(b => b.Tag is SmartLink));
            Assert.Equal("https://lumen.in/launch-checklist", opened[^1]);

            // A chip that would open something else never does (javascript:, a file).
            Assert.False(SmartBubble.Run(new SmartChip("x", "javascript:alert(1)", "x", SmartChipAct.Open, SmartBubbles.IcoCopy)));
            Assert.False(SmartBubble.Run(new SmartChip("x", "file:///c:/windows/win.ini", "x", SmartChipAct.Open, SmartBubbles.IcoCopy)));
            Assert.Equal(3, opened.Count);

            var number = ChipButton(SmartBubble.Build(Smart[3]), "Copy number");
            Click(number);
            var label = LogicalDescendants<TextBlock>(number).Single();
            string? clip = null;
            try
            {
                clip = Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // No clipboard on this runner (ChatLinks.Copy tolerates the same).
            }
            if (clip == "+919845022017")
            {
                Assert.Equal("Copied", label.Text); // the tick for 2 s, then the label again
            }
        });
    }

    // ---- The link card arrives -------------------------------------------------------------------------------------

    [Fact]
    public void The_card_shows_once_the_service_answers_and_never_without_a_connection()
    {
        OnSta(model =>
        {
            var asked = new List<string>();
            model.UsePreviewPipe(url =>
            {
                asked.Add(url);
                return Task.FromResult<LinkPreviewReply?>(new LinkPreviewReply(true, url, new LinkPreview("Lumen launch checklist", "lumen.in")));
            });
            Seed(model, Lines(Smart));
            model.OpenConv("conv:7");
            var thread = new TeamThreadView { Model = model, Width = 380, Height = 640 };
            thread.Render();
            Pump(); // the answer comes back on the dispatcher; the model asks the views to draw again
            thread.Render();
            Assert.Equal(["https://lumen.in/launch-checklist"], asked);
            Assert.Single(Descendants<Button>(Layout(thread)), b => b.Tag is SmartLink);
            Assert.Equal(1, model.PreviewsVersion);

            // Not connected: no card is asked for (the bubble keeps the plain link).
            model.UseForPreview(Status() with { State = AgentState.Offline }, null, Reply(Lines(Smart)), null, null, inApp: true);
            Assert.Null(model.PreviewFor("https://lumen.in/other"));
            Assert.Single(asked);
        });
    }

    // ---- Long threads (L31) ----------------------------------------------------------------------------------------

    private static string Worst(int i) => $"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000} @Priya";

    [TimingFact]
    [Trait("Category", Timing.Category)]
    public void A_500_line_team_thread_opens_in_under_a_second()
    {
        OnSta(model =>
        {
            Seed(model, Enumerable.Range(0, 500).Select(i => Msg(i + 1, Worst(i), mine: i % 3 == 0)).ToList());
            model.OpenConv("conv:7");
            long Time()
            {
                var watch = Stopwatch.StartNew();
                var view = new TeamThreadView { Model = model, Width = 380, Height = 640 };
                view.Render();
                Layout(view);
                return watch.ElapsedMilliseconds;
            }
            Time(); // JIT
            var best = Enumerable.Range(0, 3).Min(_ => Time());
            output.WriteLine($"500-line team thread, a link, a number and an @Name on every line: {best} ms (best of 3)");
            Assert.True(best < 1000, $"{best} ms (L31: under 1 s)");
        });
    }

    [Fact]
    public void A_500_line_team_thread_draws_its_newest_lines_and_shows_earlier_lines_on_ask()
    {
        OnSta(model =>
        {
            Seed(model, Enumerable.Range(0, 500).Select(i => Msg(i + 1, Worst(i), mine: i % 3 == 0)).ToList());
            model.OpenConv("conv:7");
            var thread = new TeamThreadView { Model = model, Width = 380, Height = 640 };
            thread.Render();
            Assert.Equal(500 - ThreadWindow.Lines, thread.DrawnFrom);
            var more = Descendants<Button>(Layout(thread)).Single(b => b.Content as string == ThreadWindow.ShowEarlier);
            Click(more);
            Assert.Equal(500 - 2 * ThreadWindow.Lines, thread.DrawnFrom);
            model.OpenConv("conv:3");
            thread.Render();
            model.OpenConv("conv:7");
            thread.Render();
            Assert.Equal(500 - ThreadWindow.Lines, thread.DrawnFrom); // opened again: the newest lines first
        });
    }

    [TimingFact]
    [Trait("Category", Timing.Category)]
    public void A_500_line_admin_chat_opens_in_under_a_second()
    {
        var store = Notes(Enumerable.Range(0, 500).Select(i => $"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000}").ToList());
        OnSta(model =>
        {
            Seed(model, []);
            long Time()
            {
                var watch = Stopwatch.StartNew();
                var view = new ChatView { Model = model, Width = 380, Height = 640 };
                view.Render();
                Layout(view);
                return watch.ElapsedMilliseconds;
            }
            Time();
            var best = Enumerable.Range(0, 3).Min(_ => Time());
            output.WriteLine($"500-line admin chat, a link and a number on every line: {best} ms (best of 3)");
            Assert.True(best < 1000, $"{best} ms (L31: under 1 s)");
        }, store);
    }

    [Fact]
    public void A_500_line_admin_chat_draws_its_newest_lines_and_a_quote_far_back_still_jumps()
    {
        var store = Notes(Enumerable.Range(0, 500).Select(i => $"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000}").ToList());
        OnSta(model =>
        {
            Seed(model, []);
            var chat = new ChatView { Model = model, Width = 380, Height = 640 };
            chat.Render();
            var rows = model.Thread.Count;
            Assert.Equal(ThreadWindow.Start(rows, 0), chat.DrawnFrom);
            Assert.True(chat.DrawnFrom > 0);
            chat.ShowEarlier();
            Assert.Equal(ThreadWindow.Start(rows, 1), chat.DrawnFrom);
            chat.ShowLatest();
            chat.Render();
            Assert.Equal(ThreadWindow.Start(rows, 0), chat.DrawnFrom);
        }, store);
    }

    [Fact]
    public void A_long_task_chat_draws_its_newest_lines_with_show_earlier_messages()
    {
        OnSta(model =>
        {
            var task = new DeviceTask(31, "Send the signed SOW", Status: "progress", People: [new(Me, "Priya Nair", "progress")],
                DueAt: Now.AddHours(5), CreatedAt: Now.AddDays(-1));
            var lines = Enumerable.Range(0, 400).Select(i => Msg(i + 1, i == 399 ? Smart[2] : $"Update {i}", mine: i % 2 == 0)).ToList();
            model.UseForPreview(Status(), new TasksReply(true, TaskBackend.On, [task], Now, 1),
                Reply([]) with { Thread = new Zinwe.Agent.Core.Chat.ChatThread(ChatKeys.Task(31), lines) },
                new TodosReply(true, TaskBackend.On, [], Me, Now, 1), null, inApp: true, local: new LocalTaskSource(false, _dir));
            var item = model.ItemByRemote(31)!;
            model.SetPanelTab("chat");
            var watch = Stopwatch.StartNew();
            var panel = Sized(TaskPanel.Build(item, model, arriving: false));
            output.WriteLine($"400-line task chat: {watch.ElapsedMilliseconds} ms");
            var bubbles = Descendants<BubbleText>(panel).Count();
            Assert.Equal(ThreadWindow.Lines, bubbles);
            Assert.Single(Descendants<Button>(panel), b => b.Tag is SmartChip { Label: "Copy code" });
            Click(Descendants<Button>(panel).Single(b => b.Content as string == ThreadWindow.ShowEarlier));
            Assert.Equal(1, model.EarlierPages(TaskPanel.EarlierKey(item)));
            var more = Sized(TaskPanel.Build(item, model, arriving: false));
            Assert.Equal(2 * ThreadWindow.Lines, Descendants<BubbleText>(more).Count());
        });
    }

    [Fact]
    public void A_code_only_bubble_keeps_the_lines_right_click_menu()
    {
        OnSta(_ =>
        {
            var replied = 0;
            var el = SmartBubble.Build("```\nnpm run build\n```", lineMenu: box => [BubbleText.CopyEntry(() => box.CopyNow()), new("Reply", () => replied++)]);
            var stack = Assert.IsType<StackPanel>(el);
            Assert.Empty(LogicalDescendants<BubbleText>(stack));
            // (Checked as entries: a theme menu made on a second test thread can't use the first one's brushes.)
            var words = Assert.IsType<BubbleText>(stack.GetValue(BubbleText.LentFromProperty));
            Assert.Equal(["Copy", "Reply"], words.MenuEntries().Select(e => e.Label));
            words.MenuEntries()[1].Run();
            Assert.Equal(1, replied);
            Assert.Equal("```\nnpm run build\n```", words.CopyText); // Copy takes the line as sent

            // The admin chat (no line menu): Copy, in the app's menu look, made on the right-button press.
            var admin = Assert.IsType<StackPanel>(SmartBubble.Build("```npm install```"));
            Assert.Null(admin.ContextMenu);
            admin.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right)
            {
                RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent,
            });
            Assert.Same(Application.Current.FindResource("Z.Menu"), admin.ContextMenu?.Style);
            Assert.Equal(["Copy"], ((BubbleText)admin.GetValue(BubbleText.LentFromProperty)).MenuEntries().Select(e => e.Label));
        });
    }

    [Fact]
    public void A_link_card_always_names_the_host_its_click_opens()
    {
        OnSta(_ =>
        {
            var spoof = SmartBubble.Build("log in here https://evil.example/login", preview: _ => new LinkPreview("PayPal login", "PayPal"));
            var card = LogicalDescendants<Button>(spoof).Single(b => b.Tag is SmartLink);
            Assert.Contains(LogicalDescendants<TextBlock>(card), t => t.Text == "PayPal · evil.example");
            Assert.Equal("Open PayPal login on evil.example in your browser", System.Windows.Automation.AutomationProperties.GetName(card));
            Assert.Contains(LogicalDescendants<TextBlock>(card), t => t.Text == "E"); // the tile's letter is the host's

            var same = SmartBubble.Build(Smart[0], preview: _ => new LinkPreview("Lumen launch checklist", "lumen.in"));
            Assert.Contains(LogicalDescendants<TextBlock>(same), t => t.Text == "lumen.in");
            Assert.Equal("xn--bcher-kva.example", SmartBubble.CardHost("https://www.bücher.example/a"));
            Assert.Equal("figma.com", SmartBubble.SiteLine("www.figma.com", "figma.com"));
            Assert.Equal("figma.com", SmartBubble.SiteLine("", "figma.com"));
            Assert.Equal("Figma · figma.com", SmartBubble.SiteLine("Figma", "figma.com"));
        });
    }

    [Fact]
    public void A_window_that_starts_mid_day_still_has_its_date_line()
    {
        var day0 = DateTimeOffset.Now.Date.AddDays(-2).AddHours(9);
        var bodies = Enumerable.Range(0, 300).Select(i => (At: new DateTimeOffset(day0.AddDays(i / 100).AddMinutes(i % 100)), Body: $"Line {i}")).ToList();
        Directory.CreateDirectory(_dir);
        var store = new NotificationStore(Path.Combine(_dir, "notifications-days.json"));
        store.Save(new NotificationFile([.. bodies.Select((b, i) => new NotificationItem((2000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.At, "info", "", b.Body, Read: true, Kind: "chat"))]));
        OnSta(model =>
        {
            Seed(model, []);
            var chat = new ChatView { Model = model, Width = 380, Height = 640 };
            chat.Render();
            var rows = model.Thread;
            Assert.True(chat.DrawnFrom > 0);
            Assert.NotEqual(ThreadKind.Day, rows[chat.DrawnFrom].Kind);
            var lastDay = rows.Take(chat.DrawnFrom).Last(r => r.Kind == ThreadKind.Day).Text;
            Assert.IsAssignableFrom<Button>(chat.Log.Children[0]); // Show earlier messages
            var edge = Assert.IsType<Grid>(chat.Log.Children[1]);
            Assert.Contains(edge.Children.OfType<TextBlock>(), t => t.Text == lastDay);
        }, store);
    }

    [Fact]
    public void A_group_windows_first_drawn_line_shows_its_senders_name()
    {
        OnSta(model =>
        {
            var lines = Enumerable.Range(0, 200).Select(i => Msg(i + 1, $"Group line {i}")).ToList(); // all Karan's: one run
            model.UseForPreview(Status(), new TasksReply(true, TaskBackend.On, [], Now, 1),
                Reply(lines) with { Thread = new Zinwe.Agent.Core.Chat.ChatThread("conv:3", lines) },
                new TodosReply(true, TaskBackend.On, [], Me, Now, 1), new TraySettings { ChatPattern = "geek" }, inApp: true,
                local: new LocalTaskSource(false, _dir));
            model.OpenConv("conv:3");
            var thread = new TeamThreadView { Model = model, Width = 380, Height = 640 };
            thread.Render();
            Assert.True(thread.DrawnFrom > 0);
            Assert.Single(LogicalDescendants<TextBlock>(thread), t => t.Text == "Karan"); // the run's name, once
        });
    }

    [Fact]
    public void An_opened_up_thread_is_not_drawn_again_for_another_threads_card_and_folds_back_at_the_bottom()
    {
        OnSta(model =>
        {
            model.UsePreviewPipe(url => Task.FromResult<LinkPreviewReply?>(new LinkPreviewReply(true, url, new LinkPreview("Card " + url, "zinwe.io"))));
            const int total = 300;
            Seed(model, Enumerable.Range(0, total).Select(i => Msg(i + 1, Worst(i), mine: i % 3 == 0)).ToList());
            model.OpenConv("conv:7");
            var thread = new TeamThreadView { Model = model, Width = 380, Height = 640 };
            thread.Render();
            Layout(thread);
            Pump(); // the drawn lines' cards come in
            thread.Render();
            Layout(thread);
            var scroll = Descendants<ScrollViewer>(thread).First();
            while (thread.DrawnFrom > 0)
            {
                scroll.ScrollToTop(); // the reader goes up to "Show earlier messages"
                Layout(thread);
                Pump();
                thread.ShowEarlier();
                Layout(thread);
                Pump();
                thread.Render(); // this thread's own new cards came in: drawn again, as they should be
                Layout(thread);
                Pump();
            }
            var builds = thread.Builds;

            // A card for a link in another thread: this one is not drawn again (it was, on every card, before).
            Assert.Null(model.PreviewFor("https://elsewhere.example/x"));
            Pump();
            Assert.NotNull(model.PreviewFor("https://elsewhere.example/x"));
            var watch = Stopwatch.StartNew();
            thread.Render();
            Layout(thread);
            output.WriteLine($"Fully opened {total}-line thread, another thread's card came in: {watch.ElapsedMilliseconds} ms");
            Assert.Equal(builds, thread.Builds);
            if (Timing.On)
            {
                Assert.True(watch.ElapsedMilliseconds < 300, $"{watch.ElapsedMilliseconds} ms"); // a wall-clock limit: quiet PC only (L80)
            }

            // Not at the bottom: the reader's earlier lines stay.
            thread.Render();
            Assert.Equal(0, thread.DrawnFrom);

            // Back at the newest line: the earlier windows fold away, and the thread is cheap to draw again.
            scroll.ScrollToEnd();
            Layout(thread);
            Pump();
            watch.Restart();
            thread.Render();
            Layout(thread);
            output.WriteLine($"Folded back to the newest window: {watch.ElapsedMilliseconds} ms");
            Assert.Equal(total - ThreadWindow.Lines, thread.DrawnFrom);
        });
    }

    [Fact]
    public void An_opened_up_admin_chat_folds_back_when_the_reader_is_at_the_bottom()
    {
        var store = Notes(Enumerable.Range(0, 300).Select(i => $"Line {i}").ToList());
        OnSta(model =>
        {
            Seed(model, []);
            var chat = new ChatView { Model = model, Width = 380, Height = 640 };
            chat.Render();
            Layout(chat);
            Pump();
            var rows = model.Thread.Count;
            chat.Scroller.ScrollToTop(); // the reader goes up to "Show earlier messages"
            Layout(chat);
            Pump();
            chat.ShowEarlier();
            Layout(chat);
            Pump();
            chat.Render();
            Assert.Equal(ThreadWindow.Start(rows, 1), chat.DrawnFrom); // reading earlier lines: they stay
            chat.Scroller.ScrollToEnd();
            Layout(chat);
            Pump();
            chat.Render();
            Assert.Equal(ThreadWindow.Start(rows, 0), chat.DrawnFrom);
        }, store);
    }

    [Fact]
    public void A_task_chat_opened_again_shows_its_newest_lines_first()
    {
        OnSta(model =>
        {
            model.ShowEarlier("task:9");
            model.ShowEarlier("task:9");
            Assert.Equal(2, model.EarlierPages("task:9"));
            model.ResetEarlier("task:9");
            Assert.Equal(0, model.EarlierPages("task:9"));
        });
    }

    // ---- The screens, light and dark -------------------------------------------------------------------------------

    [Fact]
    public void The_smart_bubble_screens_render_in_light_and_dark()
    {
        var store = Notes([Address, "Great work on the photos. Let’s go over the Q4 hiring plan on Monday at 11."]);
        OnSta(model =>
        {
            var app = (App)Application.Current;
            var shots = Environment.GetEnvironmentVariable("ZINWE_V17_SHOTS");
            model.UsePreviewPipe(url => Task.FromResult<LinkPreviewReply?>(new LinkPreviewReply(true, url, new LinkPreview("Lumen launch checklist", "lumen.in"))));
            Seed(model, [Msg(1, "Northwind pricing is final too, the proposal is yours now"), Msg(2, Smart[0], mine: true),
                Msg(3, Smart[1]), Msg(4, Smart[2]), Msg(5, Smart[3], mine: true)]);
            var window = new WidgetWindow(model);
            try
            {
                foreach (var dark in new[] { false, true })
                {
                    foreach (var (k, hex) in HighContrastTheme.Dark)
                    {
                        if (dark)
                        {
                            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                            brush.Freeze();
                            app.Resources[k] = brush;
                        }
                        else
                        {
                            app.Resources.Remove(k);
                        }
                    }
                    HighContrastTheme.SetDark(dark);
                    var suffix = dark ? "-dark" : "";

                    model.Go(Tab.Chat);
                    model.OpenConv("conv:7");
                    Pump();
                    var thread = Descendants<TeamThreadView>((DependencyObject)window.Content).Single();
                    Save(model, shots, "v17-chatSmart" + suffix);
                    Assert.Equal(["Copy link", "Copy", "Copy code", "Copy number", "Write email", "Copy email"],
                        Descendants<Button>(thread).Select(b => b.Tag).OfType<SmartChip>().Select(c => c.Label));
                    Assert.Single(Descendants<Button>(thread), b => b.Tag is SmartLink);
                    var scroller = Descendants<ScrollViewer>(thread).First();
                    scroller.ScrollToVerticalOffset(0);
                    Save(model, shots, "v17-chatSmart-up" + suffix);

                    model.OpenConv("admin");
                    Pump();
                    var chat = Descendants<ChatView>((DependencyObject)window.Content).Single();
                    Save(model, shots, "v17-chat-address" + suffix);
                    Assert.Equal(["Open map", "Copy address"], Descendants<Button>(chat).Select(b => b.Tag).OfType<SmartChip>().Select(c => c.Label));
                    model.BackToChatList();
                }
            }
            finally
            {
                window.Close();
                HighContrastTheme.SetDark(false);
                foreach (var k in HighContrastTheme.Dark.Keys)
                {
                    app.Resources.Remove(k);
                }
            }
        }, store);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static AgentStatus Status() => new(AgentState.Connected, "1.7.0", "PRIYA-PC", 1, Now, null,
        Entitlements: [PlanModules.WorkTime, PlanModules.TeamChat], CompanyName: "Kitecrest", OwnerName: "Ananya Rao", TasksVersion: 1,
        TodosVersion: 1, ChatVersion: 1);

    private static TeamMessage Msg(long id, string body, bool mine = false) =>
        new(id, "member", mine ? Me : Karan, mine ? "Priya Nair" : "Karan Malhotra", body, At: Now.AddMinutes(-600 + id), Mine: mine);

    private static List<TeamMessage> Lines(IEnumerable<string> bodies) => bodies.Select((b, i) => Msg(i + 1, b, mine: i % 2 == 0)).ToList();

    private static ChatReply Reply(IReadOnlyList<TeamMessage> lines) =>
        new(true, TaskBackend.On,
            ChatJson.Conversations("""
                [{"id": 3, "kind": "group", "name": "Design", "members": [{"member_id": 4, "name": "Priya Nair"}]},
                 {"id": 7, "kind": "direct", "with": {"member_id": 5, "name": "Karan Malhotra"}}]
                """),
            [new(Karan, "Karan Malhotra", "developer", "Working")],
            new Zinwe.Agent.Core.Chat.ChatThread("conv:7", lines), Now, 1, []);

    private void Seed(TrayModel model, IReadOnlyList<TeamMessage> lines) =>
        model.UseForPreview(Status(), new TasksReply(true, TaskBackend.On, [], Now, 1), Reply(lines),
            new TodosReply(true, TaskBackend.On, [], Me, Now, 1), new TraySettings { ChatPattern = "geek" }, inApp: true,
            local: new LocalTaskSource(false, _dir));

    /// <summary>An admin chat of the owner's lines, in a temp notifications file.</summary>
    private NotificationStore Notes(IReadOnlyList<string> bodies)
    {
        Directory.CreateDirectory(_dir);
        var store = new NotificationStore(Path.Combine(_dir, "notifications.json"));
        store.Save(new NotificationFile([.. bodies.Select((b, i) => new NotificationItem((1000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Now.AddMinutes(-bodies.Count + i), "info", "", b, Read: true, Kind: "chat"))]));
        return store;
    }

    private void OnSta(Action<TrayModel> body, NotificationStore? store = null)
    {
        Directory.CreateDirectory(_dir);
        ChatPrefs.PathOverride = Path.Combine(_dir, "chat-prefs.json");
        var notes = store ?? new NotificationStore(Path.Combine(_dir, "notifications-empty.json"));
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
                using var watcher = new NotificationWatcher(notes, TimeSpan.FromMinutes(5));
                using var model = new TrayModel(notes, watcher, () => Task.FromResult<string?>(null));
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

    private static (FrameworkElement El, BubbleText Words) Parts(FrameworkElement el)
    {
        var panel = Assert.IsType<StackPanel>(el);
        return (el, Assert.IsType<BubbleText>(panel.Children[0]));
    }

    private static List<Inline> Inline(BubbleText words) => ((TextBlock)words.Child).Inlines.ToList();

    private static string Text(BubbleText words) => string.Concat(words.Segs.Select(s => s.Text));

    private static IEnumerable<SmartChip> Chips(DependencyObject el) =>
        LogicalDescendants<Button>(el).Select(b => b.Tag).OfType<SmartChip>();

    private static Button ChipButton(DependencyObject el, string label) =>
        LogicalDescendants<Button>(el).Single(b => b.Tag is SmartChip c && c.Label == label);

    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, b));

    private static FrameworkElement Layout(FrameworkElement el)
    {
        el.Measure(new Size(el.Width, el.Height));
        el.Arrange(new Rect(0, 0, el.Width, el.Height));
        el.UpdateLayout();
        return el;
    }

    private static FrameworkElement Sized(FrameworkElement el)
    {
        var host = new Border { Width = 380, Height = 700, Child = el };
        Layout(host);
        return host;
    }

    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
    }

    private static void Save(TrayModel model, string? dir, string name)
    {
        Pump();
        var png = model.CaptureWindow!();
        Pump();
        png = model.CaptureWindow!();
        Assert.NotNull(png);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }
        var frame = BitmapFrame.Create(new MemoryStream(png!), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.FindResource("Z.Bg"), null, new Rect(0, 0, frame.Width, frame.Height));
            dc.DrawImage(frame, new Rect(0, 0, frame.Width, frame.Height));
        }
        var bmp = new RenderTargetBitmap(frame.PixelWidth, frame.PixelHeight, frame.DpiX, frame.DpiY, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(dir);
        using var f = File.Create(Path.Combine(dir, name + ".png"));
        enc.Save(f);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit)
            {
                yield return hit;
            }
            foreach (var deeper in Descendants<T>(child))
            {
                yield return deeper;
            }
        }
    }

    /// <summary>Through the logical tree (works before a layout pass).</summary>
    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T hit)
            {
                yield return hit;
            }
            foreach (var deeper in LogicalDescendants<T>(child))
            {
                yield return deeper;
            }
        }
    }
}
