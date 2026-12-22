using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Core.Work;
using Zinwe.Agent.Tray.Resources;
using Zinwe.Agent.Tray.Widget;
using Forms = System.Windows.Forms;

namespace Zinwe.Agent.Tray;

/// <summary>
/// Zinwe for Windows, tray app v2: a phone-width window above the taskbar, bottom right, that minimizes back to the
/// tray icon. The shell (title bar, header with the work pill, the work strip, the focus card, the tab bar, the snack
/// bar) is here; each screen is a view in Views/ rendering from the shared <see cref="TrayModel"/>.
/// </summary>
public partial class WidgetWindow : Window
{
    /// <summary>The board's panel: 380 × 720, never taller than the work area minus 16 px.</summary>
    public const double PanelWidth = 380;
    public const double PanelHeight = 720;

    private readonly TrayModel _model;
    // The special-day logo (Zingle) in place of the title bar's wordmark while one is live.
    private readonly Views.ZinglePlayer _zingle;
    private int _lastMinute = -1;
    private int _lastClockMinute = -1;

    private readonly Views.OnboardView Onboard = new() { Visibility = Visibility.Collapsed };
    private readonly Views.HomeView Home = new();
    private readonly Views.ChatView ChatView = new() { Visibility = Visibility.Collapsed };
    private readonly Views.TasksView TasksView = new() { Visibility = Visibility.Collapsed };
    // v1.4 team chat: the list (admin chat pinned, groups, teammates) and a group / direct thread.
    private readonly Views.ChatListView ChatList = new() { Visibility = Visibility.Collapsed };
    private readonly Views.TeamThreadView TeamThread = new() { Visibility = Visibility.Collapsed };
    private readonly Views.MeView MeView = new() { Visibility = Visibility.Collapsed };
    private readonly Views.PushView PushView = new() { Visibility = Visibility.Collapsed };
    private readonly Views.SheetView SheetHost = new() { Visibility = Visibility.Collapsed };

    /// <summary>Set by the tray on real shutdown so Closing stops hiding and actually closes.</summary>
    public bool AllowClose { get; set; }

    public WidgetWindow(TrayModel model)
    {
        _model = model;
        InitializeComponent();
        _zingle = new Views.ZinglePlayer(TitleLogo);
        OnboardHost.Content = Onboard;
        foreach (var view in new UIElement[] { Home, ChatView, ChatList, TeamThread, TasksView, MeView, PushView })
        {
            ScreensHost.Children.Add(view);
        }
        SheetSlot.Content = SheetHost;
        // The floating + on Tasks moves up above the snack bar while it shows, so it never covers it.
        void Lift() => TasksView.SetSnackLift(SnackBar.Visibility == Visibility.Visible ? SnackBar.ActualHeight : 0);
        SnackBar.SizeChanged += (_, _) => Lift();
        SnackBar.IsVisibleChanged += (_, _) => Lift();
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(Border)).AddValueChanged(SnackBar, (_, _) => Lift());
        Onboard.Model = model;
        Home.Model = model;
        ChatView.Model = model;
        ChatList.Model = model;
        TeamThread.Model = model;
        TasksView.Model = model;
        MeView.Model = model;
        PushView.Model = model;
        SheetHost.Model = model;
        foreach (var badge in new[] { BadgeChat, BadgeTasks, BadgeMe })
        {
            badge.Child = new TextBlock { FontSize = 11, FontWeight = FontWeights.ExtraBold, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
            ((TextBlock)badge.Child).SetResourceReference(TextBlock.ForegroundProperty, "Z.OnOrange");
        }
        WorkMenu.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new Point(target.Width - popup.Width + 8, target.Height + 2), PopupPrimaryAxis.Horizontal)];
        ChatMenu.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new Point(target.Width - popup.Width + 8, target.Height + 2), PopupPrimaryAxis.Horizontal)];

        _model.Changed += Render;
        _model.Ticked += OnTick;
        // v1.5: Save as… (and "Ask where to save each file") and the photo viewer belong to this window.
        _model.SaveAsPicker = (name, folder) => Views.FileCard.SaveAs(this, name, folder);
        _model.ViewerRequested += (path, name) =>
            new Views.PhotoViewer(path, name, () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { Owner = this }.Show();
        _model.FocusRequested += what =>
        {
            if (what == "composer")
            {
                ChatView.FocusComposer();
            }
            else if (what == "team-composer")
            {
                TeamThread.FocusComposer();
            }
        };
        HighContrastTheme.Changed += Render;
        _model.CaptureWindow = Capture;

        SourceInitialized += (_, _) =>
        {
            RoundCorners();
            PlaceAboveTaskbar();
        };
        Loaded += (_, _) => Render();
        Activated += (_, _) => _model.OnShown();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                PlaceAboveTaskbar();
                _model.OnWindowShown(); // L74(1): the foreground trigger for the live channel
            }
            OnVisibility();
            _zingle.SetOnScreen(IsVisible && WindowState != WindowState.Minimized);
        };
        // The Zingle plays only while the window can be seen; Windows' "Animation effects" switch picks GIF or still.
        StateChanged += (_, _) =>
        {
            _zingle.SetOnScreen(IsVisible && WindowState != WindowState.Minimized);
            OnVisibility();
        };
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        Closing += OnClosing;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
    }

    /// <summary>The member is looking at the admin chat (the tray skips message toasts while this is true).</summary>
    public bool IsReading => IsVisible && IsActive && WindowState != WindowState.Minimized
        && _model.Stage == Stage.App && _model.Tab == Tab.Chat && _model.Push == Push.None
        && (!_model.TeamChatOn || _model.ChatOpen == "admin");

    /// <summary>v1.4: the open chat thread is pulled every 3 s only while the window can be seen.</summary>
    private void OnVisibility()
    {
        var visible = IsVisible && WindowState != WindowState.Minimized;
        if (visible != _model.WindowVisible)
        {
            _model.WindowVisible = visible;
            _ = _model.RefreshChatAsync();
        }
    }

    /// <summary>Set by the tray once Ctrl+Alt+Z is registered (null when another app holds it).</summary>
    public string? Shortcut
    {
        get => _shortcut;
        set
        {
            _shortcut = value;
            MeView.ShortcutOn = value is not null;
            // The title bar shows the keys only while they really open Zinwe (another app may hold them).
            ShortcutKeys.Visibility = Show(value is not null);
        }
    }

    private string? _shortcut;

    // ---- Render -----------------------------------------------------------------------

    private bool _rendering;

    private void Render()
    {
        if (_rendering)
        {
            return;
        }
        _rendering = true;
        try
        {
            RenderAll();
        }
        finally
        {
            _rendering = false;
        }
    }

    private void RenderAll()
    {
        var m = _model;
        var focusName = Keyboard.FocusedElement is DependencyObject d && IsAncestorOf(d) ? AutomationProperties.GetName(d) : null;
        var stage = m.Stage;
        var inApp = stage == Stage.App;
        Onboard.Visibility = inApp ? Visibility.Collapsed : Visibility.Visible;
        AppArea.Visibility = inApp ? Visibility.Visible : Visibility.Collapsed;
        RenderHeader(m, stage);
        if (!inApp)
        {
            DetailLayer.Visibility = Visibility.Collapsed;
            DetailLayer.Content = null;
            Onboard.Render();
            return;
        }

        var onHome = m.Tab == Tab.Home && m.Push == Push.None;
        Home.Visibility = Show(onHome);
        // v1.4: with team chat, Chat is a list; the admin chat and the team threads open from it.
        var onChat = m.Tab == Tab.Chat && m.Push == Push.None;
        var team = m.TeamChatOn;
        var chatWasShown = ChatView.Visibility == Visibility.Visible;
        ChatView.Visibility = Show(onChat && (!team || m.ChatOpen == "admin"));
        ChatList.Visibility = Show(onChat && team && m.ChatOpen is null);
        TeamThread.Visibility = Show(onChat && team && m.ChatOpen is { } open && open != "admin");
        TasksView.Visibility = Show(m.Tab == Tab.Tasks && m.Push == Push.None);
        MeView.Visibility = Show(m.Tab == Tab.Me && m.Push == Push.None);
        PushView.Visibility = Show(m.Push != Push.None);
        if (onHome)
        {
            Home.Render();
        }
        if (ChatView.Visibility == Visibility.Visible)
        {
            ChatView.Render();
            if (!chatWasShown)
            {
                ChatView.ShowLatest(); // v1.4.2: an opened chat starts at its latest line
            }
        }
        if (ChatList.Visibility == Visibility.Visible)
        {
            ChatList.Render();
        }
        if (TeamThread.Visibility == Visibility.Visible)
        {
            TeamThread.Render();
        }
        if (m.Tab == Tab.Tasks)
        {
            TasksView.Render();
        }
        if (m.Tab == Tab.Me && m.Push == Push.None)
        {
            MeView.Render();
        }
        if (m.Push != Push.None)
        {
            PushView.Render();
        }
        SheetHost.Render();

        RenderStrip(m, onHome);
        RenderBanners(m);
        RenderFocus(m, onHome);
        RenderTabs(m);
        RenderSnack(m);
        RenderDetail(m);
        TextScale.ScaleX = TextScale.ScaleY = m.Settings.TextLarge ? 1.12 : 1;
        RestoreFocus(focusName);
    }

    /// <summary>Lists are rebuilt on each change: put keyboard focus back on the control with the same name.</summary>
    private void RestoreFocus(string? name)
    {
        if (string.IsNullOrEmpty(name) || Keyboard.FocusedElement is DependencyObject now && IsAncestorOf(now)
            && AutomationProperties.GetName(now) == name)
        {
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (Keyboard.FocusedElement is DependencyObject cur && IsAncestorOf(cur) && cur is FrameworkElement { IsVisible: true })
            {
                return;
            }
            if (Find(Root, name) is { } target)
            {
                target.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private static FrameworkElement? Find(DependencyObject root, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { IsVisible: true, Focusable: true } fe && AutomationProperties.GetName(fe) == name)
            {
                return fe;
            }
            if (Find(child, name) is { } hit)
            {
                return hit;
            }
        }
        return null;
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
        {
            _zingle.Invalidate();
            Dispatcher.BeginInvoke(Render);
        }
    }

    private string? _headerPicture;

    private void RenderHeader(TrayModel m, Stage stage)
    {
        var inApp = stage == Stage.App;
        var pushed = inApp && m.Push != Push.None;
        // v1.4: a chat opened from the list has a Back to the list, and its name as the title.
        var thread = inApp && !pushed && m.Tab == Tab.Chat && m.TeamChatOn && m.ChatOpen is not null;
        BackButton.Visibility = Show(pushed || thread);
        // FR-44: the member's picture in place of the mark (no picture, or not set up: the official mark, as before).
        var picture = inApp ? m.MyPicture : PictureView.None;
        HeaderMark.Visibility = Show(!pushed && !thread && !picture.HasPicture);
        HeaderPicture.Visibility = Show(!pushed && !thread && picture.HasPicture);
        if (picture.HasPicture && picture.Stamp != _headerPicture)
        {
            _headerPicture = picture.Stamp;
            HeaderPicture.Content = Views.Ui.Avatar(picture, "", 28);
            AutomationProperties.SetName(HeaderPicture, picture.Describe());
        }
        ScreenTitle.Text = !inApp ? "Zinwe" : pushed ? m.Push switch
        {
            Push.Time => "My time",
            Push.Privacy => "Policies & terms",
            Push.Settings => "Settings",
            Push.Notifications => "Notifications",
            Push.SharedFiles => Zinwe.Agent.Core.Chat.ChatFiles.MySharedFilesText,
            _ => "Help",
        } : thread ? (m.ChatOpen == "admin" ? m.OwnerNameStart : m.ThreadHeader.Title) : m.Tab.ToString();
        // The wordmark says "Zinwe" (or today's Zingle); a dev copy adds its instance name next to it.
        _zingle.Apply(m.Status?.Zingle);
        TitleText.Text = Zinwe.Agent.Core.AgentInstance.IsDefault ? "" : $"({Zinwe.Agent.Core.AgentInstance.Name})";

        // The line under the title says something useful only: setup state, offline, the date on Home, who the chat is with.
        (string Text, string? Dot) line = stage switch
        {
            Stage.Removed => ($"Removed from {m.Company}", "Z.Muted"),
            Stage.Connect => ("Not connected yet", "Z.Muted"),
            Stage.Consent => ("Connected · waiting for your answer", "Z.Ok"),
            Stage.NotRunning => (Strings.StatusNotRunning, "Z.RedText"),
            Stage.Welcome => (StatusText.Line(m.Status), "Z.Ok"),
            _ when m.NotRunning => (Strings.StatusNotRunning, "Z.RedText"),
            _ when m.Offline => ("Offline · saved on this PC", "Z.Warn"),
            _ when m.Tab == Tab.Home && !pushed => (m.Now.ToLocalTime().ToString("dddd, d MMMM"), null),
            _ when thread && m.ChatOpen == "admin" => ("Your admin", null),
            _ when thread => (m.ThreadHeader.Line, null),
            _ when m.Tab == Tab.Chat && !pushed && m.TeamChatOn => ("", null),
            _ when m.Tab == Tab.Chat && !pushed => (m.Status?.OwnerName is { Length: > 0 } ? $"{m.OwnerNameStart} · your admin" : "Messages with your admin", null),
            _ when m.Consent == ConsentState.Declined => ("Monitoring is off on this PC", "Z.Warn"),
            _ when m.Status?.State == AgentState.UpdateRequired => (Strings.StatusUpdate, "Z.Warn"),
            _ => ("", null),
        };
        StatusRow.Visibility = Show(line.Text.Length > 0);
        StatusLine.Text = line.Text;
        StatusDot.Visibility = Show(line.Dot is not null);
        if (line.Dot is { } dot)
        {
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);
        }
        AutomationProperties.SetName(StatusLine, line.Text);

        // The work pill: everywhere but Home (Home has the full strip).
        var showMini = inApp && m.WorkHoursOn && !(m.Tab == Tab.Home && !pushed);
        MiniPill.Visibility = Show(showMini);
        if (showMini)
        {
            RenderMini(m);
        }
        else
        {
            if (WorkMenu.IsOpen)
            {
                WorkMenu.IsOpen = false;
            }
            Views.Motion.Blink(MiniColon, false);
            Views.Motion.Ring(MiniRing, false);
        }

        // v1.6 HOME-01: Support on Home only (not on a pushed screen), left of Send feedback.
        SupportButton.Visibility = Show(inApp && m.Tab == Tab.Home && !pushed);
        // Send feedback on every screen of the app; Chat options (its background) on Chat.
        FeedbackButton.Visibility = Show(inApp);
        var chatMenu = inApp && m.Tab == Tab.Chat && !pushed;
        ChatMenuButton.Visibility = Show(chatMenu);
        RenderChatMenu(m, chatMenu && m.ChatMenuOpen);
    }

    private string _chatMenuShown = "";

    /// <summary>⋮ on Chat: Chat background, each pattern with a small swatch, the one in use ticked.</summary>
    private void RenderChatMenu(TrayModel m, bool open)
    {
        AutomationProperties.SetItemStatus(ChatMenuButton, open ? "expanded" : "collapsed");
        if (!open)
        {
            ChatMenu.IsOpen = false;
            _chatMenuShown = "";
            return;
        }
        var key = $"{m.ChatPattern}|{HighContrastTheme.IsDark}|{SystemParameters.HighContrast}|{m.FilesSupported}|{m.SharedFiles.Count}";
        if (key != _chatMenuShown)
        {
            _chatMenuShown = key;
            // v1.5: My shared files, above the backgrounds (only with a service that shares files).
            ChatMenuFiles.Children.Clear();
            ChatMenuFiles.Visibility = Show(m.FilesSupported);
            if (m.FilesSupported)
            {
                var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(Views.Ui.Text(Zinwe.Agent.Core.Chat.ChatFiles.MySharedFilesText, 13, FontWeights.SemiBold));
                texts.Children.Add(Views.Ui.Text(m.SharedFiles.Count == 0 ? "None right now" : $"{m.SharedFiles.Count} on this PC", 11.5, fg: "Z.Muted"));
                var row = Views.Ui.Button(texts, "Z.MenuRow", () => m.Open(Push.SharedFiles), Zinwe.Agent.Core.Chat.ChatFiles.MySharedFilesText);
                row.Padding = new Thickness(8, 0, 8, 0);
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                ChatMenuFiles.Children.Add(row);
                var line = new Border { Height = 1, Margin = new Thickness(4, 4, 4, 4) };
                line.SetResourceReference(Border.BackgroundProperty, "Z.Line");
                ChatMenuFiles.Children.Add(line);
            }
            ChatMenuItems.Children.Clear();
            foreach (var (pattern, name, sub) in ChatPatterns.All)
            {
                ChatMenuItems.Children.Add(PatternRow(m, pattern, name, sub, pattern == m.ChatPattern));
            }
        }
        if (!ChatMenu.IsOpen)
        {
            ChatMenu.IsOpen = true;
            Dispatcher.BeginInvoke(() =>
            {
                var picked = ChatMenuItems.Children.OfType<Button>().FirstOrDefault(b => b.Tag is true) ?? ChatMenuItems.Children.OfType<Button>().FirstOrDefault();
                picked?.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private static Button PatternRow(TrayModel m, string pattern, string name, string sub, bool on)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var swatch = new Border
        {
            Width = 46, Height = 32, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 10, 0),
            Background = Views.ChatPatternBrush.For(pattern, 90),
        };
        swatch.SetResourceReference(Border.BorderBrushProperty, "Z.Line2");
        grid.Children.Add(swatch);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Views.Ui.Text(name, 13, on ? FontWeights.SemiBold : FontWeights.Normal));
        texts.Children.Add(Views.Ui.Text(sub, 11.5, fg: "Z.Muted"));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        if (on)
        {
            var tick = Views.Ui.Glyph(Views.Ui.Icon.Check, 14, "Z.Ink", 2.6);
            tick.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(tick, 2);
            grid.Children.Add(tick);
        }
        var b = Views.Ui.Button(grid, "Z.MenuRow", () => m.SetChatPattern(pattern), $"{name}, {sub}");
        b.Padding = new Thickness(8, 0, 8, 0);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Tag = on;
        AutomationProperties.SetItemStatus(b, on ? "selected" : "");
        return b;
    }

    private void OnFeedback(object sender, RoutedEventArgs e) => _model.OpenSheet(Sheet.Feedback);

    private void OnSupport(object sender, RoutedEventArgs e) => _model.OpenSupport();

    // When the menu last closed: a press on ⋮ that closed it (the popup takes that press) must not open it again.
    private long _chatMenuClosedAt;

    private void OnChatMenu(object sender, RoutedEventArgs e)
    {
        if (!_model.ChatMenuOpen && Environment.TickCount64 - _chatMenuClosedAt < 250)
        {
            return;
        }
        _model.ToggleChatMenu();
    }

    private void OnChatMenuClosed(object? sender, EventArgs e)
    {
        _chatMenuClosedAt = Environment.TickCount64;
        if (_model.ChatMenuOpen)
        {
            _model.CloseMenu();
        }
    }

    private void OnChatMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _model.CloseMenu();
            ChatMenuButton.Focus();
        }
    }

    private void RenderMini(TrayModel m)
    {
        var state = m.Timer.State;
        var clocked = state is WorkState.Working or WorkState.OnBreak;
        MiniText.Text = state switch
        {
            WorkState.NotStarted or WorkState.Moved => "Start day",
            WorkState.Ended => "Start again",
            _ => "",
        };
        MiniText.FontFamily = (FontFamily)FindResource("Zinwe.Font");
        MiniText.Visibility = Show(!clocked);
        // The live time: hours and minutes in mono, the colon blinking while the day runs (not on a break).
        MiniClock.Visibility = Show(clocked);
        (MiniHours.Text, MiniMins.Text) = DayLog.SplitHm(DayLog.Hm(m.Running));
        Views.Motion.Blink(MiniColon, state == WorkState.Working);
        Views.Motion.Ring(MiniRing, state == WorkState.Working);
        MiniChevron.Visibility = Show(clocked);
        var (bg, border, fg, dot) = state switch
        {
            WorkState.OnBreak => ("Z.Surface", "Z.Line2", "Z.Ink", "Z.Warn"),
            WorkState.Working => ("Z.Surface", "Z.Line2", "Z.Ink", "Z.Orange"),
            _ => ("Z.Inv", "Z.Inv", "Z.OnInv", "Z.Muted"),
        };
        MiniPill.SetResourceReference(BackgroundProperty, bg);
        MiniPill.SetResourceReference(BorderBrushProperty, border);
        MiniText.SetResourceReference(TextBlock.ForegroundProperty, fg);
        MiniClock.SetResourceReference(TextElement.ForegroundProperty, fg);
        MiniDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);
        AutomationProperties.SetName(MiniPill, state switch
        {
            WorkState.Working => $"Working, {DayLog.HoursMinutes(m.Worked)}. Open work menu",
            WorkState.OnBreak => $"On break, {DayLog.HoursMinutes(m.Running)}. Open work menu",
            WorkState.Ended => "Day ended. Start again",
            WorkState.Moved => WorkSummary.MovedLine(m.Timer) + ". Start day here",
            _ => "Not in. Start day",
        });

        MenuBreak.Visibility = Show(state == WorkState.Working);
        MenuEnd.Visibility = Show(state == WorkState.Working);
        MenuEndBreak.Visibility = Show(state == WorkState.OnBreak);
        var (label, pbg, pfg) = Pill(state);
        MenuPill.SetResourceReference(Border.BackgroundProperty, pbg);
        MenuPillText.SetResourceReference(TextBlock.ForegroundProperty, pfg);
        MenuPillText.Text = label;
        MenuSince.Text = state == WorkState.OnBreak
            ? (m.Timer.BreakReason is { Length: > 0 } r ? r + " break" : "On a break")
            : m.DayStarted is { } first ? "Started " + first.ToLocalTime().ToString("h:mm tt") : "";
        if (WorkMenu.IsOpen != m.WorkMenuOpen && clocked)
        {
            WorkMenu.IsOpen = m.WorkMenuOpen;
            if (m.WorkMenuOpen)
            {
                Dispatcher.BeginInvoke(() => (MenuBreak.IsVisible ? MenuBreak : MenuEndBreak).Focus(), DispatcherPriority.Input);
            }
        }
    }

    private static (string Label, string Bg, string Fg) Pill(WorkState state) => state switch
    {
        WorkState.Working => ("Working", "Z.OrangeTint", "Z.OrangeInk"),
        WorkState.OnBreak => ("On break", "Z.WarnTint", "Z.Warn"),
        WorkState.Ended => ("Day ended", "Z.Fill", "Z.Muted"),
        WorkState.Moved => ("Moved", "Z.Fill", "Z.Muted"),
        _ => ("Not in", "Z.Fill", "Z.Muted"),
    };

    private void RenderStrip(TrayModel m, bool onHome)
    {
        Strip.Visibility = Show(onHome && m.WorkHoursOn);
        var state = m.Timer.State;
        var (label, bg, fg) = Pill(state);
        StripPillText.Text = label;
        StripPill.SetResourceReference(Border.BackgroundProperty, bg);
        StripPillText.SetResourceReference(TextBlock.ForegroundProperty, fg);
        Strip.SetResourceReference(Border.BackgroundProperty, "Z.Surface");
        Strip.SetResourceReference(Border.BorderBrushProperty, "Z.Line");
        (BigHours.Text, BigMins.Text) = DayLog.SplitHm(DayLog.Hm(m.Running));
        foreach (var part in new[] { BigHours, BigColon, BigMins })
        {
            part.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
        }
        // Live: the colon blinks while the clock runs (work or break), and the Working pill's dot rings.
        Views.Motion.Blink(BigColon, onHome && state is WorkState.Working or WorkState.OnBreak);
        StripLive.Visibility = Show(state == WorkState.Working);
        Views.Motion.Ring(StripRing, onHome && state == WorkState.Working);
        AutomationProperties.SetName(BigTime, (state == WorkState.OnBreak ? "Break time now: " : "Work time today: ") + DayLog.HoursMinutes(m.Running));
        var moved = state == WorkState.Moved;
        StripMoved.Text = moved ? WorkSummary.MovedLine(m.Timer) : "";
        StripMoved.ToolTip = moved ? StripMoved.Text : null;
        StripMoved.Visibility = Show(moved);
        StripPill.Visibility = Show(!moved);
        BigTime.Visibility = Show(!moved);
        StartDayButton.Visibility = Show(state is WorkState.NotStarted or WorkState.Moved);
        BreakButton.Visibility = Show(state == WorkState.Working);
        EndDayButton.Visibility = Show(state == WorkState.Working);
        EndBreakButton.Visibility = Show(state == WorkState.OnBreak);
        StartAgainButton.Visibility = Show(state == WorkState.Ended);
    }

    private void RenderBanners(TrayModel m)
    {
        NotRunningBanner.Visibility = Show(m.NotRunning);
        NotRunningTitle.Text = Strings.NotRunningTitle;
        NotRunningBody.Text = Strings.Format(Strings.NotRunningBody, m.OwnerName);
        OfflineBanner.Visibility = Show(m.Offline);
        var queued = m.TaskList.Count(TaskBoard.WaitsToSend);
        OfflineText.Text = "Offline. Your times" + (queued > 0 ? $" and {queued} task update{(queued == 1 ? "" : "s")}" : "")
            + " are saved on this PC and sent when you’re back.";
    }

    private TaskItem? _focus;

    /// <summary>v1.4 · Home's focus card: your turn first (Tick step N), then a sent-back task, then one in progress, else the next new one.</summary>
    private void RenderFocus(TrayModel m, bool onHome)
    {
        _focus = m.FocusItem;
        FocusCard.Visibility = Show(onHome && _focus is not null);
        if (_focus is not { } it)
        {
            return;
        }
        var t = it.Task;
        var h = it.Happen;
        FocusKicker.Text = Zinwe.Agent.Core.Tasks.TeamTaskEngine.StatusOf(t) == "progress" ? "Now" : "Up next";
        FocusKicker.SetResourceReference(TextBlock.ForegroundProperty, "Z.Muted");
        var due = Zinwe.Agent.Core.Tasks.TeamTaskEngine.Due(t, it.Ctx);
        FocusDue.Text = due.Short;
        FocusDue.FontWeight = due.Late ? FontWeights.Bold : due.Kind == "today" ? FontWeights.SemiBold : FontWeights.Normal;
        FocusDue.SetResourceReference(TextBlock.ForegroundProperty, due.Late ? "Z.RedText" : due.Kind == "today" ? "Z.StDoing" : "Z.Muted");
        FocusTitle.Content = t.Title;
        AutomationProperties.SetName(FocusTitle, "Open " + t.Title);
        var cta = h.Buttons.FirstOrDefault()?.Label ?? "Open";
        FocusCta.Content = cta;
        FocusCta.Style = (Style)FindResource("Z.BtnSm.Pri");
        AutomationProperties.SetName(FocusCta, cta + ": " + t.Title);
        FocusCard.SetResourceReference(Border.BackgroundProperty, "Z.Surface");
        FocusCard.SetResourceReference(Border.BorderBrushProperty, "Z.Line");
        var (n, done, _) = Zinwe.Agent.Core.Tasks.TeamTaskEngine.Steps(t);
        FocusSteps.Visibility = Show(n > 0);
        if (n > 0)
        {
            FocusStepsText.Text = $"{done}/{n} steps";
            FocusBar.Width = Math.Max(0, (FocusCard.ActualWidth > 0 ? FocusCard.ActualWidth - 110 : 220) * done / n);
        }
    }

    private void RenderTabs(TrayModel m)
    {
        TabHome.IsChecked = m.Tab == Tab.Home;
        TabChat.IsChecked = m.Tab == Tab.Chat;
        TabTasks.IsChecked = m.Tab == Tab.Tasks;
        TabMe.IsChecked = m.Tab == Tab.Me;
        var u = m.Unread;
        Badge(BadgeChat, TabChat, "Chat", m.ChatBadge); // v1.4: unread chats (with team chat), else unread messages
        Badge(BadgeTasks, TabTasks, "Tasks", u.Tasks);
        Badge(BadgeMe, TabMe, "Me", u.Other);
        AutomationProperties.SetName(TabHome, "Home");
    }

    private static void Badge(Border badge, RadioButton tab, string name, int count)
    {
        badge.Visibility = Show(count > 0);
        ((TextBlock)badge.Child).Text = count > 9 ? "9+" : count.ToString();
        AutomationProperties.SetName(tab, count > 0 ? $"{name}, {count} new" : name);
    }

    // What the details card drawn now shows (the task, the minute, the owner), so the status poll's re-render every few
    // seconds keeps the card, its scroll and its focus; the card arrives with a short scale-in only when it opens.
    private (int Id, string Seen)? _detailShown;

    /// <summary>
    /// v1.4 · the member task panel over the window (a card, Home, a notice, a chat card); gone when it closes or the task
    /// does. Rebuilt only when what it shows changed, so the 3 s chat poll keeps its scroll, its focus and what's typed.
    /// </summary>
    private void RenderDetail(TrayModel m)
    {
        var item = m.Tab is Tab.Tasks or Tab.Chat || m.DetailId is not null ? m.PanelItem : null;
        if (item is null)
        {
            if (m.DetailId is not null)
            {
                m.CloseDetail(); // the task went away (deleted, or no longer listed)
            }
            DetailLayer.Visibility = Visibility.Collapsed;
            DetailLayer.Content = null;
            _detailShown = null;
            return;
        }
        if (_detailShown?.Id != item.Key)
        {
            m.ResetEarlier(Views.TaskPanel.EarlierKey(item)); // v1.7 (L31): a task opened again shows its newest lines first
        }
        var chat = "";
        if (m.PanelTab == "chat")
        {
            // v1.7: this chat's link cards (not a card for another thread) and its earlier windows.
            var lines = m.TaskChat(item);
            var pages = m.EarlierPages(Views.TaskPanel.EarlierKey(item));
            chat = string.Join("|", lines.Select(l => l.Text + l.Sending + l.At.Ticks))
                + $"|{m.CardsSignature(lines.Skip(ThreadWindow.Start(lines.Count, pages)).Select(l => l.Text))}|{pages}";
        }
        var seen = System.Text.Json.JsonSerializer.Serialize(item.Task) + $"|{m.Now:yyyyMMddHHmm}|{m.OwnerFirst}|{m.PanelTab}|{m.PanelCard}|{m.PanelMenu}"
            + $"|{m.TodoSharingOn}|{m.Offline}|{chat}|{m.TaskChatSummary(item)}|{item.Ctx.GroupName}|{m.MyName}|{m.UndoLeft(item) > 0}";
        if (_detailShown is { } shown && shown.Id == item.Key && shown.Seen == seen && DetailLayer.Content is not null)
        {
            return;
        }
        var arriving = _detailShown?.Id != item.Key;
        _detailShown = (item.Key, seen);
        DetailLayer.Content = Views.TaskPanel.Build(item, m, arriving);
        DetailLayer.Visibility = Visibility.Visible;
    }

    private void RenderSnack(TrayModel m)
    {
        SnackBar.Visibility = Show(m.Snack is not null);
        if (m.Snack is not { } snack)
        {
            return;
        }
        SnackText.Text = snack.Text;
        // v1.6: a snack with a dot ("Done · Undo") is packed to the left; the others keep their words wide.
        SnackDot.Visibility = Show(snack.Dot);
        SnackTextColumn.Width = snack.Dot ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SnackRestColumn.Width = snack.Dot ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        SnackActions.Children.Clear();
        foreach (var (label, run) in snack.Actions)
        {
            var b = new Button
            {
                // White underlined text, like the snack's words (Tasks v2: no orange on the bar).
                Content = new TextBlock { Text = label, TextDecorations = TextDecorations.Underline },
                Style = (Style)FindResource("Z.IconBtn"), Padding = new Thickness(4, 0, 4, 0), MinHeight = 44,
                FontSize = 12.5, FontWeight = FontWeights.Bold, Margin = new Thickness(6, 0, 0, 0),
            };
            b.Foreground = Brushes.White;
            AutomationProperties.SetName(b, label);
            b.Click += (_, _) => run();
            SnackActions.Children.Add(b);
        }
    }

    private void OnTick()
    {
        if (_model.Stage != Stage.App)
        {
            return;
        }
        var minute = (int)_model.Running.TotalMinutes;
        var clock = DateTime.Now.Minute;
        if (minute == _lastMinute && clock == _lastClockMinute)
        {
            return;
        }
        // Hours and minutes only: the clock text changes once a minute (no ticking seconds in the corner of the eye).
        // The wall clock too, off the clock: due words ("Due in 25 min") and the Tasks clock follow it.
        _lastMinute = minute;
        _lastClockMinute = clock;
        Render();
    }

    // ---- Placement -----------------------------------------------------------------------

    /// <summary>Bottom right, above the taskbar, on the screen with the taskbar's work area; never taller than it.</summary>
    private void PlaceAboveTaskbar()
    {
        var area = WorkArea();
        Height = Math.Min(PanelHeight, Math.Max(400, area.Height - 16));
        Width = PanelWidth;
        Left = area.Right - Width - 12;
        Top = area.Bottom - Height - 10;
    }

    private Rect WorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            var area = Forms.Screen.PrimaryScreen?.WorkingArea ?? Forms.Screen.FromHandle(handle).WorkingArea;
            var toDips = target.TransformFromDevice;
            return new Rect(toDips.Transform(new Point(area.Left, area.Top)), toDips.Transform(new Point(area.Right, area.Bottom)));
        }
        return SystemParameters.WorkArea;
    }

    /// <summary>Windows 11 rounds the corners of a borderless window when asked (no effect on Windows 10).</summary>
    private void RoundCorners()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var round = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
        }
        catch (Exception)
        {
            // Older Windows: square corners.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // ---- Input -----------------------------------------------------------------------------

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled)
        {
            return;
        }
        e.Handled = true;
        if (!_model.Escape())
        {
            TuckAway();
        }
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (_rendering)
        {
            return;
        }
        var tab = sender == TabChat ? Tab.Chat : sender == TabTasks ? Tab.Tasks : sender == TabMe ? Tab.Me : Tab.Home;
        _model.Go(tab);
    }

    private void OnBack(object sender, RoutedEventArgs e) => _model.Back();

    private void OnTuck(object sender, RoutedEventArgs e) => TuckAway();

    private void OnStartDay(object sender, RoutedEventArgs e) => _model.StartDay();

    private void OnAskBreak(object sender, RoutedEventArgs e) => _model.AskBreak();

    private void OnAskOut(object sender, RoutedEventArgs e) => _model.AskOut();

    private void OnEndBreak(object sender, RoutedEventArgs e) => _model.EndBreak();

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        await _model.RefreshStatusAsync();
        RetryButton.IsEnabled = true;
    }

    private void OnMiniPill(object sender, RoutedEventArgs e)
    {
        switch (_model.Timer.State)
        {
            case WorkState.Working or WorkState.OnBreak:
                _model.SetWorkMenu(!_model.WorkMenuOpen);
                break;
            default:
                _model.StartDay();
                break;
        }
    }

    private void OnWorkMenuClosed(object? sender, EventArgs e)
    {
        if (_model.WorkMenuOpen)
        {
            _model.SetWorkMenu(false);
        }
    }

    private void OnWorkMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Tab)
        {
            e.Handled = e.Key == Key.Escape;
            _model.SetWorkMenu(false);
            MiniPill.Focus();
        }
    }

    private void OnMenuBreak(object sender, RoutedEventArgs e) => _model.AskBreak();

    private void OnMenuEndBreak(object sender, RoutedEventArgs e) => _model.EndBreak();

    private void OnMenuEnd(object sender, RoutedEventArgs e) => _model.AskOut();

    private void OnMenuTime(object sender, RoutedEventArgs e)
    {
        _model.SetWorkMenu(false);
        _model.Open(Push.Time);
    }

    private void OnFocusOpen(object sender, RoutedEventArgs e)
    {
        if (_focus is { } it)
        {
            _model.OpenTaskPanel(it.Key);
        }
    }

    private void OnFocusRun(object sender, RoutedEventArgs e)
    {
        if (_focus is not { } it)
        {
            return;
        }
        if (it.Happen.Buttons.FirstOrDefault() is { } b)
        {
            _model.RunTaskAct(it, b.Act);
        }
        else
        {
            _model.OpenTaskPanel(it.Key);
        }
    }

    // ---- Entry points used by the tray icon ---------------------------------------------------

    /// <summary>"Open chat" (tray menu, a message toast).</summary>
    public void FocusChat()
    {
        _model.Go(Tab.Chat);
        ChatView.FocusComposer();
    }

    /// <summary>"What Zinwe records on this PC" (tray menu): Me › Policies &amp; terms.</summary>
    public void ShowRecords()
    {
        if (_model.Stage == Stage.App)
        {
            _model.Go(Tab.Me);
            _model.Open(Push.Privacy);
        }
    }

    /// <summary>FR-14: Send feedback (tray menu).</summary>
    public void ShowFeedback()
    {
        if (_model.Stage == Stage.App)
        {
            _model.Go(Tab.Me);
            _model.OpenSheet(Sheet.Feedback);
        }
    }

    /// <summary>F-13: Report an issue (tray menu), over whatever the window shows, which the report can attach.</summary>
    public void ShowIssue()
    {
        if (_model.Stage != Stage.App)
        {
            return;
        }
        // At once: the capture draws the window's own screen (laid out off-screen when it was hidden or minimized), so
        // it never waits for, or depends on, what is on the desktop.
        _model.OpenIssue();
    }

    /// <summary>
    /// "Attach a screenshot of this window": the screen the member is on, as a PNG at the screen's scale (smaller when
    /// it would pass 5 MB); null when it can't be drawn. Only this window's own visuals are drawn (never the desktop or
    /// another app), without the bottom sheet and its dim, so a sheet open at that moment (or the Report form) never
    /// shows. A hidden or minimized window keeps its last layout; one never shown yet is laid out off-screen first.
    /// </summary>
    internal byte[]? Capture()
    {
        var sheet = SheetSlot.Visibility;
        try
        {
            SheetSlot.Visibility = Visibility.Hidden;
            Root.UpdateLayout();
            if (Root.ActualWidth <= 0 || Root.ActualHeight <= 0)
            {
                var size = new Size(PanelWidth, double.IsNaN(Height) || Height <= 0 ? PanelHeight : Height);
                Root.Measure(size);
                Root.Arrange(new Rect(size));
                Root.UpdateLayout();
            }
            if (Root.ActualWidth <= 0 || Root.ActualHeight <= 0)
            {
                return null;
            }
            var dpi = VisualTreeHelper.GetDpi(Root);
            return IssueReport.Fit(scale => Draw(Root, dpi.DpiScaleX * scale, dpi.DpiScaleY * scale));
        }
        catch (Exception)
        {
            return null; // the report still goes, without the picture
        }
        finally
        {
            SheetSlot.Visibility = sheet;
        }
    }

    private static byte[] Draw(FrameworkElement root, double scaleX, double scaleY)
    {
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(root.ActualWidth * scaleX)),
            Math.Max(1, (int)Math.Ceiling(root.ActualHeight * scaleY)), 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new System.IO.MemoryStream();
        png.Save(stream);
        return stream.ToArray();
    }

    // ---- Window lifetime -----------------------------------------------------------------------

    /// <summary>Hide the window (the title bar buttons, Esc, Ctrl+Alt+Z). Zinwe keeps running in the taskbar.</summary>
    public void TuckAway()
    {
        _model.OnHidden();
        if (!SystemParameters.MinimizeAnimation || WindowState == WindowState.Minimized)
        {
            Hide();
            return;
        }
        // FR-13: Windows' own minimize animation first, then hidden and set back to normal size for next time.
        WindowState = WindowState.Minimized;
        var after = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        after.Tick += (_, _) =>
        {
            after.Stop();
            if (WindowState != WindowState.Minimized)
            {
                return;
            }
            Hide();
            WindowState = WindowState.Normal;
        };
        after.Start();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose)
        {
            _model.Changed -= Render;
            _model.Ticked -= OnTick;
            HighContrastTheme.Changed -= Render;
            return;
        }
        // Employees can't quit the widget; closing just tucks it away. Protection keeps running.
        e.Cancel = true;
        TuckAway();
    }
}
