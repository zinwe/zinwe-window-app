using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.7 · CHAT-04 · the voice note parts of a chat (WinChat board, <c>chatVoice</c> / <c>chat</c>): the mic in place of
/// Send while the box is empty, the recording bar, and the player bubble. Made once per composer and kept across its
/// redraws, so a held mic never loses the mouse.
/// </summary>
public static class VoiceViews
{
    public const string IcoMic = "M12 3a3 3 0 0 0-3 3v6a3 3 0 0 0 6 0V6a3 3 0 0 0-3-3zM5 11a7 7 0 0 0 14 0M12 18v3";
    public const string IcoBin = "M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13";
    public const string IcoPlay = "M8 5v14l11-7z";
    public const string IcoPause = "M8 5v14M16 5v14";
    public const string IcoSend = "M12 19V5M6 11l6-6 6 6";

    /// <summary>Bars of heights 0…1, <paramref name="played"/> of them in the strong colour.</summary>
    internal static StackPanel Bars(IReadOnlyList<double> heights, int played, double tall = 22, string on = "Z.Orange", string off = "Z.Line2")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Height = tall };
        for (var i = 0; i < heights.Count; i++)
        {
            var bar = new Rectangle
            {
                Width = 3, Height = Math.Max(3, Math.Round(heights[i] * tall)), RadiusX = 1.5, RadiusY = 1.5,
                Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            bar.SetResourceReference(Shape.FillProperty, i < played ? on : off);
            row.Children.Add(bar);
        }
        // Panels and shapes make no automation peers: Narrator reads the bubble's name, never the bars.
        return row;
    }

    /// <summary>The player bubble of a voice note (a line's file that <see cref="VoiceNotes.IsVoiceNote"/>).</summary>
    public static FrameworkElement Bubble(TrayModel m, ChatFile f, string? senderFirst, bool mine) => new VoiceBubble(m, f, senderFirst, mine);
}

/// <summary>Play / pause, the bars that fill as it plays, "0:07 / 0:18", the speed pill, and the note while it can't play.</summary>
internal sealed class VoiceBubble : Border
{
    private const int BarCount = 28;
    private readonly TrayModel _m;
    private readonly ChatFile _f;
    private readonly string? _first;
    private readonly bool _mine;
    private readonly IReadOnlyList<double> _heights;
    private readonly Border _play;
    private readonly ContentControl _bars = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = Ui.Text("", 12, fg: "Z.Muted");
    private readonly Button _speed;
    private readonly TextBlock _speedText = Ui.Text("", 11.5, FontWeights.SemiBold, "Z.Ink2");
    private readonly TextBlock _note = Ui.Text("", 12, fg: "Z.Muted", wrap: true);
    private readonly Button _playButton;
    private readonly Button _fix;

    public VoiceBubble(TrayModel m, ChatFile f, string? senderFirst, bool mine)
    {
        _m = m;
        _f = f;
        _first = senderFirst;
        _mine = mine;
        _heights = VoiceNotes.WaveBars(f.Id, BarCount);
        MinWidth = 220;
        MaxWidth = 264;
        Padding = new Thickness(0, 2, 0, 2);
        _play = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17) }.Res(BackgroundProperty, "Z.Orange");
        _playButton = Tv.Bare(_play, () => _m.ToggleVoice(_f, _first, _mine), VoiceNotes.PlayName);
        _speed = Tv.Bare(new Border { Padding = new Thickness(7, 2, 7, 2), CornerRadius = new CornerRadius(9), Child = _speedText }
            .Res(BackgroundProperty, "Z.Fill"), _m.NextVoiceSpeed, "Playback speed");
        _speed.Margin = new Thickness(6, 0, 0, 0);
        _speed.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_playButton);
        var mid = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        mid.Children.Add(_bars);
        _time.Margin = new Thickness(0, 3, 0, 0);
        mid.Children.Add(_time);
        Grid.SetColumn(mid, 1);
        grid.Children.Add(mid);
        Grid.SetColumn(_speed, 2);
        grid.Children.Add(_speed);
        var stack = new StackPanel();
        stack.Children.Add(grid);
        _note.Margin = new Thickness(2, 6, 0, 0);
        stack.Children.Add(_note);
        // "Download it instead": the usual download (or File Explorer on the member's own copy) when it can't play here.
        _fix = Tv.Btn(VoiceNotes.DownloadText, false, () => _m.VoiceFixAction(_f, _first, _mine), VoiceNotes.DownloadText + " " + f.Name, compact: true);
        _fix.HorizontalAlignment = HorizontalAlignment.Left;
        _fix.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(_fix);
        Child = stack;
        // WinChat board aria: "Voice note from Priya, 0:14" (the member's own: "from you").
        AutomationProperties.SetName(this, VoiceNotes.BubbleName(mine ? "you" : f.FirstName(senderFirst), f.DurationS));
        Update();
        // Ten times a second while it plays (bars and time), and on any change of the model (play, pause, the decode, a failure).
        Loaded += (_, _) =>
        {
            _m.Player.Tick += Update;
            _m.Changed += Update;
            Update();
        };
        Unloaded += (_, _) =>
        {
            _m.Player.Tick -= Update;
            _m.Changed -= Update;
        };
    }

    internal VoiceView View => _m.VoiceViewOf(_f, _first, _mine);

    private void Update()
    {
        var v = View;
        _play.Child = v.Busy ? Ui.Text("…", 14, FontWeights.Bold, "Z.OnOrange").Centered()
            : Ui.Glyph(v.Playing ? VoiceViews.IcoPause : VoiceViews.IcoPlay, 14, "Z.OnOrange", 2.4);
        _play.Opacity = v.CanPlay ? 1 : 0.45;
        _playButton.IsEnabled = v.CanPlay && !v.Busy;
        AutomationProperties.SetName(_playButton, v.Playing ? VoiceNotes.PauseName : VoiceNotes.PlayName);
        _bars.Content = VoiceViews.Bars(_heights, VoiceNotes.PlayedBars(v.Position, v.Duration, BarCount), 22, "Z.Orange", "Z.Line2");
        _time.Text = VoiceNotes.PlayerTime(v.Position, v.Duration, v.Started);
        _speedText.Text = VoiceNotes.SpeedLabel(v.Speed);
        _speed.Visibility = v.Started ? Visibility.Visible : Visibility.Collapsed;
        _note.Text = v.Note ?? "";
        _note.Visibility = v.Note is null ? Visibility.Collapsed : Visibility.Visible;
        _fix.Visibility = v.Fix == VoiceFix.None ? Visibility.Collapsed : Visibility.Visible;
        var fixWords = v.Fix == VoiceFix.ShowOwn ? VoiceNotes.ShowInFolderText : VoiceNotes.DownloadText;
        if (_fix.Content is not string current || current != fixWords)
        {
            _fix.Content = fixWords;
            AutomationProperties.SetName(_fix, fixWords + " " + _f.Name);
        }
    }
}

/// <summary>
/// The mic: hold to record (release sends, slide left cancels), or a short press = click to start (then Cancel / Send, L35).
/// Space or Enter work as a click. Shown in place of Send while the message box is empty.
/// </summary>
internal sealed class MicButton : Button
{
    private readonly TrayModel _m;
    private readonly Func<string?> _key;
    private readonly Border _disc;
    private readonly Stopwatch _held = new();
    private Point _downAt;
    private bool _down;

    public MicButton(TrayModel m, Func<string?> key)
    {
        _m = m;
        _key = key;
        Style = (Style)Application.Current.FindResource("Z.TvBare");
        _disc = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Child = Ui.Glyph(VoiceViews.IcoMic, 16, "Z.Ink2", 2) };
        Content = _disc;
        VerticalAlignment = VerticalAlignment.Bottom;
        ToolTip = VoiceNotes.MicTooltip;
        AutomationProperties.SetName(this, VoiceNotes.MicTooltip);
        Click += (_, e) =>
        {
            e.Handled = true;
            if (_key() is { } k)
            {
                _m.VoiceClick(k); // the keyboard (the mouse is handled below)
            }
        };
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        LostMouseCapture += (_, _) =>
        {
            if (_down)
            {
                _down = false;
                _m.VoiceUp(_held.Elapsed.TotalMilliseconds, VoiceNotes.CancelSlidePx); // the window lost the mouse: nothing goes
            }
        };
        Refresh();
    }

    /// <summary>
    /// Orange while recording (the board's mic); after a click (L35) it is the orange Send arrow, since pressing it sends;
    /// plain otherwise.
    /// </summary>
    public void Refresh()
    {
        var on = _m.IsRecording(_key());
        var send = on && _m.VoiceClickMode;
        _disc.SetResourceReference(Border.BackgroundProperty, on ? "Z.Orange" : "Z.Fill");
        _disc.Child = Ui.Glyph(send ? VoiceViews.IcoSend : VoiceViews.IcoMic, send ? 15 : 16, on ? "Z.OnOrange" : "Z.Ink2", send ? 2.4 : 2);
        var name = send ? "Send voice note" : on ? VoiceNotes.HoldRecordingText(null) : VoiceNotes.MicTooltip;
        AutomationProperties.SetName(this, name);
        ToolTip = send ? "Send voice note" : VoiceNotes.MicTooltip;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_key() is not { } key)
        {
            return;
        }
        if (_m.IsRecording(key) && _m.VoiceClickMode)
        {
            _m.SendVoice(); // the orange mic of a clicked recording sends it
            return;
        }
        if (!_m.VoiceDown(key))
        {
            return;
        }
        _down = true;
        _downAt = e.GetPosition(this);
        _held.Restart();
        CaptureMouse();
        Refresh();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_down)
        {
            _m.VoiceSlide(_downAt.X - e.GetPosition(this).X);
        }
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!_down)
        {
            return;
        }
        e.Handled = true;
        _down = false;
        var slid = _downAt.X - e.GetPosition(this).X;
        ReleaseMouseCapture();
        _m.VoiceUp(_held.Elapsed.TotalMilliseconds, slid);
        Refresh();
    }
}

/// <summary>
/// The recording bar (chatVoice board): bin, red dot, m:ss, live bars, then "‹ Slide to cancel" while held, or Cancel after
/// a click (the mic beside it has become Send). It sits over the message box of the composer while recording, and
/// <see cref="StatusLine"/> (placed under the composer by its host) says "Recording. Release the mic to send to Ananya." It
/// redraws itself as sound comes in; slid far enough it turns red: "Release to cancel" (chatVoiceCancel).
/// </summary>
internal sealed class RecordingBar : Border
{
    private readonly TrayModel _m;
    private readonly TextBlock _clock = Ui.Text("0:00", 13, FontWeights.SemiBold, "Z.Ink");
    private readonly ContentControl _bars = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _hint = Ui.Text(VoiceNotes.SlideText, 12.5, fg: "Z.Muted");
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public RecordingBar(TrayModel m)
    {
        _m = m;
        MinHeight = 38;
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(0, 0, 6, 0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var bin = Tv.Icon(VoiceViews.IcoBin, m.CancelVoice, VoiceNotes.DiscardText, glyph: 15, stroke: "Z.RedText");
        bin.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(bin);
        var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(4, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }.Res(Shape.FillProperty, "Z.RedText");
        Grid.SetColumn(dot, 1);
        grid.Children.Add(dot);
        _clock.VerticalAlignment = VerticalAlignment.Center;
        _clock.Margin = new Thickness(0, 0, 10, 0);
        _clock.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        AutomationProperties.SetName(_clock, "Recording time");
        Grid.SetColumn(_clock, 2);
        grid.Children.Add(_clock);
        var mid = new Grid { ClipToBounds = true };
        mid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mid.ColumnDefinitions.Add(new ColumnDefinition());
        mid.Children.Add(_bars);
        _hint.VerticalAlignment = VerticalAlignment.Center;
        _hint.HorizontalAlignment = HorizontalAlignment.Right;
        _hint.TextTrimming = TextTrimming.CharacterEllipsis;
        _hint.Margin = new Thickness(8, 0, 4, 0);
        Grid.SetColumn(_hint, 1);
        mid.Children.Add(_hint);
        Grid.SetColumn(mid, 3);
        grid.Children.Add(mid);
        Grid.SetColumn(_buttons, 4);
        grid.Children.Add(_buttons);
        Child = grid;
        StatusLine.Margin = new Thickness(2, 6, 0, 0);
        AutomationProperties.SetLiveSetting(StatusLine, AutomationLiveSetting.Polite);
        _timer.Tick += (_, _) => Update();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _m.VoiceMoved += Update;
                _timer.Start();
                Update();
            }
            else
            {
                _m.VoiceMoved -= Update;
                _timer.Stop();
            }
        };
    }

    /// <summary>The line under the composer while recording; the host places it (and shows it while recording).</summary>
    public TextBlock StatusLine { get; } = Ui.Text("", 12, fg: "Z.Muted", wrap: true);

    /// <summary>Who the note goes to ("Ananya"), for the hold line.</summary>
    public string? To { get; set; }

    public void Update()
    {
        var r = _m.Recorder;
        var ms = r?.ElapsedMs ?? 0;
        _clock.Text = VoiceNotes.Clock(ms / 1000);
        var click = _m.VoiceClickMode;
        var capped = r?.Capped == true;
        var progress = click ? 0 : VoiceNotes.SlideProgress(_m.VoiceSlid);
        var cancelling = progress >= 1;
        _bars.Content = VoiceViews.Bars(VoiceNotes.LiveBars(r?.Levels ?? [], 22), 22, 20, cancelling ? "Z.RedText" : "Z.Ink2", "Z.Line2");
        SetResourceReference(BackgroundProperty, cancelling ? "Z.RedTint" : "Z.Fill");
        _hint.Text = cancelling ? VoiceNotes.ReleaseCancelText : VoiceNotes.SlideText;
        _hint.SetResourceReference(TextBlock.ForegroundProperty, cancelling ? "Z.RedText" : "Z.Muted");
        _hint.Opacity = cancelling ? 1 : 1 - 0.6 * progress;
        _hint.Visibility = click ? Visibility.Collapsed : Visibility.Visible;
        StatusLine.Text = cancelling ? VoiceNotes.NothingSentText
            : capped ? VoiceNotes.CappedText : click ? VoiceNotes.ClickRecordingText : VoiceNotes.HoldRecordingText(To);
        if (click && _buttons.Children.Count == 0)
        {
            var cancel = Tv.Bare(Ui.Text(VoiceNotes.CancelText, 13, FontWeights.SemiBold, "Z.Ink2").Centered(6), _m.CancelVoice, VoiceNotes.CancelText);
            cancel.VerticalAlignment = VerticalAlignment.Center;
            _buttons.Children.Add(cancel);
        }
        else if (!click && _buttons.Children.Count > 0)
        {
            _buttons.Children.Clear();
        }
    }
}
