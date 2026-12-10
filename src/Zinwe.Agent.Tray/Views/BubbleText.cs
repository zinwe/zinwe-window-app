using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Views;

/// <summary>One item of a bubble's right-click menu: its words, what it does, and its shortcut text ("Ctrl+C").</summary>
internal sealed record MenuEntry(string Label, Action Run, string? Gesture = null);

/// <summary>
/// v1.6 (CHAT-01) · the words of a chat bubble (team, admin and task chats), selectable: drag to select, Ctrl+C copies
/// the selection, right-click → Copy (the selection, else the whole message). Links, emails and phone numbers are
/// links with a small Copy button right after them (WinChat board); "@Name" is bold orange.
/// <para>
/// Built cheap: a <see cref="TextBlock"/> (a long thread opens as fast as before). The first time the mouse comes over
/// it, it becomes a read-only, borderless <see cref="RichTextBox"/> (<see cref="Upgrade"/>) that draws the very same
/// pixels (same lines, same place, tested) and lets the member select. It never takes the composer's focus: Tab skips
/// it, and a click that selects nothing hands focus back to where it was.
/// </para>
/// </summary>
internal sealed class BubbleText : Border
{
    /// <summary>The Copy button's look: 18 px wide (the board's <c>.zw-cp</c>), a 12 px glyph.</summary>
    internal const double ChipWidth = 18, ChipHeight = 16, ChipGlyph = 12;

    /// <summary>How long a Copy button shows its tick after a click.</summary>
    internal static readonly TimeSpan CopiedFor = TimeSpan.FromSeconds(2);

    /// <summary>Two overlapping pages (24-unit, stroked): the Copy glyph.</summary>
    internal const string IcoCopy = "M9 9h10a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V10a1 1 0 0 1 1-1zM5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1";

    private readonly double _lineHeight;
    private readonly TextBlock _plain;
    private readonly Func<BubbleText, IReadOnlyList<MenuEntry>>? _lineMenu;
    private ContextMenu? _menu;

    /// <summary>The message as sent (what Copy with no selection puts on the clipboard).</summary>
    public string Body { get; }

    /// <summary>The pieces drawn (tests).</summary>
    internal IReadOnlyList<BubbleSeg> Segs { get; }

    /// <summary>The selectable box, once the mouse came over the words (null before).</summary>
    internal RichTextBox? Box { get; private set; }

    private BubbleText(string body, IReadOnlyList<BubbleSeg> segs, double size, double lineHeight, Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu)
    {
        Body = body;
        Segs = segs;
        _lineMenu = lineMenu;
        _lineHeight = lineHeight;
        HorizontalAlignment = HorizontalAlignment.Left;
        Background = Brushes.Transparent; // the whole box takes the mouse (hover upgrades it)
        AutomationProperties.SetName(this, body);

        _plain = new TextBlock { FontSize = size, LineHeight = lineHeight, TextWrapping = TextWrapping.Wrap, Cursor = Cursors.IBeam };
        _plain.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
        Fill(_plain.Inlines, segs);
        Child = _plain;

        // The menu is made on the right-button press (before it opens on the release), not for every line of a thread.
        PreviewMouseRightButtonDown += (_, _) => EnsureMenu();
        ContextMenuOpening += (_, _) => FillMenu(EnsureMenu()); // from the words or (after the upgrade) the box inside
        MouseEnter += (_, _) => Upgrade();
    }

    /// <summary>
    /// The bubble's words: <paramref name="names"/> = the people an "@Name" may point at (null = no mentions);
    /// <paramref name="lineMenu"/> fills the right-click menu (a team line's: Copy, Reply, Edit…); <paramref name="lineHeight"/>
    /// = the line height the bubble's TextBlock had (default: 19 at 13.5 px, else 1.45 × size).
    /// </summary>
    public static BubbleText Build(string body, IReadOnlyList<string>? names = null, double size = 13.5,
        Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu = null, double? lineHeight = null)
    {
        body ??= "";
        var height = lineHeight ?? (size == 13.5 ? 19 : Math.Round(size * 1.45));
        return new BubbleText(body, BubbleSegments.Segments(body, names), size, height, lineMenu);
    }

    /// <summary>
    /// v1.7 (CHAT-03) · the words of a smart bubble (<see cref="SmartBubbles.Of"/>): its pieces as classified (a code block
    /// taken out, sign-in codes and addresses marked, the tokens a chip carries without their inline Copy); Copy with no
    /// selection still takes the whole message as sent.
    /// </summary>
    public static BubbleText Build(SmartParts parts, double size = 13.5, Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu = null,
        double? lineHeight = null)
    {
        var height = lineHeight ?? (size == 13.5 ? 19 : Math.Round(size * 1.45));
        return new BubbleText(parts.Body, parts.Segs, size, height, lineMenu);
    }

    /// <summary>What Copy takes: the selected words, else the whole message.</summary>
    public string CopyText => Box is { } box && !box.Selection.IsEmpty ? PlainText(box.Selection.Start, box.Selection.End) : Body;

    /// <summary>Copy (Ctrl+C, the menu): the selection, else the whole message. False when the clipboard is busy.</summary>
    public bool CopyNow() => ChatLinks.Copy(CopyText);

    /// <summary>
    /// The right-click menu's items: Copy first (with its shortcut), then the line's own (team chat: Reply, Edit…; the
    /// line's list starts with its own Copy, <see cref="TeamThreadView.LineMenu"/>).
    /// </summary>
    internal IReadOnlyList<MenuEntry> MenuEntries() => _lineMenu?.Invoke(this) ?? [CopyEntry(() => CopyNow())];

    // v1.7 · TASK-04: line menus that keep the app's menu look (the admin chat's Copy · Reply · Make task, as the board).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Delegate, object> AppLooks = [];

    /// <summary>A line menu drawn in the app's look (Z.Menu), as the admin chat's Copy-only menu always was.</summary>
    internal static Func<BubbleText, IReadOnlyList<MenuEntry>> InAppLook(Func<BubbleText, IReadOnlyList<MenuEntry>> menu)
    {
        AppLooks.AddOrUpdate(menu, true);
        return menu;
    }

    private bool AppLook => _lineMenu is null || AppLooks.TryGetValue(_lineMenu, out _);

    /// <summary>"Copy  Ctrl+C".</summary>
    internal static MenuEntry CopyEntry(Action copy) => new("Copy", copy, "Ctrl+C");

    internal void FillMenu(ContextMenu menu) => Materialize(menu, MenuEntries());

    /// <summary>
    /// The right-click menu, made once: admin and task chats get the board's menu (Copy · Ctrl+C in the app's menu look);
    /// team lines add Reply, Edit, Delete and Report, as their line menu always had, in the same (theme) look as before.
    /// It hangs on the words, or on the selectable box once there is one.
    /// </summary>
    internal ContextMenu EnsureMenu()
    {
        if (_menu is null)
        {
            _menu = new ContextMenu { Style = AppLook ? Application.Current?.TryFindResource("Z.Menu") as Style : null };
            if (Box is { } box)
            {
                box.ContextMenu = _menu;
            }
            else
            {
                ContextMenu = _menu;
            }
        }
        return _menu;
    }

    /// <summary>
    /// v1.7 · for a bubble with no words (only a code block): <paramref name="host"/> carries this line's right-click menu
    /// (the same items, filled again each time it opens), as the words would.
    /// </summary>
    internal void LendMenuTo(FrameworkElement host)
    {
        host.SetValue(LentFromProperty, this);
        // Made on the right-button press (as on the words), filled each time it opens.
        host.PreviewMouseRightButtonDown += (_, _) =>
            host.ContextMenu ??= new ContextMenu { Style = AppLook ? Application.Current?.TryFindResource("Z.Menu") as Style : null };
        host.ContextMenuOpening += (_, _) =>
        {
            if (host.ContextMenu is { } menu)
            {
                Materialize(menu, MenuEntries());
            }
        };
    }

    /// <summary>The words whose menu an element carries (<see cref="LendMenuTo"/>).</summary>
    internal static readonly DependencyProperty LentFromProperty =
        DependencyProperty.RegisterAttached("LentFrom", typeof(BubbleText), typeof(BubbleText));

    /// <summary>
    /// Fill <paramref name="menu"/> with <paramref name="entries"/>. A menu in the app's look (Z.Menu) gets its items in
    /// that look (Z.MenuItem shows the shortcut from Tag); a menu without a style keeps the theme's items.
    /// </summary>
    internal static void Materialize(ContextMenu menu, IReadOnlyList<MenuEntry> entries)
    {
        menu.Items.Clear();
        var style = menu.Style is not null ? Application.Current?.TryFindResource("Z.MenuItem") as Style : null;
        foreach (var e in entries)
        {
            var item = new MenuItem { Header = e.Label };
            if (e.Gesture is { } gesture)
            {
                item.Tag = gesture;
                item.InputGestureText = gesture;
            }
            if (style is not null)
            {
                item.Style = style;
            }
            var run = e.Run;
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
    }

    /// <summary>Swap the TextBlock for the selectable box (the mouse came over it). Same pixels; idempotent.</summary>
    internal void Upgrade()
    {
        if (Box is not null)
        {
            return;
        }
        // The box measures through a TextBlock of the same words (its twin). A fresh one: a TextBlock taken out of the
        // tree before it was ever measured measures as nothing.
        var twin = new TextBlock { FontSize = _plain.FontSize, LineHeight = _lineHeight, TextWrapping = TextWrapping.Wrap };
        Fill(twin.Inlines, Segs);
        var box = new SelectableText(this, twin, _lineHeight);
        Fill(((Paragraph)box.Document.Blocks.FirstBlock).Inlines, Segs);
        Child = box;
        Box = box;
        if (_menu is not null)
        {
            ContextMenu = null; // the box carries the menu now (one menu, one owner)
            box.ContextMenu = _menu;
        }
        else
        {
            EnsureMenu(); // the box takes Shift+F10 / the menu key too: it needs its menu before any right-click
        }
    }

    /// <summary>
    /// The plain text between two points of the document: the words and line breaks, never a Copy button (copying a
    /// selection gives exactly the part the member sees selected, as plain text).
    /// </summary>
    internal static string PlainText(TextPointer from, TextPointer to)
    {
        var text = new StringBuilder();
        var at = from;
        while (at is not null && at.CompareTo(to) < 0)
        {
            switch (at.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                    var run = at.GetTextInRun(LogicalDirection.Forward);
                    var left = at.GetOffsetToPosition(to);
                    text.Append(left < run.Length ? run[..Math.Max(0, left)] : run);
                    break;
                case TextPointerContext.ElementStart when at.GetAdjacentElement(LogicalDirection.Forward) is LineBreak:
                    text.Append('\n');
                    break;
                case TextPointerContext.ElementStart when at.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer chip:
                    at = chip.ElementEnd; // skip the Copy button
                    continue;
            }
            at = at.GetNextContextPosition(LogicalDirection.Forward);
        }
        return text.ToString();
    }

    // ---- The pieces ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The inlines of <paramref name="segs"/>: words, bold "@Name"s, links each with its Copy button (v1.7: none when a chip
    /// under the bubble carries it), and sign-in codes and addresses in the link colour.
    /// </summary>
    private static void Fill(InlineCollection inlines, IReadOnlyList<BubbleSeg> segs)
    {
        foreach (var s in segs)
        {
            switch (s.Kind)
            {
                case BubbleSegKind.Text:
                    AddText(inlines, s.Text);
                    break;
                case BubbleSegKind.Mention:
                    var mention = new Span { FontWeight = FontWeights.Bold };
                    AddText(mention.Inlines, s.Text);
                    mention.SetResourceReference(TextElement.ForegroundProperty, "Z.OrangeInk");
                    inlines.Add(mention);
                    break;
                case BubbleSegKind.Otp or BubbleSegKind.Address:
                    var marked = new Span { FontWeight = FontWeights.Medium };
                    AddText(marked.Inlines, s.Text);
                    marked.SetResourceReference(TextElement.ForegroundProperty, "Z.Link");
                    inlines.Add(marked);
                    if (!s.Chipped)
                    {
                        inlines.Add(new InlineUIContainer(new CopyChip(s)) { BaselineAlignment = BaselineAlignment.Center });
                    }
                    break;
                default:
                    var token = new ChatLinkToken(s.Kind switch
                    {
                        BubbleSegKind.Url => ChatLinkKind.Url,
                        BubbleSegKind.Email => ChatLinkKind.Email,
                        _ => ChatLinkKind.Phone,
                    }, s.Text, s.Target);
                    var link = ChatLinks.LinkFor(token);
                    inlines.Add(link);
                    if (s.Chipped)
                    {
                        link.TextDecorations = null; // v1.7 board (chatSmart): a token with its chip below has no underline
                    }
                    else
                    {
                        inlines.Add(new InlineUIContainer(new CopyChip(s)) { BaselineAlignment = BaselineAlignment.Center });
                    }
                    break;
            }
        }
    }

    /// <summary>A Run per line, with a LineBreak between (a "\n" in the message).</summary>
    private static void AddText(InlineCollection inlines, string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                inlines.Add(new LineBreak());
            }
            if (lines[i].Length > 0)
            {
                inlines.Add(new Run(lines[i]));
            }
        }
    }

    /// <summary>
    /// The selectable form: a read-only, borderless <see cref="RichTextBox"/> that measures through the bubble's own
    /// TextBlock (the twin), so it keeps the TextBlock's size and line breaks, and pulls in the text view's gutter so the
    /// words sit on the same pixels.
    /// </summary>
    private sealed class SelectableText : RichTextBox
    {
        /// <summary>The text view's own gutter on each side (WPF's TextBoxView), taken back by the host's margin.</summary>
        private const double HostGutter = 5;

        private readonly BubbleText _owner;
        private readonly TextBlock _twin;
        private IInputElement? _focusBefore;
        private double _measuredFor = double.PositiveInfinity;

        public SelectableText(BubbleText owner, TextBlock twin, double lineHeight)
        {
            _owner = owner;
            _twin = twin;
            // The app runs the Fluent theme (App.xaml ThemeMode): its RichTextBox is an input box (min height, padding,
            // border, focus line). A bubble's words are none of that: no theme style, just the text host.
            OverridesDefaultStyle = true;
            Template = HostTemplate();
            MinHeight = 0;
            MinWidth = 0;
            IsReadOnly = true;
            IsDocumentEnabled = true; // links and the Copy buttons take clicks
            IsUndoEnabled = false;
            IsTabStop = false;
            AcceptsTab = false;
            BorderThickness = new Thickness(0);
            Padding = new Thickness(0);
            Background = Brushes.Transparent;
            FocusVisualStyle = null;
            CaretBrush = Brushes.Transparent;
            Cursor = Cursors.IBeam;
            FontSize = twin.FontSize;
            HorizontalAlignment = HorizontalAlignment.Left;
            SelectionOpacity = 0.4;
            SetResourceReference(SelectionBrushProperty, "Z.BubbleSelect");
            SetResourceReference(ForegroundProperty, "Z.Ink");
            AutomationProperties.SetName(this, owner.Body);

            var doc = new FlowDocument(new Paragraph { Margin = new Thickness(0), LineHeight = lineHeight })
            {
                PagePadding = new Thickness(0), LineHeight = lineHeight, TextAlignment = TextAlignment.Left,
            };
            // A FlowDocument keeps its own font and ink (Georgia, black): take the box's, so dark mode and the app font apply.
            doc.SetBinding(FlowDocument.FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = this });
            doc.SetBinding(FlowDocument.FontSizeProperty, new Binding(nameof(FontSize)) { Source = this });
            doc.SetBinding(FlowDocument.ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
            Document = doc;

            CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, e) =>
            {
                owner.CopyNow();
                e.Handled = true;
            }, (_, e) =>
            {
                e.CanExecute = true;
                e.Handled = true;
            }));
            // Nothing to cut, paste or undo in a message.
            foreach (var blocked in new[] { ApplicationCommands.Cut, ApplicationCommands.Paste, ApplicationCommands.Undo, ApplicationCommands.Redo })
            {
                CommandBindings.Add(new CommandBinding(blocked, (_, e) => e.Handled = true, (_, e) =>
                {
                    e.CanExecute = false;
                    e.Handled = true;
                }));
            }
            PreviewMouseWheel += OnWheel;
            PreviewMouseLeftButtonDown += (_, _) =>
            {
                var focused = Keyboard.FocusedElement;
                _focusBefore = ReferenceEquals(focused, this) ? _focusBefore : focused;
            };
            AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => GiveFocusBack()), handledEventsToo: true);
        }

        [ThreadStatic]
        private static ControlTemplate? _hostTemplate;

        /// <summary>The bare text host (a Decorator named PART_ContentHost: no scroller, so nothing scrolls or eats the wheel).</summary>
        private static ControlTemplate HostTemplate()
        {
            if (_hostTemplate is { } cached)
            {
                return cached;
            }
            var host = new FrameworkElementFactory(typeof(Decorator), "PART_ContentHost");
            // The text view keeps a 5 px gutter each side (for the caret): pull it out, so the words sit where the
            // TextBlock's did and get the same width to wrap in.
            host.SetValue(MarginProperty, new Thickness(-HostGutter, 0, -HostGutter, 0));
            return _hostTemplate = new ControlTemplate(typeof(RichTextBox)) { VisualTree = host };
        }

        /// <summary>
        /// Room the text host needs past the last word for the paragraph's end (about one em): without it a short line
        /// would push an empty second line. The host gets it on the right, beyond the box; it holds no ink.
        /// </summary>
        private double EndRoom => Math.Ceiling(FontSize * 1.3);

        protected override Size MeasureOverride(Size constraint)
        {
            _twin.FontFamily = FontFamily;
            _twin.Measure(new Size(constraint.Width, double.PositiveInfinity));
            // A hair more than the TextBlock needs: any width from the TextBlock's own up to the bubble's breaks at the
            // same words, so the lines (and the height) are the TextBlock's.
            var width = Math.Min(constraint.Width, Math.Ceiling(_twin.DesiredSize.Width) + 2);
            _measuredFor = constraint.Width;
            base.MeasureOverride(new Size(Math.Min(constraint.Width, width + EndRoom), double.PositiveInfinity));
            return new Size(width, _twin.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size arrangeBounds)
        {
            base.ArrangeOverride(new Size(Math.Min(Math.Max(_measuredFor, arrangeBounds.Width), arrangeBounds.Width + EndRoom), arrangeBounds.Height));
            return arrangeBounds;
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled)
            {
                return;
            }
            // The box would eat the wheel: hand it to the thread's scroller.
            e.Handled = true;
            if (VisualTreeHelper.GetParent(_owner) is UIElement parent)
            {
                parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
            }
        }

        /// <summary>A click that selected nothing: the composer (or whatever had the focus) gets it back.</summary>
        private void GiveFocusBack()
        {
            if (!Selection.IsEmpty || _focusBefore is not UIElement before || ReferenceEquals(before, this) || !before.IsVisible)
            {
                return;
            }
            Dispatcher.BeginInvoke(() =>
            {
                if (Selection.IsEmpty && IsKeyboardFocused)
                {
                    Keyboard.Focus(before);
                }
            }, DispatcherPriority.Input);
        }
    }
}
