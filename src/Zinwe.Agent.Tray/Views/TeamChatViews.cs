using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Tasks;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.4 · the Chat tab's list, phone-like (prototype WinApp board): a grey "Search chats and people" field, the pill chips
/// All · Unread · Groups, then taller rows: the admin chat pinned on top, groups, direct chats and the teammates not
/// written to yet ("Say hi to Fatima"). A row's ⋯ shows only on hover (Pin · Mark as read/unread · Mute · Report).
/// </summary>
public sealed class ChatListView : UserControl
{
    private readonly TextBox _search;
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _rows = new();
    private readonly TextBlock _empty;
    private readonly TextBlock _alone;
    private string _shown = "";

    public ChatListView()
    {
        _search = new TextBox { Style = (Style)Application.Current.FindResource("Z.TvSearch"), Tag = "Search chats and people", Margin = new Thickness(12, 10, 12, 0) };
        AutomationProperties.SetName(_search, "Search chats and people");
        _search.TextChanged += (_, _) => Model?.SetChatQuery(_search.Text);
        _empty = Ui.Text("", 13, fg: "Z.Muted", wrap: true);
        _empty.Margin = new Thickness(24, 30, 24, 0);
        _empty.TextAlignment = TextAlignment.Center;
        // v1.4.2: a member in no group and with no teammates yet still gets the list (their admin on top) and this note.
        _alone = Ui.Text("No groups yet. Your admin can add you to one.", 13, fg: "Z.Muted", wrap: true);
        _alone.Margin = new Thickness(24, 24, 24, 0);
        _alone.TextAlignment = TextAlignment.Center;
        _alone.Visibility = Visibility.Collapsed;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.Children.Add(_search);
        var chipRow = Tv.ChipRow(_chips);
        chipRow.Margin = new Thickness(12, 8, 12, 4);
        AutomationProperties.SetName(_chips, "Show");
        Grid.SetRow(chipRow, 1);
        grid.Children.Add(chipRow);
        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 16) };
        list.Children.Add(_rows);
        list.Children.Add(_empty);
        list.Children.Add(_alone);
        var scroll = new ScrollViewer { Content = list, Style = (Style)Application.Current.FindResource("Z.Scroll") };
        Grid.SetRow(scroll, 2);
        grid.Children.Add(scroll);
        Content = grid;
    }

    public TrayModel? Model { get; set; }

    public void FocusSearch() => Dispatcher.BeginInvoke(() => _search.Focus(), DispatcherPriority.Input);

    public void Render()
    {
        if (Model is not { } m)
        {
            return;
        }
        if (_search.Text != m.ChatQuery && !_search.IsKeyboardFocused)
        {
            _search.Text = m.ChatQuery;
        }
        var rows = m.ChatRows;
        var alone = m.ChatAlone && m.ChatFilter == ChatChip.All && m.ChatQuery.Trim().Length == 0;
        var sig = string.Join("#", rows) + $"|{m.ChatFilter}|{m.ConvMenu}|{m.ChatUnreadRows}|{m.ChatGroupCount}|{alone}|{m.Now:yyyyMMddHHmm}";
        if (sig == _shown)
        {
            return;
        }
        _shown = sig;
        _chips.Children.Clear();
        _chips.Children.Add(Tv.Chip("All", 0, m.ChatFilter == ChatChip.All, () => m.SetChatFilter(ChatChip.All)));
        _chips.Children.Add(Tv.Chip("Unread", m.ChatUnreadRows, m.ChatFilter == ChatChip.Unread, () => m.SetChatFilter(ChatChip.Unread)));
        _chips.Children.Add(Tv.Chip("Groups", m.ChatGroupCount, m.ChatFilter == ChatChip.Groups, () => m.SetChatFilter(ChatChip.Groups)));
        _rows.Children.Clear();
        foreach (var r in rows)
        {
            _rows.Children.Add(Row(m, r));
        }
        _empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _alone.Visibility = alone ? Visibility.Visible : Visibility.Collapsed;
        _empty.Text = m.ChatFilter == ChatChip.Unread && m.ChatQuery.Trim().Length == 0 ? "No unread chats."
            : m.ChatFilter == ChatChip.Groups && m.ChatQuery.Trim().Length == 0 ? "You're not in a group yet."
            : $"No chats match “{m.ChatQuery.Trim()}”.";
    }

    private static FrameworkElement Row(TrayModel m, ChatRowView r)
    {
        var bold = r.Unread > 0 || r.Marked;
        var grid = new Grid { Margin = new Thickness(16, 10, 8, 10), MinHeight = 46 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        // Avatar: initials on a tint, a group icon, a presence dot.
        var av = new Grid { Width = 44, Height = 44, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var disc = new Border { CornerRadius = new CornerRadius(22), BorderThickness = new Thickness(1) }
            .Res(Border.BackgroundProperty, r.IsAdmin ? "Z.OrangeTint" : r.IsGroup ? "Z.OkTint" : "Z.Fill").Res(Border.BorderBrushProperty, "Z.Line");
        disc.Child = r.IsGroup
            ? Ui.Glyph(Tv.IcoGroup, 20, "Z.Ok", 2)
            : new TextBlock { Text = r.Initials, FontSize = 14, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                .Res(TextBlock.ForegroundProperty, r.IsAdmin ? "Z.OrangeInk" : "Z.Ink");
        if (disc.Child is FrameworkElement glyph)
        {
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.VerticalAlignment = VerticalAlignment.Center;
        }
        av.Children.Add(disc);
        if (r.Status is { Length: > 0 } status)
        {
            var dot = new Border
            {
                Width = 11, Height = 11, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 1, 1),
            }.Res(Border.BackgroundProperty, status.Contains("break", StringComparison.OrdinalIgnoreCase) ? "Z.Warn" : "Z.Ok")
             .Res(Border.BorderBrushProperty, "Z.Surface");
            dot.ToolTip = status;
            av.Children.Add(dot);
        }
        grid.Children.Add(av);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Ui.Text(r.Name, 14.5, bold ? FontWeights.Bold : FontWeights.SemiBold, trim: true));
        var line = Ui.Text(r.Line, 13, bold ? FontWeights.Medium : FontWeights.Normal, bold ? "Z.Ink" : r.LineMuted ? "Z.Muted" : "Z.Ink2", trim: true);
        var lineRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        lineRow.ColumnDefinitions.Add(new ColumnDefinition());
        lineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lineRow.Children.Add(line);
        if (r.Mention)
        {
            // v1.4.1: someone named you here (prototype: an orange "@" after the line).
            var at = new Border { Width = 17, Height = 17, CornerRadius = new CornerRadius(9), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = Ui.Text("@", 11, FontWeights.ExtraBold, "Z.OnOrange").Centered() }.Res(Border.BackgroundProperty, "Z.Orange");
            ((TextBlock)at.Child).HorizontalAlignment = HorizontalAlignment.Center;
            at.ToolTip = "You were mentioned";
            AutomationProperties.SetName(at, "You were mentioned");
            Grid.SetColumn(at, 1);
            lineRow.Children.Add(at);
        }
        texts.Children.Add(lineRow);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        var top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (r.Pinned && !r.IsAdmin || r.IsAdmin)
        {
            var pin = Ui.Glyph(Tv.IcoPin, 12, "Z.Muted", 2);
            pin.Margin = new Thickness(0, 0, 6, 0);
            pin.VerticalAlignment = VerticalAlignment.Center;
            top.Children.Add(pin);
        }
        if (r.Time.Length > 0)
        {
            top.Children.Add(Ui.Text(r.Time, 12, bold ? FontWeights.SemiBold : FontWeights.Normal, bold ? "Z.Orange" : "Z.Muted"));
        }
        side.Children.Add(top);
        if (bold)
        {
            var badge = new Border
            {
                MinWidth = 18, Height = 18, CornerRadius = new CornerRadius(9), Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = Ui.Text(r.Unread > 0 ? (r.Unread > 9 ? "9+" : r.Unread.ToString(CultureInfo.InvariantCulture)) : "", 10.5, FontWeights.ExtraBold, "Z.OnOrange"),
            }.Res(Border.BackgroundProperty, "Z.Orange");
            ((TextBlock)badge.Child).HorizontalAlignment = HorizontalAlignment.Center;
            if (r.Unread == 0)
            {
                badge.MinWidth = 10;
                badge.Height = 10;
                badge.Padding = new Thickness(0);
            }
            side.Children.Add(badge);
        }
        if (r.Muted)
        {
            side.Children.Add(Ui.Text("Muted", 11, fg: "Z.Muted"));
        }
        Grid.SetColumn(side, 2);
        grid.Children.Add(side);

        var row = new Grid();
        var main = Tv.Bare(grid, () => m.OpenConv(r.Key), $"{r.Name}{(r.Unread > 0 ? $", {r.Unread} unread" : "")}{(r.Mention ? ", you were mentioned" : "")}{(r.Pinned || r.IsAdmin ? ", pinned" : "")}. {r.Line}");
        row.Children.Add(main);

        // ⋯ only on hover (or while its menu is open), so the rows stay calm.
        var menuOpen = m.ConvMenu == r.Key;
        var more = Tv.Icon(Tv.IcoMore, () => m.ToggleConvMenu(r.Key), "More for " + r.Name, menuOpen ? "Z.Fill" : "Transparent", 16, "Z.Ink2", 3);
        more.HorizontalAlignment = HorizontalAlignment.Right;
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Margin = new Thickness(0, 0, 4, 0);
        more.Opacity = menuOpen ? 1 : 0;
        more.GotKeyboardFocus += (_, _) => more.Opacity = 1;
        more.LostKeyboardFocus += (_, _) => more.Opacity = menuOpen ? 1 : 0;
        row.MouseEnter += (_, _) =>
        {
            more.Opacity = 1;
            row.SetResourceReference(Panel.BackgroundProperty, "Z.Hover");
        };
        row.MouseLeave += (_, _) =>
        {
            more.Opacity = menuOpen ? 1 : 0;
            row.Background = Brushes.Transparent;
        };
        row.Background = Brushes.Transparent;
        row.Children.Add(more);

        if (!menuOpen)
        {
            return row;
        }
        var items = new List<(string Label, bool Red, Action Run)>();
        if (!r.IsAdmin)
        {
            items.Add((r.Pinned ? "Unpin" : "Pin to top", false, () => m.TogglePin(r.Key)));
        }
        items.Add((r.Unread > 0 || r.Marked ? "Mark as read" : "Mark as unread", false, () => m.ToggleUnread(r)));
        items.Add((r.Muted ? "Unmute" : "Mute", false, () => m.ToggleMute(r.Key)));
        if (!r.IsAdmin && !r.IsGroup && ChatKeys.Parse(r.Key) is ("conv", _))
        {
            items.Add(("Report " + r.Name.Split(' ')[0], true, () => m.OpenReport(r.Key, null)));
        }
        var pop = new StackPanel { Margin = new Thickness(4) };
        foreach (var (label, red, run) in items)
        {
            var cell = new Border { Padding = new Thickness(12, 0, 14, 0), MinHeight = 38, CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Child = Ui.Text(label, 13.5, fg: red ? "Z.RedText" : "Z.Ink") };
            ((TextBlock)cell.Child).VerticalAlignment = VerticalAlignment.Center;
            var b = Tv.Bare(cell, run, label);
            b.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "Z.Hover");
            b.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
            pop.Children.Add(b);
        }
        var card = new Border
        {
            Child = pop, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, -8, 14, 6), MinWidth = 170,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.16, Direction = 270 },
        }.Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, "Z.Line");
        card.Loaded += (_, _) => pop.Children.OfType<Button>().FirstOrDefault()?.Focus();
        var wrap = new StackPanel();
        wrap.Children.Add(row);
        wrap.Children.Add(card);
        return wrap;
    }
}

/// <summary>
/// v1.4 · a group or direct chat (prototype WinApp board): date lines, the other people's bubbles with their names in a
/// group, the member's own on the right with "Seen by N", quoted replies, task cards with the thread footer, system lines,
/// Reply and Report on a line, and the composer (read-only note in an announce group). The report card sits over it.
/// </summary>
public sealed class TeamThreadView : UserControl
{
    private readonly StackPanel _lines = new() { Margin = new Thickness(12, 8, 12, 12) };
    private readonly ScrollViewer _scroll;
    private readonly Border _composer = new() { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 8, 12, 10) };
    private readonly ContentControl _overlay = new() { Focusable = false };
    private readonly TextBox _input;
    // v1.7: the composer's own parts, made once and never moved (a held mic keeps the mouse whatever redraws): the top
    // (reply / edit chip, @ list, send tray: rebuilt), the row (box + recording bar · 📎 · Send / mic) and the voice line.
    private readonly StackPanel _composerRoot = new();
    private readonly StackPanel _composerTop = new();
    private readonly Grid _composerRow = new();
    private readonly ContentControl _attachHost = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ContentControl _dropHost = new() { Focusable = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _cantPost = Ui.Text("", 13, fg: "Z.Muted", wrap: true);
    private Button? _send;
    private MicButton? _mic;
    private RecordingBar? _recording;
    private string _shown = "";
    private int _lastCount = -1;
    private string? _lastKey;
    private long? _editingId;
    private int _pages; // v1.7 (L31): "Show earlier messages" presses in this thread
    private double? _keepFromBottom; // where the reader was, kept while earlier lines come in above
    private bool _atBottom = true; // the reader is at the newest line

    // v1.4.1 · the "@" list over the composer: the group's people filtered by what follows the "@".
    private readonly Border _mentionBox = new() { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8),
        Padding = new Thickness(4), Visibility = Visibility.Collapsed };
    private readonly StackPanel _mentionRows = new();
    private IReadOnlyList<TeamMember> _mentionPeople = [];
    private (int At, string Query)? _mentionQuery;
    private int _mentionIndex;
    private int _mentionDismissedAt = -1;

    public TeamThreadView()
    {
        _scroll = new ScrollViewer { Content = _lines, Style = (Style)Application.Current.FindResource("Z.Scroll") };
        _scroll.ScrollChanged += (_, _) => _atBottom = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 24;
        _composer.SetResourceReference(Border.BorderBrushProperty, "Z.Line");
        _composer.SetResourceReference(Border.BackgroundProperty, "Z.Surface");
        _mentionBox.SetResourceReference(Border.BackgroundProperty, "Z.Surface");
        _mentionBox.SetResourceReference(Border.BorderBrushProperty, "Z.Line");
        _mentionBox.Child = _mentionRows;
        AutomationProperties.SetName(_mentionBox, "People you can mention");
        _input = Tv.Field("Message · Shift+Enter for a new line", multiLine: true, aria: "Message");
        _input.MinHeight = 44;
        // Registered before Enter-sends, so Enter / Tab pick a name while the list is open.
        _input.PreviewKeyDown += OnMentionKey;
        _input.TextChanged += (_, _) => UpdateMentions();
        _input.SelectionChanged += (_, _) => UpdateMentions();
        // v1.5: Enter with a picked file sends it (the text, even none, is its caption); Enter-sends ignores an empty box.
        _input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && Model is { } fm && TrySendFile(fm, _input.Text))
            {
                e.Handled = true;
                _input.Text = "";
            }
        };
        Tv.EnterSends(_input, text =>
        {
            if (Model?.SendTeam(text) == false)
            {
                _input.Text = text;
            }
        });
        _input.TextChanged += (_, _) =>
        {
            if (Model is { } vm)
            {
                RenderVoice(vm); // typing swaps the mic for Send, an empty box brings it back
            }
        };
        _composerRow.ColumnDefinitions.Add(new ColumnDefinition());
        _composerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _composerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _composerRow.Children.Add(_input);
        _attachHost.Margin = new Thickness(4, 0, 0, 2);
        Grid.SetColumn(_attachHost, 1);
        _composerRow.Children.Add(_attachHost);
        _cantPost.TextAlignment = TextAlignment.Center;
        _cantPost.Margin = new Thickness(8, 6, 8, 6);
        _composerRoot.Children.Add(_composerTop);
        _composerRoot.Children.Add(_composerRow);
        _composer.Child = _composerRoot;
        // v1.7 (CHAT-04): Esc while recording throws the note away (nothing is sent).
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Model is { } vm && vm.IsRecording(vm.ChatOpen))
            {
                e.Handled = true;
                vm.CancelVoice();
            }
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(_scroll);
        grid.Children.Add(_dropHost); // v1.7 (WA-03): the drop zone over the thread (chatDrop)
        Grid.SetRow(_composer, 1);
        grid.Children.Add(_composer);
        Grid.SetRowSpan(_overlay, 2);
        grid.Children.Add(_overlay);
        Content = grid;
        // v1.7 (WA-03): drag files onto the thread, or paste a copied file or picture, and they wait in the send tray.
        DropPaste.Wire(this, _dropHost, () => Model is { FilesOn: true, TeamEditing: null, ChatOpen: { } key } m && m.ThreadPosting.CanPost
            && !m.IsRecording(key) ? DropPaste.Zone(DropPaste.ChatDropTitle(m.ThreadFirstName), DropPaste.ChatDropNote, DropPaste.PasteNote) : null,
            files => DropInto(files));
        DropPaste.WirePaste(_input, () => Model is { FilesOn: true, TeamEditing: null } m && m.ThreadPosting.CanPost,
            () => Model?.PastedFolder ?? System.IO.Path.GetTempPath(), files => DropInto(files), say => Model?.SayPaste(say));
    }

    private void DropInto(IReadOnlyList<string> files)
    {
        if (Model is { ChatOpen: { } key } m)
        {
            m.Attach(key, files);
        }
    }

    public TrayModel? Model { get; set; }

    public void FocusComposer() => Dispatcher.BeginInvoke(() => _input.Focus(), DispatcherPriority.Input);

    public void Render()
    {
        if (Model is not { } m)
        {
            return;
        }
        _scroll.Background = ChatPatternBrush.For(m.ChatPattern);
        var lines = TrayModel.Batched(m.TeamThread); // v1.5: photos and videos sent together are one grid
        var (canPost, note) = m.ThreadPosting;
        if (m.TeamEditing?.Id != _editingId)
        {
            // v1.4.1: Edit puts the line's words in the composer; Cancel (or Save) empties it again.
            if (m.TeamEditing is { } editing)
            {
                _input.Text = editing.Body;
                _input.CaretIndex = _input.Text.Length;
            }
            else if (_editingId is not null)
            {
                _input.Text = "";
            }
            _editingId = m.TeamEditing?.Id;
        }
        if (m.ChatOpen != _lastKey)
        {
            _pages = 0; // another thread: its newest lines first
        }
        else if (_pages > 0 && _atBottom && _keepFromBottom is null)
        {
            // L31: back at the newest line, the earlier windows fold away again, so an opened-up thread never stays
            // expensive to draw.
            _pages = 0;
        }
        var from = ThreadWindow.Start(lines.Count, _pages);
        var drawn = lines.Skip(from).ToList();
        // Only the cards of this thread's drawn links, and the minute only when a drawn task card can show it ("Undo
        // m:ss", due times); else the day (Today / Yesterday lines). A card for another thread or a new minute does not
        // draw this one again.
        var clock = drawn.Any(l => l.Message.TaskId is not null)
            ? m.Now.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)
            : m.Now.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var cards = m.CardsSignature(drawn.Select(LineText), m.MentionNames);
        var sig = m.ChatOpen + "|" + m.FilesSignature + $"|{cards}|{_pages}|" + string.Join("#", lines)
            + $"|{m.TeamReplyTo?.Id}|{m.TeamEditing?.Id}|{m.DeleteAsk?.Id}|{canPost}|{m.Report}|{clock}|{m.ChatPattern}|"
            + string.Join(",", m.MentionNames) + "|"
            + string.Join(",", lines.Where(l => l.Message.TaskId is not null).Select(l => l.Message.TaskId is { } id && m.ItemByRemote(id) is { } i
                ? System.Text.Json.JsonSerializer.Serialize(i.Task) + m.TaskChatSummary(i) : ""));
        if (sig != _shown)
        {
            _shown = sig;
            BuildLines(m, lines);
            BuildComposer(m, canPost, note);
            BuildReport(m);
            if (m.Report is null)
            {
                BuildDelete(m);
            }
            var newKey = _lastKey != m.ChatOpen;
            if (newKey || lines.Count != _lastCount)
            {
                var atEnd = newKey || _scroll.VerticalOffset >= _scroll.ScrollableHeight - 24;
                if (atEnd)
                {
                    Dispatcher.BeginInvoke(_scroll.ScrollToEnd, DispatcherPriority.Loaded);
                }
            }
            else if (_keepFromBottom is { } keep)
            {
                // Earlier lines came in above: the line the reader was on stays where it was.
                Dispatcher.BeginInvoke(() =>
                {
                    _scroll.UpdateLayout();
                    _scroll.ScrollToVerticalOffset(Math.Max(0, _scroll.ExtentHeight - keep));
                }, DispatcherPriority.Loaded);
            }
            _keepFromBottom = null;
            _lastCount = lines.Count;
            _lastKey = m.ChatOpen;
        }
        else
        {
            RenderVoice(m); // a recording started, moved on or ended: only the composer's row changes
        }
    }

    /// <summary>The lines drawn now (after "Show earlier messages" presses): tests.</summary>
    internal int DrawnFrom { get; private set; }

    /// <summary>"Show earlier messages": one more window of older lines, the reader's place kept.</summary>
    internal void ShowEarlier()
    {
        _keepFromBottom = _scroll.ExtentHeight - _scroll.VerticalOffset;
        _atBottom = false;
        _pages++;
        Render();
    }

    /// <summary>How many times the lines were drawn (tests: what does and doesn't draw a thread again).</summary>
    internal int Builds { get; private set; }

    private void BuildLines(TrayModel m, IReadOnlyList<TeamLine> lines)
    {
        Builds++;
        _lines.Children.Clear();
        var group = m.OpenConversation?.IsGroup ?? false;
        if (lines.Count == 0)
        {
            var (title, _) = m.ThreadHeader;
            var hi = Ui.Text(group ? "No messages yet. Say hello to the group." : $"Say hi to {title.Split(' ')[0]}.", 13, fg: "Z.Muted", wrap: true);
            hi.TextAlignment = TextAlignment.Center;
            hi.Margin = new Thickness(20, 40, 20, 0);
            _lines.Children.Add(hi);
            return;
        }
        DateOnly? lastDay = null;
        var names = m.MentionNames;
        var lastSeen = lines.Select((l, i) => (l, i)).LastOrDefault(x => x.l.Mine && !x.l.Sending).i;
        var lastMine = lines.Select((l, i) => (l, i)).LastOrDefault(x => x.l.Mine).i;
        // v1.7 (L31): a long thread draws its newest lines; "Show earlier messages" adds the ones before.
        var from = ThreadWindow.Start(lines.Count, _pages);
        DrawnFrom = from;
        if (from > 0)
        {
            _lines.Children.Add(EarlierButton(ShowEarlier));
        }
        for (var i = from; i < lines.Count; i++)
        {
            var l = lines[i];
            var day = DateOnly.FromDateTime(l.Message.At.ToLocalTime().DateTime);
            if (l.Message.At != default && day != lastDay)
            {
                _lines.Children.Add(DateLine(day, m.Now));
                lastDay = day;
            }
            var prev = i > from ? lines[i - 1] : null; // the first drawn line starts a run (its sender's name in a group)
            var next = i < lines.Count - 1 ? lines[i + 1] : null;
            if (l.Message.System)
            {
                // v1.4.2: centred, wraps onto up to three lines (as in the admin chat), never cut at the edge.
                var sys = ChatView.NoticeLine(l.Message.Body, null);
                sys.Margin = new Thickness(12, 8, 12, 8);
                _lines.Children.Add(sys);
                continue;
            }
            if (l.Message.TaskId is { } taskId)
            {
                if (m.ItemByRemote(taskId) is { } item)
                {
                    var card = TaskCardV2.Build(item, m, thread: true);
                    card.Margin = new Thickness(0, 8, 0, 8); // at the left margin, as in the prototype
                    _lines.Children.Add(card);
                }
                else
                {
                    var t = Ui.Text($"{l.Who} posted a task for the group.", 12, fg: "Z.Muted");
                    t.HorizontalAlignment = HorizontalAlignment.Center;
                    t.Margin = new Thickness(0, 8, 0, 8);
                    _lines.Children.Add(t);
                }
                continue;
            }
            var firstOfRun = prev is null || prev.Mine != l.Mine || prev.Who != l.Who || prev.Message.TaskId is not null || prev.Message.System;
            var lastOfRun = next is null || next.Mine != l.Mine || next.Who != l.Who || next.Message.TaskId is not null || next.Message.System;
            _lines.Children.Add(Bubble(m, l, group && firstOfRun && !l.Mine, lastOfRun, l.Mine && i == lastMine && i == lastSeen, group, names));
        }
    }

    /// <summary>"Show earlier messages", centred over the first drawn line (admin, team and task chats).</summary>
    internal static FrameworkElement EarlierButton(Action show)
    {
        var b = Ui.Button(ThreadWindow.ShowEarlier, "Z.TextAction", show, ThreadWindow.ShowEarlier);
        b.HorizontalAlignment = HorizontalAlignment.Center;
        b.Margin = new Thickness(0, 4, 0, 8);
        return b;
    }

    private static FrameworkElement DateLine(DateOnly day, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime);
        var text = day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString("ddd, d MMM", CultureInfo.InvariantCulture);
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center }.Res(Border.BackgroundProperty, "Z.Line"));
        var t = Ui.Text(text, 12, fg: "Z.Muted");
        t.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(t, 1);
        grid.Children.Add(t);
        var r = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center }.Res(Border.BackgroundProperty, "Z.Line");
        Grid.SetColumn(r, 2);
        grid.Children.Add(r);
        return grid;
    }

    /// <summary>A line's words with every "@Name" in a stronger style (v1.4.1).</summary>
    internal static TextBlock BodyText(string body, IReadOnlyList<string> names, double size = 14)
    {
        var t = new TextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = size == 13.5 ? 19 : Math.Round(size * 1.45) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
        var pos = 0;
        foreach (var s in Mentions.Find(body, names))
        {
            if (s.Start > pos)
            {
                t.Inlines.Add(new Run(body[pos..s.Start]));
            }
            var at = new Run(body.Substring(s.Start, s.Length)) { FontWeight = FontWeights.Bold };
            at.SetResourceReference(TextElement.ForegroundProperty, "Z.OrangeInk");
            t.Inlines.Add(at);
            pos = s.Start + s.Length;
        }
        if (pos < body.Length)
        {
            t.Inlines.Add(new Run(body[pos..]));
        }
        return t;
    }

    private static FrameworkElement Bubble(TrayModel m, TeamLine l, bool showName, bool lastOfRun, bool showSeen, bool group, IReadOnlyList<string> names)
    {
        var msg = l.Message;
        var column = new StackPanel { MaxWidth = 288, HorizontalAlignment = l.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        var inner = new StackPanel();
        if (showName)
        {
            inner.Children.Add(Ui.Text(l.Who, 12.5, FontWeights.Bold, msg.ByOwner ? "Z.OrangeInk" : "Z.Ok"));
        }
        if (msg.ReplyToId is not null && (msg.ReplyToBody is { Length: > 0 } || msg.ReplyToBy is { Length: > 0 }))
        {
            var q = new StackPanel();
            q.Children.Add(Ui.Text(msg.ReplyToBy ?? "", 11.5, FontWeights.SemiBold, "Z.Ink2", trim: true));
            q.Children.Add(Ui.Text(msg.ReplyToBody ?? "", 12, fg: "Z.Muted", trim: true));
            var quote = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 2, 0, 6), CornerRadius = new CornerRadius(4), Child = q }
                .Res(Border.BorderBrushProperty, "Z.Orange").Res(Border.BackgroundProperty, "Z.Fill");
            inner.Children.Add(quote);
        }
        // v1.6 (CHAT-01): the words are selectable (BubbleText); the right-click on them is Copy, then the line's menu.
        // v1.7 (CHAT-03): codes, addresses, numbers, emails, code blocks and link cards get their chips and boxes (SmartBubble).
        var menuable = !l.Sending && !msg.Deleted && msg.Id > 0;
        Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu = menuable ? box => LineMenu(m, l, box) : null;
        FrameworkElement? body;
        if (msg.Deleted)
        {
            var gone = Ui.Text(ChatEdits.DeletedText, 13.5, fg: "Z.Muted", wrap: true);
            gone.FontStyle = FontStyles.Italic;
            body = gone;
        }
        else if (l.Batch is { Count: > 1 } batch)
        {
            // v1.5: photos and videos sent together, as one grid, then the caption (on the batch's last line).
            var grid = FileCard.BatchGrid(m, batch, l.Mine ? null : l.Who, l.Mine);
            grid.Margin = new Thickness(0, showName ? 4 : 0, 0, 0);
            inner.Children.Add(grid);
            body = batch[^1].Caption is { Length: > 0 } caption ? SmartBubble.Build(caption, names, 13.5, lineMenu, preview: m.PreviewFor) : null;
        }
        else if (msg.File is { } file)
        {
            // v1.5: the file card, then its caption (the line's body is only the fallback text for older apps).
            var card = FileCard.Line(m, file, l.Mine ? null : l.Who, l.Mine);
            card.Margin = new Thickness(0, showName ? 4 : 0, 0, 0);
            inner.Children.Add(card);
            body = file.Caption is { Length: > 0 } fileCaption ? SmartBubble.Build(fileCaption, names, 13.5, lineMenu, preview: m.PreviewFor) : null;
        }
        else if (l.Upload is { } upload)
        {
            inner.Children.Add(FileCard.Pending(m, upload));
            body = upload.Body.Length > 0 ? SmartBubble.Build(upload.Body, names, 13.5, lineMenu, preview: m.PreviewFor) : null;
        }
        else
        {
            body = SmartBubble.Build(msg.Body, names, 13.5, lineMenu, preview: m.PreviewFor); // v1.7 (CHAT-03): smart parts under the words
        }
        if (body is not null)
        {
            body.Margin = new Thickness(0, msg.File is not null || l.Upload is not null || l.Batch is not null ? 8 : showName ? 2 : 0, 0, 0);
            inner.Children.Add(body);
        }
        var editing = m.TeamEditing?.Id == msg.Id && msg.Id > 0;
        // v1.4.1: a line that names the member stands out (orange tint and edge), as on the phone.
        var bubble = new Border { CornerRadius = l.Mine ? new CornerRadius(12, 12, 4, 12) : new CornerRadius(12, 12, 12, 4), Padding = new Thickness(12, 8, 12, 8), Child = inner,
            BorderThickness = new Thickness(l.MentionsMe || editing ? 1.5 : l.Mine ? 0 : 1), Opacity = l.Sending ? 0.7 : 1 }
            .Res(Border.BackgroundProperty, l.MentionsMe ? "Z.OrangeTint" : l.Mine ? "Z.TvMineBg" : "Z.Surface")
            .Res(Border.BorderBrushProperty, l.MentionsMe || editing ? "Z.Orange" : "Z.Line");
        column.Children.Add(bubble);

        // Meta: the time ((edited) · Seen by N) and the line's actions.
        var meta = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = l.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(2, 3, 2, 2) };
        var when = l.Sending ? "Sending…" : TeamTaskEngine.Clock(msg.At) + (msg.Edited && !msg.Deleted ? " (edited)" : "")
            + (showSeen ? group ? msg.SeenBy > 0 ? $" · Seen by {msg.SeenBy}" : "" : msg.SeenBy > 0 ? " · Seen" : "" : "");
        var time = Ui.Text(when, 12, fg: "Z.Muted");
        if (showSeen && msg.SeenNames is { Count: > 0 } seenNames)
        {
            time.ToolTip = "Seen by " + string.Join(", ", seenNames);
        }
        meta.Children.Add(time);
        if (!l.Sending && !msg.Deleted && msg.Id > 0)
        {
            meta.Children.Add(Ui.Text(" · ", 12, fg: "Z.Muted"));
            meta.Children.Add(Tv.Bare(Ui.Text("Reply", 12, FontWeights.SemiBold, "Z.Ink2"), () => m.StartTeamReply(msg), "Reply to " + l.Who));
            if (!l.Mine && !msg.ByOwner)
            {
                var report = Tv.Bare(Ui.Text("Report", 11.5, FontWeights.SemiBold, "Z.Muted"), () => m.OpenReport(m.ChatOpen ?? "", msg), "Report this message");
                var dot = Ui.Text(" · ", 11.5, fg: "Z.Muted");
                report.Opacity = dot.Opacity = 0;
                meta.Children.Add(dot);
                meta.Children.Add(report);
                column.MouseEnter += (_, _) => report.Opacity = dot.Opacity = 1;
                column.MouseLeave += (_, _) => report.Opacity = dot.Opacity = report.IsKeyboardFocused ? 1 : 0;
                report.GotKeyboardFocus += (_, _) => report.Opacity = dot.Opacity = 1;
            }
            if (l.CanChange)
            {
                // v1.4.1: the member's own line, for 15 minutes: Edit · Delete (on hover / focus, like the prototype).
                var hover = new StackPanel { Orientation = Orientation.Horizontal, Opacity = 0 };
                if (msg.File is null)
                {
                    // v1.5: a line with a file can't be edited (delete it and send it again).
                    hover.Children.Add(Ui.Text(" · ", 11.5, fg: "Z.Muted"));
                    hover.Children.Add(Tv.Bare(Ui.Text("Edit", 11.5, FontWeights.SemiBold, "Z.Ink2"), () => m.StartEdit(msg), "Edit your message"));
                }
                hover.Children.Add(Ui.Text(" · ", 11.5, fg: "Z.Muted"));
                hover.Children.Add(Tv.Bare(Ui.Text("Delete", 11.5, FontWeights.SemiBold, "Z.RedText"), () => m.AskDelete(msg), "Delete for everyone"));
                meta.Children.Add(hover);
                column.MouseEnter += (_, _) => hover.Opacity = 1;
                column.MouseLeave += (_, _) => hover.Opacity = hover.IsKeyboardFocusWithin || editing ? 1 : 0;
                hover.GotKeyboardFocus += (_, _) => hover.Opacity = 1;
                if (editing)
                {
                    hover.Opacity = 1;
                }
            }
        }
        column.Children.Add(meta);
        if (menuable)
        {
            // Filled when it opens (a right-click), not for every line on every render.
            var menu = new ContextMenu();
            column.ContextMenu = menu;
            column.ContextMenuOpening += (_, _) => FillLineMenu(menu, m, l);
        }

        var row = new Grid { Margin = new Thickness(0, showName ? 8 : 2, 0, 2), Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        if (!l.Mine)
        {
            FrameworkElement face = lastOfRun
                ? Tv.Face(l.Initials.Length > 0 ? l.Initials : "•", 24, msg.ByOwner ? "Z.OrangeTint" : "Z.Fill", msg.ByOwner ? "Z.OrangeInk" : "Z.Ink")
                : new Border { Width = 24 };
            face.VerticalAlignment = VerticalAlignment.Bottom;
            face.Margin = new Thickness(0, 0, 8, 22);
            row.Children.Add(face);
        }
        Grid.SetColumn(column, 1);
        row.Children.Add(column);
        var said = msg.Deleted ? ChatEdits.DeletedText
            : msg.File is { } f ? $"{ChatFiles.Preview(f)}{(f.Caption is { Length: > 0 } c ? ". " + c : "")}"
            : l.Upload is { } u ? $"{ChatFiles.Preview(u.FileName ?? "file")}{(u.Body.Length > 0 ? ". " + u.Body : "")}"
            : msg.Body;
        AutomationProperties.SetName(row, $"{l.Who}: {said}. {when}{(l.MentionsMe ? ". Mentions you" : "")}");
        return row;
    }

    /// <summary>The line's right-click menu (see <see cref="LineMenu"/>), as menu items.</summary>
    internal static void FillLineMenu(ContextMenu menu, TrayModel m, TeamLine l, BubbleText? box = null) =>
        BubbleText.Materialize(menu, LineMenu(m, l, box));

    /// <summary>
    /// The line's right-click menu: Copy (v1.6, CHAT-01: the words selected in <paramref name="box"/>, else the whole
    /// message; not on a deleted or unsent line) · Reply · Make task (v1.7) · Edit · Delete (own, 15 min) · Report (someone else's).
    /// </summary>
    internal static IReadOnlyList<MenuEntry> LineMenu(TrayModel m, TeamLine l, BubbleText? box = null)
    {
        var msg = l.Message;
        var items = new List<MenuEntry>();
        if (!msg.Deleted && !l.Sending)
        {
            var whole = LineText(l);
            items.Add(BubbleText.CopyEntry(() => ChatLinks.Copy(box?.CopyText ?? whole)));
        }
        items.Add(new("Reply", () => m.StartTeamReply(msg)));
        // v1.7 · TASK-04: Make task (the board's line menu: Copy · Reply · Make task), from a line with words.
        if (m.CanMakeTask && !msg.Deleted && !msg.System && !l.Sending && msg.Id > 0 && LineText(l).Trim().Length > 0)
        {
            var words = LineText(l);
            items.Add(new("Make task", () => m.MakeTaskFromTeam(l, words)));
        }
        if (l.CanChange)
        {
            if (msg.File is null)
            {
                items.Add(new("Edit", () => m.StartEdit(msg)));
            }
            items.Add(new("Delete for everyone", () => m.AskDelete(msg)));
        }
        if (!l.Mine && !msg.ByOwner)
        {
            items.Add(new("Report this message", () => m.OpenReport(m.ChatOpen ?? "", msg)));
        }
        return items;
    }

    /// <summary>A line's own words: the caption of a file or a batch, else the message.</summary>
    internal static string LineText(TeamLine l) =>
        l.Batch is { Count: > 0 } batch ? batch[^1].Caption ?? ""
        : l.Message.File is { } file ? file.Caption ?? ""
        : l.Upload is { } upload ? upload.Body
        : l.Message.Body;

    private void BuildComposer(TrayModel m, bool canPost, string note)
    {
        var stack = _composerTop;
        stack.Children.Clear();
        if (!canPost)
        {
            _cantPost.Text = note;
            Inputs.Detach(_cantPost);
            stack.Children.Add(_cantPost);
            _composerRow.Visibility = Visibility.Collapsed;
            RenderVoice(m);
            return;
        }
        _composerRow.Visibility = Visibility.Visible;
        if (m.TeamEditing is { } editing)
        {
            var chip = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            chip.ColumnDefinitions.Add(new ColumnDefinition());
            chip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var q = new StackPanel();
            q.Children.Add(Ui.Text("Editing your message", 12, FontWeights.SemiBold, "Z.Ink2"));
            q.Children.Add(Ui.Text(editing.Body, 12, fg: "Z.Muted", trim: true));
            var quote = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3), Child = q }.Res(Border.BorderBrushProperty, "Z.Orange");
            chip.Children.Add(quote);
            var x = Tv.Icon(Tv.IcoX, m.CancelEdit, "Cancel editing", "Transparent", 10, "Z.Ink2", 3);
            Grid.SetColumn(x, 1);
            chip.Children.Add(x);
            stack.Children.Add(chip);
        }
        else if (m.TeamReplyTo is { } reply)
        {
            var chip = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            chip.ColumnDefinitions.Add(new ColumnDefinition());
            chip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var q = new StackPanel();
            q.Children.Add(Ui.Text("Replying to " + (reply.ByOwner ? m.OwnerFirstStart : reply.ByName.Split(' ')[0] is { Length: > 0 } f ? f : "yourself"), 12, FontWeights.SemiBold, "Z.Ink2"));
            q.Children.Add(Ui.Text(reply.Body, 12, fg: "Z.Muted", trim: true));
            var quote = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3), Child = q }.Res(Border.BorderBrushProperty, "Z.Orange");
            chip.Children.Add(quote);
            var x = Tv.Icon(Tv.IcoX, m.CancelTeamReply, "Cancel reply", "Transparent", 10, "Z.Ink2", 3);
            Grid.SetColumn(x, 1);
            chip.Children.Add(x);
            stack.Children.Add(chip);
        }
        var (title, _) = m.ThreadHeader;
        _input.Tag = m.TeamEditing is not null ? "Edit your message · Enter saves · Esc cancels"
            : m.TeamReplyTo is not null ? "Reply · Esc cancels"
            : m.Offline ? $"Message {title} (sends when you’re back online)"
            : m.OpenConversation?.IsGroup == true ? "Message · @ to mention someone" : "Message · Shift+Enter for a new line";
        Inputs.Detach(_mentionBox);
        stack.Children.Add(_mentionBox);
        // v1.5: the picked files wait here in the send tray; the text typed becomes their caption.
        var key = m.ChatOpen;
        var drafts = m.Attached(key);
        if (m.TeamEditing is null && key is not null && drafts.Count > 0)
        {
            stack.Children.Add(FileCard.SendTray(this, m, key));
        }
        _attachHost.Content = m.TeamEditing is null && key is not null && (m.FilesOn || drafts.Count > 0) ? FileCard.AttachButton(this, m, key) : null;
        if (_send is null)
        {
            _send = Tv.Send(() =>
            {
                var text = _input.Text;
                if (Model is { } sm && (TrySendFile(sm, text) || !string.IsNullOrWhiteSpace(text) && sm.SendTeam(text)))
                {
                    _input.Text = "";
                }
            }, "Send message", 40);
            _send.Margin = new Thickness(8, 0, 0, 2);
            Grid.SetColumn(_send, 2);
            _composerRow.Children.Add(_send);
        }
        var aria = m.TeamEditing is not null ? "Save changes" : "Send message";
        AutomationProperties.SetName(_send, aria);
        _send.ToolTip = aria;
        RenderVoice(m);
    }

    /// <summary>
    /// v1.7 · CHAT-04 (WinChat chatVoice): the mic in Send's place while the box is empty (no edit, no picked files, files
    /// on); while recording, the bar covers the box and 📎, and its line sits under the composer. Made once, never moved.
    /// </summary>
    private void RenderVoice(TrayModel m)
    {
        if (_mic is null)
        {
            _mic = new MicButton(m, () => Model?.ChatOpen) { Margin = new Thickness(8, 0, 0, 2) };
            Grid.SetColumn(_mic, 2);
            _composerRow.Children.Add(_mic);
            _recording = new RecordingBar(m) { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumnSpan(_recording, 2);
            _composerRow.Children.Add(_recording);
            _composerRoot.Children.Add(_recording.StatusLine);
        }
        var key = m.ChatOpen;
        var recording = m.IsRecording(key);
        var mic = recording || m.TeamEditing is null && m.ThreadPosting.CanPost && m.CanRecordVoice(key) && _input.Text.Length == 0
            && m.Attached(key).Count == 0;
        _mic.Visibility = mic ? Visibility.Visible : Visibility.Collapsed;
        if (_send is not null)
        {
            _send.Visibility = mic ? Visibility.Collapsed : Visibility.Visible;
        }
        _recording!.Visibility = _recording.StatusLine.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        _input.Visibility = _attachHost.Visibility = recording ? Visibility.Hidden : Visibility.Visible;
        _recording.To = m.ThreadFirstName;
        _recording.Update();
        _mic.Refresh();
    }

    /// <summary>
    /// v1.5 · Send with files in the open thread's send tray: they go, the typed text as the caption. v1.8: <c>/drive</c>
    /// opens the Drive list instead; a rule "Ask each time" opens the ask sheet first (Cancel puts the caption back).
    /// </summary>
    private bool TrySendFile(TrayModel m, string text)
    {
        if (m.TeamEditing is not null || !m.ThreadPosting.CanPost)
        {
            return false;
        }
        if (DriveViews.TryCommand(this, m, m.ChatOpen, text))
        {
            return true;
        }
        if (m.ChatOpen is not { } key || m.Attached(key).Count == 0)
        {
            return false;
        }
        if (m.SendFiles(key, text))
        {
            return true;
        }
        if (m.DriveAsking is null)
        {
            return false;
        }
        DriveViews.ShowAsk(this, m, () => { }, () => _input.Text = text);
        return true;
    }

    private void BuildReport(TrayModel m)
    {
        if (m.Report is not { } r)
        {
            _overlay.Content = null;
            return;
        }
        var layer = new Grid();
        var scrim = new Border().Res(Border.BackgroundProperty, "Z.DimCard");
        scrim.MouseLeftButtonDown += (_, e) =>
        {
            m.CloseReport();
            e.Handled = true;
        };
        layer.Children.Add(scrim);
        var stack = new StackPanel { Margin = new Thickness(16, 16, 16, 14) };
        stack.Children.Add(Ui.Text(r.Message is not null ? "Report this message" : "Report " + r.Who, 16, FontWeights.Bold));
        if (r.Message is { } msg)
        {
            var q = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 10, 0, 0), CornerRadius = new CornerRadius(4),
                Child = Ui.Text(msg.ByName.Split(' ')[0] + ": " + msg.Body, 12.5, fg: "Z.Ink2", wrap: true) }
                .Res(Border.BorderBrushProperty, "Z.Line2").Res(Border.BackgroundProperty, "Z.Fill");
            stack.Children.Add(q);
        }
        var hint = Ui.Text(m.ReportHint, 12.5, fg: "Z.Muted", wrap: true);
        hint.Margin = new Thickness(0, 10, 0, 10);
        stack.Children.Add(hint);
        var box = Inputs.Keep("report:" + r.Key + ":" + r.Message?.Id, () => Tv.Field("What happened? (optional)", multiLine: true));
        stack.Children.Add(box);
        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var send = Tv.Btn("Send report", true, () =>
        {
            var text = box.Text;
            box.Text = "";
            m.SendReport(text);
        });
        send.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(send);
        buttons.Children.Add(Tv.Btn("Cancel", false, m.CloseReport));
        stack.Children.Add(buttons);
        var card = new Border
        {
            Child = stack, CornerRadius = new CornerRadius(16), Margin = new Thickness(14), VerticalAlignment = VerticalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Opacity = 0.25, Direction = 270 },
        }.Res(Border.BackgroundProperty, "Z.Surface");
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, "Report");
        layer.Children.Add(card);
        _overlay.Content = layer;
        card.Loaded += (_, _) => box.Focus();
    }

    /// <summary>v1.4.1 · "Delete for everyone?" over the thread.</summary>
    private void BuildDelete(TrayModel m)
    {
        if (m.DeleteAsk is not { } msg)
        {
            _overlay.Content = null;
            return;
        }
        var layer = new Grid();
        var scrim = new Border().Res(Border.BackgroundProperty, "Z.DimCard");
        scrim.MouseLeftButtonDown += (_, e) =>
        {
            m.CancelDelete();
            e.Handled = true;
        };
        layer.Children.Add(scrim);
        var stack = new StackPanel { Margin = new Thickness(16, 16, 16, 14) };
        stack.Children.Add(Ui.Text("Delete for everyone?", 16, FontWeights.Bold));
        var q = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 10, 0, 0), CornerRadius = new CornerRadius(4),
            Child = Ui.Text(msg.Body, 12.5, fg: "Z.Ink2", wrap: true) }
            .Res(Border.BorderBrushProperty, "Z.Line2").Res(Border.BackgroundProperty, "Z.Fill");
        stack.Children.Add(q);
        var hint = Ui.Text("Everyone in this chat will see “" + ChatEdits.DeletedText + "” instead.", 12.5, fg: "Z.Muted", wrap: true);
        hint.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(hint);
        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var delete = Tv.Btn("Delete", true, m.ConfirmDelete, "Delete for everyone");
        delete.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(delete);
        buttons.Children.Add(Tv.Btn("Cancel", false, m.CancelDelete));
        stack.Children.Add(buttons);
        var card = new Border
        {
            Child = stack, CornerRadius = new CornerRadius(16), Margin = new Thickness(14), VerticalAlignment = VerticalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Opacity = 0.25, Direction = 270 },
        }.Res(Border.BackgroundProperty, "Z.Surface");
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, "Delete for everyone?");
        layer.Children.Add(card);
        _overlay.Content = layer;
        card.Loaded += (_, _) => delete.Focus();
    }

    // ---- v1.4.1 · @mentions in the composer --------------------------------------------------------------

    /// <summary>Show the group's people matching what follows the "@" before the caret (hidden otherwise).</summary>
    private void UpdateMentions()
    {
        var q = Model?.OpenConversation is { IsGroup: true } ? Mentions.Query(_input.Text, _input.CaretIndex) : null;
        if (q is null || q.Value.At == _mentionDismissedAt)
        {
            if (q is null)
            {
                _mentionDismissedAt = -1;
            }
            HideMentions();
            return;
        }
        var people = Mentions.Suggest(q.Value.Query, Model!.MentionPeople);
        if (people.Count == 0)
        {
            HideMentions();
            return;
        }
        if (_mentionQuery?.Query != q.Value.Query)
        {
            _mentionIndex = 0;
        }
        _mentionQuery = q;
        _mentionPeople = people;
        _mentionIndex = Math.Clamp(_mentionIndex, 0, people.Count - 1);
        _mentionRows.Children.Clear();
        for (var i = 0; i < people.Count; i++)
        {
            var p = people[i];
            var row = new Grid { MinHeight = 36 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var face = Tv.Face(TeamTaskEngine.Initials(p.Name), 24, p.MemberId == 0 ? "Z.OrangeTint" : "Z.Fill", p.MemberId == 0 ? "Z.OrangeInk" : "Z.Ink");
            face.Margin = new Thickness(6, 0, 10, 0);
            face.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(face);
            var texts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(Ui.Text(p.Name, 13.5, FontWeights.SemiBold));
            if (p.Role is { Length: > 0 } role)
            {
                var r = Ui.Text("  " + char.ToUpperInvariant(role[0]) + role[1..], 12, fg: "Z.Muted");
                r.VerticalAlignment = VerticalAlignment.Center;
                texts.Children.Add(r);
            }
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            var cell = new Border { CornerRadius = new CornerRadius(8), Child = row, Background = Brushes.Transparent };
            if (i == _mentionIndex)
            {
                cell.SetResourceReference(Border.BackgroundProperty, "Z.Hover");
            }
            var pick = p;
            var b = Tv.Bare(cell, () => InsertMention(pick), "Mention " + p.Name);
            b.Focusable = false; // the caret stays in the composer
            _mentionRows.Children.Add(b);
        }
        _mentionBox.Visibility = Visibility.Visible;
    }

    private void HideMentions()
    {
        _mentionBox.Visibility = Visibility.Collapsed;
        _mentionQuery = null;
        _mentionPeople = [];
    }

    private void InsertMention(TeamMember person)
    {
        if (_mentionQuery is not { } q)
        {
            return;
        }
        var (text, caret) = Mentions.Insert(_input.Text, q.At, _input.CaretIndex, person.Name);
        HideMentions();
        _input.Text = text;
        _input.CaretIndex = caret;
        _input.Focus();
    }

    /// <summary>While the "@" list is open: ↑ ↓ move, Enter / Tab put the name in, Esc closes it.</summary>
    private void OnMentionKey(object sender, KeyEventArgs e)
    {
        if (_mentionBox.Visibility != Visibility.Visible || _mentionPeople.Count == 0)
        {
            return;
        }
        switch (e.Key)
        {
            case Key.Down:
                _mentionIndex = (_mentionIndex + 1) % _mentionPeople.Count;
                UpdateMentions();
                e.Handled = true;
                break;
            case Key.Up:
                _mentionIndex = (_mentionIndex - 1 + _mentionPeople.Count) % _mentionPeople.Count;
                UpdateMentions();
                e.Handled = true;
                break;
            case Key.Enter or Key.Tab when (Keyboard.Modifiers & ModifierKeys.Shift) == 0:
                InsertMention(_mentionPeople[_mentionIndex]);
                e.Handled = true;
                break;
            case Key.Escape:
                _mentionDismissedAt = _mentionQuery?.At ?? -1;
                HideMentions();
                e.Handled = true;
                break;
        }
    }
}
