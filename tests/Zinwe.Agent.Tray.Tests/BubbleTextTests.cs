using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Xunit.Abstractions;
using Zinwe.Agent.Core.Backend;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Tray.Views;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.6 (CHAT-01): the selectable bubble text. Read-only, never a tab stop, Copy first in its menu, Copy takes the
/// selection (else the whole message) as plain text without the Copy buttons, and it lays out exactly like the
/// TextBlock it replaced (same height at the bubble's width, never wider than its words).
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BubbleTextTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static void OnSta(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                body();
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

    /// <summary>Lay the element out in a bubble's column (288 px bubble, 12 px padding each side).</summary>
    private static Size Lay(FrameworkElement el, double width = 264)
    {
        if (el.Parent is Panel before)
        {
            before.Children.Remove(el);
        }
        var host = new StackPanel { Width = width };
        host.Children.Add(el);
        host.SetResourceReference(TextElement.FontFamilyProperty, "Zinwe.Font");
        host.Measure(new Size(width, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();
        return el.DesiredSize;
    }

    [Fact]
    public void It_is_read_only_off_the_tab_order_and_its_menu_starts_with_Copy()
    {
        OnSta(() =>
        {
            var bubble = BubbleText.Build("Great work on the photos. Let’s go over the Q4 hiring plan on Monday at 11.");
            Assert.Null(bubble.Box); // built cheap: a TextBlock until the mouse comes over it
            Assert.IsType<TextBlock>(bubble.Child);
            Assert.Null(bubble.ContextMenu); // made on the first right-click, not for every line
            Assert.Same(bubble.EnsureMenu(), bubble.ContextMenu); // right-click works before any hover too
            bubble.Upgrade();
            var box = bubble.Box!;
            Assert.Same(box, bubble.Child);
            Assert.Null(bubble.ContextMenu); // one menu, now on the box
            Assert.True(box.IsReadOnly);
            Assert.True(box.IsDocumentEnabled);
            Assert.False(box.IsTabStop);
            Assert.False(box.IsUndoEnabled);
            Assert.NotNull(box.ContextMenu);
            // (Menu items are checked as entries: a theme MenuItem made on a second test thread can't use the first one's brushes.)
            var only = Assert.Single(bubble.MenuEntries()); // admin / task chat: just Copy
            Assert.Equal(("Copy", "Ctrl+C"), (only.Label, only.Gesture));
        });
    }

    [Fact]
    public void Copy_takes_the_selection_else_the_whole_message_never_the_copy_buttons()
    {
        OnSta(() =>
        {
            const string body = "Call +91 98204 11573 or see https://zinwe.io now.";
            var bubble = BubbleText.Build(body);
            Lay(bubble);
            Assert.Equal(body, bubble.CopyText); // not hovered yet: the whole message
            bubble.Upgrade();
            Lay(bubble);
            Assert.Equal(body, bubble.CopyText); // nothing selected: the whole message

            bubble.Box!.SelectAll();
            Assert.Equal(body, bubble.CopyText); // everything selected: the words only, no Copy-button characters

            // Select "Monday at 11" in the board's message.
            var bubble2 = BubbleText.Build("Let’s go over the Q4 hiring plan on Monday at 11.");
            bubble2.Upgrade();
            Lay(bubble2);
            var board = bubble2.Box!;
            var start = board.Document.ContentStart.GetPositionAtOffset(0)!;
            var text = BubbleText.PlainText(board.Document.ContentStart, board.Document.ContentEnd);
            Assert.StartsWith("Let’s go over", text);
            var from = Find(board, "Monday");
            var to = from.GetPositionAtOffset("Monday at 11".Length)!;
            board.Selection.Select(from, to);
            Assert.Equal("Monday at 11", bubble2.CopyText);
            Assert.NotNull(start);
        });

        static TextPointer Find(RichTextBox box, string word)
        {
            var at = box.Document.ContentStart;
            while (at is not null)
            {
                if (at.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
                {
                    var run = at.GetTextInRun(LogicalDirection.Forward);
                    var i = run.IndexOf(word, StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        return at.GetPositionAtOffset(i)!;
                    }
                }
                at = at.GetNextContextPosition(LogicalDirection.Forward);
            }
            throw new InvalidOperationException(word + " not found");
        }
    }

    [Fact]
    public void Ctrl_C_with_everything_selected_puts_the_message_on_the_clipboard()
    {
        OnSta(() =>
        {
            const string body = "His number is +91 98204 11573. Thanks Ananya!";
            var bubble = BubbleText.Build(body);
            bubble.Upgrade();
            Lay(bubble);
            var box = bubble.Box!;
            box.SelectAll();
            Assert.True(ApplicationCommands.Copy.CanExecute(null, box));
            ApplicationCommands.Copy.Execute(null, box);
            try
            {
                Assert.Equal(body, Clipboard.GetText());
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // No clipboard on this runner (ChatLinks.Copy tolerates the same).
            }
            // Paste and cut do nothing in a message.
            Assert.False(ApplicationCommands.Paste.CanExecute(null, box));
            Assert.False(ApplicationCommands.Cut.CanExecute(null, box));
        });
    }

    [Fact]
    public void Links_emails_and_numbers_get_a_copy_button_and_mentions_are_bold()
    {
        OnSta(() =>
        {
            var bubble = BubbleText.Build("@Priya Nair send it to hr@kitecrest.in or 98204 11573 or www.zinwe.io", ["Priya Nair"]);
            Check(((TextBlock)bubble.Child).Inlines.ToList()); // before the hover
            bubble.Upgrade();
            Check(((Paragraph)bubble.Box!.Document.Blocks.FirstBlock).Inlines.ToList()); // and after

            static void Check(List<Inline> inlines)
            {
                Assert.Equal(3, inlines.OfType<Hyperlink>().Count());
                var chips = inlines.OfType<InlineUIContainer>().Select(c => Assert.IsType<CopyChip>(c.Child)).ToList();
                Assert.Equal(["Copy email address", "Copy number", "Copy link"], chips.Select(c => (string)c.ToolTip));
                Assert.Equal(FontWeights.Bold, Assert.IsType<Span>(inlines[0]).FontWeight);
            }
        });
    }

    [Theory]
    [InlineData("OK")]
    [InlineData("Great work on the photos. Let’s go over the Q4 hiring plan on Monday at 11.")]
    [InlineData("A much longer message that runs over several lines in the bubble so the wrapping has to match the old text exactly, word for word, line for line, all the way down.")]
    [InlineData("Two lines\nand a break")]
    public void It_lays_out_like_the_TextBlock_it_replaced(string body)
    {
        OnSta(() =>
        {
            var a = Lay(TeamThreadView.BodyText(body, [], 13.5));
            var b = Lay(BubbleText.Build(body, []));
            var hovered = BubbleText.Build(body, []);
            hovered.Upgrade();
            var c = Lay(hovered);
            Assert.Equal(a.Height, b.Height, 0.5); // the same lines
            Assert.Equal(a.Width, b.Width, 0.5);
            Assert.Equal(a.Height, c.Height, 0.5); // and still after the hover
            Assert.InRange(c.Width, a.Width - 0.5, a.Width + 3); // never wider than its words (+ the caret column)
        });
    }

    /// <summary>The pixels of <paramref name="el"/> drawn on white in a 264 px column.</summary>
    private static (int W, int H, byte[] Px) Draw(FrameworkElement el)
    {
        var host = new Border { Width = 264, Background = System.Windows.Media.Brushes.White, Child = el };
        host.SetResourceReference(TextElement.FontFamilyProperty, "Zinwe.Font");
        host.Measure(new Size(264, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();
        var w = (int)Math.Ceiling(host.ActualWidth);
        var h = (int)Math.Ceiling(host.ActualHeight);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(host);
        var px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        if (Environment.GetEnvironmentVariable("ZINWE_BUBBLE_SHOTS") is { Length: > 0 } dir)
        {
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var f = System.IO.File.Create(System.IO.Path.Combine(dir, $"{el.GetType().Name}-{w}x{h}-{Guid.NewGuid():N}.png"));
            enc.Save(f);
        }
        return (w, h, px);
    }

    [Theory]
    [InlineData("OK")]
    [InlineData("Great work on the photos. Let’s go over the Q4 hiring plan on Monday at 11.")]
    [InlineData("Two lines\nand a break, the second one a little longer than the first")]
    public void It_draws_the_same_pixels_as_the_TextBlock_it_replaced(string body)
    {
        OnSta(() =>
        {
            var old = Draw(TeamThreadView.BodyText(body, [], 13.5));
            var hovered = BubbleText.Build(body, []);
            hovered.Upgrade();
            Same(old, Draw(BubbleText.Build(body, [])), "before the hover");
            Same(old, Draw(hovered), "after the hover");
        });
    }

    private void Same((int W, int H, byte[] Px) old, (int W, int H, byte[] Px) now, string when)
    {
            Assert.Equal((old.W, old.H), (now.W, now.H));
            var differ = 0;
            for (var i = 0; i < old.Px.Length; i += 4)
            {
                if (Math.Abs(old.Px[i] - now.Px[i]) > 24 || Math.Abs(old.Px[i + 1] - now.Px[i + 1]) > 24 || Math.Abs(old.Px[i + 2] - now.Px[i + 2]) > 24)
                {
                    differ++;
                }
            }
            output.WriteLine($"{when}: {differ} of {old.Px.Length / 4} pixels differ");
            Assert.True(differ <= old.Px.Length / 4 / 100, $"{when}: {differ} pixels differ"); // same words in the same places
    }

    // Times the 500-line thread four ways (best of 3 each) on this STA thread.
    private (long Before, long BeforeLinks, long Plain, long Links, long Worst) Time500()
    {
        long Time(Func<int, FrameworkElement> make)
        {
            var watch = Stopwatch.StartNew();
            var panel = new StackPanel { Width = 264 };
            for (var i = 0; i < 500; i++)
            {
                panel.Children.Add(make(i));
            }
            panel.Measure(new Size(264, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
            return watch.ElapsedMilliseconds;
        }
        // The best of 3 runs: one slow run (GC, another build on this PC) says nothing about the code.
        long Best(Func<int, FrameworkElement> make) => Enumerable.Range(0, 3).Min(_ => Time(make));
        Time(i => BubbleText.Build("warm up https://zinwe.io 98204 10000 @Priya", ["Priya Nair"])); // JIT
        Time(i => BubbleText.Build("warm up https://zinwe.io 98204 10000"));
        // Team chat as it was: a TextBlock with bold "@Name"s and no links.
        var before = Best(i => TeamThreadView.BodyText($"Line {i}: thanks @Priya, the photos are in the shared folder now.", ["Priya Nair"], 13.5));
        // The admin chat as it was: a TextBlock with links (admin lines have no "@Name"s).
        var beforeLinks = Best(i =>
        {
            var t = new TextBlock { FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
            ChatLinks.SetText(t, $"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000}");
            return t;
        });
        var plain = Best(i => BubbleText.Build($"Line {i}: thanks @Priya, the photos are in the shared folder now.", ["Priya Nair"]));
        var links = Best(i => BubbleText.Build($"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000}"));
        // The worst case, a team line with a link, a number and an "@Name" on every one of 500 lines: a bold run next
        // to the Copy buttons makes WPF's text layout about 2x slower. Reported (wave1-win.md), not held to 1 s.
        var worst = Best(i => BubbleText.Build($"Line {i}: see https://zinwe.io/{i} or call 98204 1{i:0000} @Priya", ["Priya Nair"]));
        output.WriteLine($"500 lines laid out (best of 3): team chat TextBlock {before} ms, BubbleText {plain} ms; admin chat with a link and a number each: TextBlock {beforeLinks} ms, BubbleText {links} ms; team line with link, number and @Name each: BubbleText {worst} ms");
        return (before, beforeLinks, plain, links, worst);
    }

    // Always runs (load-proof: each against its own TextBlock baseline, timed in the same run on the same CPU): the
    // bubbles cost at most about twice today's text (measured 1.0-1.5x), the worst case at most 4x. It used to sit in
    // the Timing test only, so a normal run never checked it (wave 15 review).
    [Fact]
    public void A_500_line_thread_costs_at_most_about_twice_todays_text()
    {
        OnSta(() =>
        {
            var t = Time500();
            Assert.True(t.Plain < t.Before * 2 + 250, $"team {t.Plain} ms vs TextBlock {t.Before} ms");
            Assert.True(t.Links < t.BeforeLinks * 2 + 250, $"admin with links {t.Links} ms vs TextBlock {t.BeforeLinks} ms");
            Assert.True(t.Worst < t.BeforeLinks * 4 + 500, $"worst case {t.Worst} ms vs {t.BeforeLinks} ms"); // no worse than today's figure
        });
    }

    // Spec W1's wall-clock limit (a 500-line thread opens in under 1 s on the dev PC; the worst case is accepted at
    // 1.4 s, DECISIONS L31). A Timing test (L80): it runs apart, on a quiet PC.
    [TimingFact]
    [Trait("Category", Timing.Category)]
    public void A_500_line_thread_builds_quickly()
    {
        OnSta(() =>
        {
            var t = Time500();
            Assert.True(t.Plain < 1000 && t.Links < 1000, $"team {t.Plain} ms, admin with links {t.Links} ms (spec: under 1 s)");
            Assert.True(t.Worst < 1400, $"worst case {t.Worst} ms (DECISIONS L31: 1.4 s)");
        });
    }

    // ---- The team line menu --------------------------------------------------------------------------------------

    private static TeamLine Line(long id, bool mine, bool deleted = false, bool sending = false) =>
        new(new TeamMessage(id, "member", mine ? 4 : 6, mine ? "Priya Nair" : "Emily Carter", "Hello there", Deleted: deleted, At: Now),
            mine, sending, mine ? "You" : "Emily", mine ? "PN" : "EC", CanChange: mine);

    [Fact]
    public void The_line_menu_has_Copy_first_except_on_deleted_or_unsent_lines()
    {
        OnSta(() =>
        {
            var store = new NotificationStore();
            using var watcher = new NotificationWatcher(store, TimeSpan.FromMinutes(5));
            using var model = new TrayModel(store, watcher, () => Task.FromResult<string?>(null));
            // The member's real tasks (not the Debug build's sample board, which offers no Make task), so the menu is the
            // same in Debug and Release.
            using var tasks = new TestTaskFolder();
            model.UseForPreview(new AgentStatus(AgentState.Connected, "1.6.0", "PC", 1, Now, null, OwnerName: "Ananya Rao", ChatVersion: 1), null, null,
                local: tasks.Source);
            string First(TeamLine l) => TeamThreadView.LineMenu(model, l)[0].Label;
            Assert.Equal("Copy", First(Line(91, mine: true)));
            Assert.Equal("Copy", First(Line(92, mine: false)));
            Assert.Equal("Copy", First(Line(93, mine: false) with { Message = Line(93, false).Message with { ByKind = "owner" } }));
            Assert.NotEqual("Copy", First(Line(94, mine: false, deleted: true)));
            Assert.NotEqual("Copy", First(Line(95, mine: true, sending: true)));

            // Inside the bubble: Copy (the selection), then the line's own items.
            var bubble = BubbleText.Build("Hello there", [], 13.5, b => TeamThreadView.LineMenu(model, Line(96, false), b));
            // v1.7 (TASK-04): Make task after Reply, as on the WinChat board.
            Assert.Equal(["Copy", "Reply", "Make task", "Report this message"], bubble.MenuEntries().Select(e => e.Label));
            Assert.Equal("Ctrl+C", bubble.MenuEntries()[0].Gesture);
        });
    }
}


