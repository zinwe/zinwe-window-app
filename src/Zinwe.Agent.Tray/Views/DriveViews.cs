using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.8 · the Drive parts of the tray (boards WinChat chatDrive*, WinTasks taskDrive, WinAddTodo addTaskDrive; words from
/// v1819 changes-win-shared): the ask sheet, the "From Google Drive" list, a file card's Drive line with its upload states,
/// and the attach menu's "From Drive". Built in code; shown in a popup over the thread or the task.
/// </summary>
internal static class DriveViews
{
    internal const string IcoDrive = "M8 4h8l6 10-4 7H6l-4-7zM8 4l6 10M16 4l-6 10M2 14h20";
    private const string IcoCloud = "M7 18a5 5 0 1 1 .9-9.9A6 6 0 0 1 19 10a4 4 0 0 1 0 8z";
    private const string IcoPc = "M3 5h18v11H3zM8 20h8M12 16v4";

    // ---- Popups ------------------------------------------------------------------------------------------------------

    /// <summary>A popup over <paramref name="host"/> holding <paramref name="content"/>; it closes when the model says so.</summary>
    private static Popup Show(FrameworkElement host, FrameworkElement content, Func<bool> stillOpen, TrayModel m)
    {
        var popup = new Popup
        {
            PlacementTarget = host, Placement = PlacementMode.Center, StaysOpen = false, AllowsTransparency = true, Child = content,
            Width = Math.Max(300, Math.Min(360, host.ActualWidth - 16)),
        };
        void Check()
        {
            if (!stillOpen())
            {
                popup.IsOpen = false;
            }
        }
        m.Changed += Check;
        popup.Closed += (_, _) => m.Changed -= Check;
        popup.IsOpen = true;
        return popup;
    }

    /// <summary>The ask sheet over <paramref name="host"/> (the model's <see cref="TrayModel.DriveAsking"/>); <paramref name="sent"/> clears the composer.</summary>
    public static void ShowAsk(FrameworkElement host, TrayModel m, Action sent, Action? cancelled = null)
    {
        if (m.DriveAsking is null)
        {
            return;
        }
        var sentNow = false;
        var popup = Show(host, AskSheet(m, () =>
        {
            sentNow = true;
            sent();
        }), () => m.DriveAsking is not null, m);
        popup.Closed += (_, _) =>
        {
            if (m.DriveAsking is not null)
            {
                m.CancelDriveAsk(); // clicked away = Cancel
            }
            if (!sentNow)
            {
                cancelled?.Invoke(); // the caption goes back into the composer
            }
        };
    }

    /// <summary>The Drive list over <paramref name="host"/> (the model's <see cref="TrayModel.DrivePicker"/>).</summary>
    public static void ShowPicker(FrameworkElement host, TrayModel m)
    {
        if (m.DrivePicker is null)
        {
            return;
        }
        var view = new DrivePickerView(m);
        var popup = Show(host, view, () => m.DrivePicker is not null, m);
        popup.Closed += (_, _) =>
        {
            view.Detach();
            if (m.DrivePicker is not null)
            {
                m.CloseDrivePicker();
            }
        };
        popup.Opened += (_, _) => view.FocusSearch();
    }

    private static Border Panel(UIElement child) => new Border
    {
        CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 16, 14), Child = child,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.18 },
    }.Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, "Z.Line");

    // ---- The ask sheet -------------------------------------------------------------------------------------------------

    /// <summary>"Where should these N files go?": Send to Google Drive / Keep on this PC, the note, Cancel · Send N files.</summary>
    internal static FrameworkElement AskSheet(TrayModel m, Action? sent = null)
    {
        var ask = m.DriveAsking;
        var count = ask?.Count ?? 1;
        var stack = new StackPanel();
        stack.Children.Add(Ui.Text(DriveFiles.AskTitle(count), 16, FontWeights.Bold, wrap: true));
        var sub = Ui.Text(DriveFiles.AskSub(m.Status?.OwnerName), 12.5, fg: "Z.Muted", wrap: true);
        sub.Margin = new Thickness(0, 4, 0, 10);
        stack.Children.Add(sub);
        var choice = OutboxReply.StoreDrive;
        var options = new StackPanel();
        Button? send = null;
        void Draw()
        {
            options.Children.Clear();
            options.Children.Add(Option(IcoCloud, DriveFiles.SendToDrive, DriveFiles.SendToDriveSub, choice == OutboxReply.StoreDrive, () =>
            {
                choice = OutboxReply.StoreDrive;
                Draw();
            }));
            options.Children.Add(Option(IcoPc, DriveFiles.KeepOnPc, DriveFiles.KeepOnPcSub, choice == OutboxReply.StorePc, () =>
            {
                choice = OutboxReply.StorePc;
                Draw();
            }));
        }
        Draw();
        stack.Children.Add(options);
        var note = Ui.Text(DriveFiles.AskNote(m.Status?.CompanyName), 12, fg: "Z.Muted", wrap: true);
        note.Margin = new Thickness(0, 10, 0, 12);
        stack.Children.Add(note);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Tv.Btn(DriveFiles.CancelText, false, m.CancelDriveAsk, compact: true));
        send = Tv.Btn(DriveFiles.AskSend(count), true, () =>
        {
            if (m.ChooseStore(choice))
            {
                sent?.Invoke();
            }
        }, compact: true);
        send.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(send);
        stack.Children.Add(buttons);
        var panel = Panel(stack);
        AutomationProperties.SetName(panel, DriveFiles.AskTitle(count));
        return panel;
    }

    /// <summary>One choice of the ask sheet: a radio row (icon, title, line), picked or not (a radio button to a screen reader).</summary>
    private static Button Option(string icon, string title, string line, bool picked, Action pick)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var tile = Ui.Tile(icon, 34, picked ? "Z.OrangeTint" : "Z.Fill", picked ? "Z.OrangeInk" : "Z.Ink2", 9, 17);
        tile.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(tile);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Ui.Text(title, 13.5, FontWeights.SemiBold, wrap: true));
        texts.Children.Add(Ui.Text(line, 12, fg: "Z.Muted", wrap: true));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var border = new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(picked ? 2 : 1), Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6), Child = grid,
        }.Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, picked ? "Z.Orange" : "Z.Line");
        var b = DriveA11y.BareChoice(border, picked, pick, title + ". " + line);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return b;
    }

    // ---- A file card's Drive line ---------------------------------------------------------------------------------

    /// <summary>The upload's bar: a 4 px track with the part sent filled (drawn, so it follows the theme's colours).</summary>
    internal static FrameworkElement Bar(int percent, string name)
    {
        var p = Math.Clamp(percent, 0, 100);
        var grid = new ProgressGrid { Height = 4, Margin = new Thickness(0, 5, 0, 0), Tag = p, Value = p }; // a progress bar to a screen reader
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(p, 0.001), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - p, 0.001), GridUnitType.Star) });
        var track = new Border { CornerRadius = new CornerRadius(2) };
        track.SetResourceReference(Border.BackgroundProperty, "Z.ProgressTrack");
        Grid.SetColumnSpan(track, 2);
        grid.Children.Add(track);
        var fill = new Border { CornerRadius = new CornerRadius(2) };
        fill.SetResourceReference(Border.BackgroundProperty, "Z.Progress");
        grid.Children.Add(fill);
        AutomationProperties.SetName(grid, name);
        return grid;
    }

    /// <summary>
    /// The card's Drive line (§3.7.4): the words, a bar with Cancel while uploading, Try again · Keep on this PC after a failed
    /// upload. Null when there is nothing to add (no Drive here).
    /// </summary>
    internal static FrameworkElement? CardLine(TrayModel m, ChatFile f, bool mine, string? senderFirst, string? key)
    {
        if (m.DriveLine(f, mine, senderFirst, key) is not { } line)
        {
            return null;
        }
        var stack = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        if (line.Title == DriveFiles.OnDriveText)
        {
            var g = Ui.Glyph(IcoDrive, 13, "Z.Ok", 1.8);
            g.Margin = new Thickness(0, 0, 5, 0);
            head.Children.Add(g);
        }
        head.Children.Add(Ui.Text(line.Title, 12, FontWeights.SemiBold, line.Warn ? "Z.RedText" : "Z.Muted", wrap: true));
        stack.Children.Add(head);
        if (line.Upload == DriveUploadState.Uploading && m.DriveUploadOf(f.Id) is { } up)
        {
            stack.Children.Add(Bar(up.Percent, DriveFiles.UploadingName(f.Name, up.Percent)));
        }
        if (line.Sub is { } sub)
        {
            stack.Children.Add(Ui.Text(sub, 12, fg: "Z.Muted", wrap: true));
        }
        if (line.Upload is DriveUploadState.Uploading or DriveUploadState.Waiting)
        {
            var cancel = Tv.Btn(DriveFiles.CancelText, false, () => m.CancelDriveUpload(f.Id), DriveFiles.CancelName(f.Name), compact: true);
            cancel.HorizontalAlignment = HorizontalAlignment.Left;
            cancel.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(cancel);
        }
        else if (line.Upload == DriveUploadState.Failed)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(Tv.Btn(DriveFiles.TryAgainText, true, () => m.RetryDriveUpload(f.Id), DriveFiles.TryAgainText + " " + f.Name, compact: true));
            var keep = Tv.Btn(DriveFiles.KeepOnPc, false, () => m.KeepOnPc(f.Id), DriveFiles.KeepOnPc + ": " + f.Name, compact: true);
            keep.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(keep);
            stack.Children.Add(row);
        }
        AutomationProperties.SetName(stack, line.Sub is null ? line.Title : line.Title + ". " + line.Sub);
        return stack;
    }

    // ---- The attach menu's Drive part -------------------------------------------------------------------------------

    /// <summary>
    /// v1.8: with Drive, the attach menu reads "From this PC" · Document · Photos &amp; videos · "From Drive" (with its line;
    /// turned off when Drive isn't connected) and, in a private chat, the note that PC files stay on the PC.
    /// </summary>
    internal static void AddToMenu(ContextMenu menu, FrameworkElement host, TrayModel m, string key)
    {
        foreach (var e in MenuEntries(m, key))
        {
            switch (e.Kind)
            {
                case MenuEntry.Head:
                    menu.Items.Insert(0, new MenuItem { Header = e.Label, IsEnabled = false, FontSize = 11.5 });
                    break;
                case MenuEntry.Line:
                    menu.Items.Add(new Separator());
                    break;
                case MenuEntry.Drive:
                    var header = new StackPanel();
                    header.Children.Add(Ui.Text(e.Label, 13.5));
                    header.Children.Add(Ui.Text(e.Sub ?? "", 11.5, fg: "Z.Muted", wrap: true));
                    var drive = new MenuItem { Header = header, Icon = Ui.Glyph(IcoDrive, 16, "Z.Ink2", 1.8), IsEnabled = e.Enabled };
                    drive.Click += (_, _) =>
                    {
                        if (m.OpenDrivePicker(key, forTask: false))
                        {
                            ShowPicker(host, m);
                        }
                    };
                    AutomationProperties.SetName(drive, e.Label + ". " + e.Sub);
                    menu.Items.Add(drive);
                    break;
                default:
                    var note = Ui.Text(e.Label, 11.5, fg: "Z.Muted", wrap: true);
                    note.MaxWidth = 240;
                    menu.Items.Add(new MenuItem { Header = note, IsEnabled = false });
                    break;
            }
        }
    }

    /// <summary>One entry the attach menu gains with Drive: the "From this PC" head, the line, "From Drive", the private-chat note.</summary>
    internal sealed record MenuEntry(string Kind, string Label, string? Sub = null, bool Enabled = false)
    {
        public const string Head = "head";
        public const string Line = "line";
        public const string Drive = "drive";
        public const string Note = "note";
    }

    /// <summary>What the attach menu gains for <paramref name="key"/> (nothing without Drive: the v1.7 menu).</summary>
    internal static IReadOnlyList<MenuEntry> MenuEntries(TrayModel m, string key)
    {
        if (!m.DriveAware)
        {
            return [];
        }
        var list = new List<MenuEntry>
        {
            new(MenuEntry.Head, DriveFiles.FromThisPc),
            new(MenuEntry.Line, ""),
            new(MenuEntry.Drive, DriveFiles.FromDrive, m.DriveConnected ? DriveFiles.FromDriveSub : DriveFiles.DriveOffSub(m.Status?.CompanyName),
                m.DriveConnected),
        };
        if (m.IsPrivateChat(key))
        {
            list.Add(new(MenuEntry.Note, DriveFiles.PrivateChatNote));
        }
        return list;
    }

    /// <summary>The composer's <c>/drive</c> (or <c>/drive words</c>): the Drive list opens with that search. True when it did.</summary>
    internal static bool TryCommand(FrameworkElement host, TrayModel m, string? key, string? text)
    {
        if (key is null || !m.DriveAware || DriveFiles.CommandQuery(text) is not { } query)
        {
            return false;
        }
        if (!m.DriveConnected)
        {
            m.ShowSnack(DriveFiles.DriveOffSub(m.Status?.CompanyName) + ".", [("OK", m.CloseSnack)]);
            return true;
        }
        if (m.OpenDrivePicker(key, forTask: false, query))
        {
            ShowPicker(host, m);
        }
        return true;
    }
}

/// <summary>
/// "From Google Drive": the search box (kept while the rows change), the chips (All · Documents · Photos · Videos; no
/// Videos on a task), the rows with Add, the empty words, and the foot line. Redrawn from the model's search answer.
/// </summary>
internal sealed class DrivePickerView : ContentControl
{
    private readonly TrayModel _m;
    private readonly TextBox _search = new() { FontSize = 13.5, Padding = new Thickness(28, 6, 8, 6), BorderThickness = new Thickness(1) };
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
    private readonly StackPanel _rows = new();
    private string _drawn = "";

    public DrivePickerView(TrayModel m)
    {
        _m = m;
        var stack = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Ui.Text(DriveFiles.PickerTitle, 16, FontWeights.Bold));
        var close = Tv.Icon(Tv.IcoX, m.CloseDrivePicker, DriveFiles.PickerClose, "Transparent", 11, "Z.Ink2", 2.4);
        Grid.SetColumn(close, 1);
        head.Children.Add(close);
        stack.Children.Add(head);

        var box = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        _search.Text = m.DrivePicker?.Query ?? "";
        _search.SetResourceReference(Control.BorderBrushProperty, "Z.Line");
        AutomationProperties.SetName(_search, DriveFiles.PickerSearch);
        var hint = Ui.Text(DriveFiles.PickerSearch, 13, fg: "Z.Muted");
        hint.IsHitTestVisible = false;
        hint.Margin = new Thickness(29, 7, 0, 0);
        hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var glass = Ui.Glyph("M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM21 21l-4.5-4.5", 14, "Z.Muted", 2);
        glass.IsHitTestVisible = false;
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.Margin = new Thickness(8, 0, 0, 0);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            m.SearchDrive(_search.Text, m.DrivePicker?.Kind ?? "");
        };
        _search.TextChanged += (_, _) =>
        {
            hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            timer.Stop();
            timer.Start(); // a quarter second after the last key: one search, not one per letter
        };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                m.CloseDrivePicker();
                e.Handled = true;
            }
        };
        box.Children.Add(_search);
        box.Children.Add(glass);
        box.Children.Add(hint);
        stack.Children.Add(box);
        stack.Children.Add(_chips);
        stack.Children.Add(new ScrollViewer { MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rows });
        var foot = Ui.Text(DriveFiles.PickerFoot(m.Status?.CompanyName, m.DrivePicker?.ForTask == true), 11.5, fg: "Z.Muted", wrap: true);
        foot.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(foot);
        var panel = new Border
        {
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 16, 14), Child = stack,
        }.Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, "Z.Line");
        AutomationProperties.SetName(panel, DriveFiles.PickerTitle);
        Content = panel;
        m.Changed += Redraw;
        Redraw();
    }

    public void Detach() => _m.Changed -= Redraw;

    public void FocusSearch() => _search.Focus();

    /// <summary>The rows and chips again, when what they show moved.</summary>
    internal void Redraw()
    {
        if (_m.DrivePicker is not { } p)
        {
            return;
        }
        var rows = _m.DriveRows;
        var failed = rows is null && _m.DriveSearchFailed;
        var print = p.Kind + "|" + (failed ? "failed" : rows is null ? "…" : string.Join(",", rows.Select(r => r.File.Id)));
        if (print == _drawn)
        {
            return;
        }
        _drawn = print;
        _chips.Children.Clear();
        foreach (var (kind, label) in DriveFiles.Chips(p.ForTask))
        {
            var on = p.Kind == kind;
            var chip = DriveA11y.ChipChoice(label, on, () => _m.SearchDrive(_search.Text, kind));
            chip.Margin = new Thickness(0, 0, 6, 0);
            _chips.Children.Add(chip);
        }
        _rows.Children.Clear();
        if (failed)
        {
            // Offline or a server error, with nothing older to show: say so, never "Searching…" for ever.
            var box = new StackPanel { Margin = new Thickness(0, 14, 0, 14), HorizontalAlignment = HorizontalAlignment.Center };
            var t = Ui.Text(DriveFiles.SearchFailedText, 13, FontWeights.SemiBold, wrap: true);
            t.TextAlignment = TextAlignment.Center;
            box.Children.Add(t);
            var retry = Tv.Btn(DriveFiles.TryAgainText, false, _m.RetryDriveSearch, DriveFiles.TryAgainText, compact: true);
            retry.HorizontalAlignment = HorizontalAlignment.Center;
            retry.Margin = new Thickness(0, 8, 0, 0);
            box.Children.Add(retry);
            AutomationProperties.SetLiveSetting(box, AutomationLiveSetting.Polite);
            _rows.Children.Add(box);
            return;
        }
        if (rows is null)
        {
            _rows.Children.Add(Ui.Text(DriveFiles.SearchingText, 12.5, fg: "Z.Muted"));
            return;
        }
        if (_m.DriveEmpty is { } empty)
        {
            var e = new StackPanel { Margin = new Thickness(0, 14, 0, 14), HorizontalAlignment = HorizontalAlignment.Center };
            e.Children.Add(Ui.Text(empty.Title, 13.5, FontWeights.SemiBold, wrap: true));
            if (empty.Sub is { } sub)
            {
                var t = Ui.Text(sub, 12, fg: "Z.Muted", wrap: true);
                t.TextAlignment = TextAlignment.Center;
                e.Children.Add(t);
            }
            _rows.Children.Add(e);
            return;
        }
        foreach (var r in rows)
        {
            _rows.Children.Add(Row(r));
        }
    }

    private FrameworkElement Row(DriveSearchResult r)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = Ui.Tile(FileCard.IconData(ChatFiles.IconKind(r.File.Name)), 34, "Z.OrangeTint", "Z.OrangeInk", 9, 17);
        tile.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(tile);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Ui.Text(r.File.Name, 13.5, FontWeights.SemiBold, trim: true);
        name.ToolTip = r.File.Name;
        texts.Children.Add(name);
        texts.Children.Add(Ui.Text(_m.DriveRowMeta(r), 12, fg: "Z.Muted", trim: true));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var add = Tv.Btn(DriveFiles.AddText, true, () => _m.PickDrive(r), DriveFiles.AddName(r.File.Name), compact: true);
        add.VerticalAlignment = VerticalAlignment.Center;
        add.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(add, 2);
        grid.Children.Add(add);
        return grid;
    }
}
