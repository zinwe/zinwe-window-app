using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.7 (CHAT-03) · a chat bubble's body with its smart parts (WinChat board, <c>chatSmart</c> and <c>chat</c> states): the
/// words (<see cref="BubbleText"/>, still selectable), then a code block with its language and Copy, the link's preview
/// card, a sign-in code box with "Copy code", and the chips ("Copy number", "Write email" / "Copy email", "Open map" /
/// "Copy address", "Copy link"). A line with none of them is the very same <see cref="BubbleText"/> as in v1.6. Used by
/// the admin chat, team chats and task threads.
/// </summary>
internal static class SmartBubble
{
    /// <summary>
    /// The bubble body of <paramref name="body"/>. <paramref name="preview"/> = the preview card the tray holds for a link
    /// (<see cref="TrayModel.PreviewFor"/>); the other parameters are <see cref="BubbleText.Build(string, IReadOnlyList{string}?, double, Func{BubbleText, IReadOnlyList{MenuEntry}}?, double?)"/>'s.
    /// </summary>
    public static FrameworkElement Build(string body, IReadOnlyList<string>? names = null, double size = 13.5,
        Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu = null, double? lineHeight = null, Func<string, LinkPreview?>? preview = null) =>
        Build(SmartBubbles.Of(body, names, preview), size, lineMenu, lineHeight);

    public static FrameworkElement Build(SmartParts parts, double size = 13.5, Func<BubbleText, IReadOnlyList<MenuEntry>>? lineMenu = null,
        double? lineHeight = null)
    {
        var words = BubbleText.Build(parts, size, lineMenu, lineHeight);
        if (parts.IsPlain)
        {
            return words;
        }
        var stack = new StackPanel { Tag = parts };
        if (parts.Segs.Count > 0)
        {
            stack.Children.Add(words);
        }
        else
        {
            // Only a code block: no words to right-click, so the bubble itself keeps the line's menu (Copy, Reply, Edit…).
            words.LendMenuTo(stack);
        }
        foreach (var code in parts.Codes) // up to 3 (L66)
        {
            stack.Children.Add(Spaced(CodeBox(code), stack));
        }
        if (parts.Link is { } link)
        {
            stack.Children.Add(Spaced(LinkCard(link), stack));
        }
        if (parts.Otp is { } otp)
        {
            stack.Children.Add(Spaced(OtpBox(otp), stack));
        }
        if (parts.Chips.Count > 0)
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var chip in parts.Chips)
            {
                var b = Chip(chip);
                b.Margin = new Thickness(0, 0, 6, 6);
                row.Children.Add(b);
            }
            row.Margin = new Thickness(0, stack.Children.Count > 0 ? 8 : 0, -6, -6); // 6 px gaps, none past the last row
            stack.Children.Add(row);
        }
        return stack;
    }

    /// <summary>8 px over a part that follows another (the board's margin-top: 8px).</summary>
    private static FrameworkElement Spaced(FrameworkElement el, Panel before)
    {
        el.Margin = new Thickness(0, before.Children.Count > 0 ? 8 : 0, 0, 0);
        return el;
    }

    // ---- Chips -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A chip (<c>.z7-chip</c>): 28 px tall, 8 px corners, a hairline (Z.Line2, Z.Ink2 on hover), the surface colour, a
    /// 13 px icon and 12 px semibold words. Copy shows "Copied" with a green tick for <see cref="BubbleText.CopiedFor"/>;
    /// Open hands a map or a new email to the default browser or mail app (http, https and mailto: only).
    /// </summary>
    internal static Button Chip(SmartChip chip, bool bare = false)
    {
        var mark = new Mark(chip.Icon, "Z.Ink2", 13) { Margin = new Thickness(0, 0, 6, 0) };
        var label = new TextBlock { Text = chip.Label, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
        var inner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { mark, label } };
        var face = new Border
        {
            Height = bare ? 26 : 28, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8, 0, 10, 0),
            Child = inner, SnapsToDevicePixels = true,
        };
        if (bare)
        {
            face.BorderBrush = Brushes.Transparent;
            face.Background = Brushes.Transparent;
        }
        else
        {
            face.SetResourceReference(Border.BorderBrushProperty, "Z.Line2");
            face.SetResourceReference(Border.BackgroundProperty, "Z.Surface");
        }
        var b = new Button { Content = face, Style = (Style)Application.Current.FindResource("Z.TvBare"), HorizontalAlignment = HorizontalAlignment.Left, Tag = chip };
        AutomationProperties.SetName(b, chip.Aria);
        b.ToolTip = chip.Act == SmartChipAct.Open ? chip.Aria : null;
        if (!bare)
        {
            b.MouseEnter += (_, _) => face.SetResourceReference(Border.BorderBrushProperty, "Z.Ink2");
            b.MouseLeave += (_, _) => face.SetResourceReference(Border.BorderBrushProperty, "Z.Line2");
        }
        DispatcherTimer? back = null;
        b.Click += (_, e) =>
        {
            e.Handled = true;
            if (!Run(chip) || chip.Act != SmartChipAct.Copy)
            {
                return;
            }
            label.Text = "Copied";
            mark.Show(Ui.Icon.Check, "Z.Ok");
            AutomationProperties.SetName(b, "Copied");
            back?.Stop();
            back = new DispatcherTimer { Interval = BubbleText.CopiedFor };
            back.Tick += (_, _) =>
            {
                back.Stop();
                label.Text = chip.Label;
                mark.Show(chip.Icon, "Z.Ink2");
                AutomationProperties.SetName(b, chip.Aria);
            };
            back.Start();
        };
        return b;
    }

    /// <summary>What a chip does: copy (false when the clipboard is busy) or open outside the app (false when not allowed).</summary>
    internal static bool Run(SmartChip chip) =>
        chip.Act == SmartChipAct.Copy ? ChatLinks.Copy(chip.Value) : ChatLinks.OpenOutside(chip.Value);

    // ---- Boxes -----------------------------------------------------------------------------------------------------

    /// <summary>The sign-in code box (<c>.z7-otp</c>): the digits big in the monospace font, spaced, and "Copy code".</summary>
    internal static FrameworkElement OtpBox(string otp)
    {
        var digits = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var d in otp)
        {
            var t = new TextBlock { Text = d.ToString(), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 2.5, 0) };
            t.SetResourceReference(TextBlock.FontFamilyProperty, "Z.Mono");
            t.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
            digits.Children.Add(t);
        }
        AutomationProperties.SetName(digits, "Code " + otp);
        var copy = Chip(new SmartChip("Copy code", otp, "Copy the code", SmartChipAct.Copy, SmartBubbles.IcoCopy));
        copy.Margin = new Thickness(8, 0, 0, 0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(digits);
        Grid.SetColumn(copy, 1);
        grid.Children.Add(copy);
        return new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(12, 6, 6, 6), Child = grid,
        }.Res(Border.BackgroundProperty, "Z.Fill").Res(Border.BorderBrushProperty, "Z.Line");
    }

    /// <summary>
    /// The code block (<c>.z7-code</c>): a 34 px header with the language and a borderless Copy, then the code in the
    /// monospace font, never wrapped (wide code scrolls sideways; the wheel still scrolls the thread).
    /// </summary>
    internal static FrameworkElement CodeBox(SmartCode code)
    {
        var lang = new TextBlock { Text = code.Lang, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        lang.SetResourceReference(TextBlock.ForegroundProperty, "Z.Muted");
        var copy = Chip(new SmartChip("Copy", code.Text, "Copy the code", SmartChipAct.Copy, SmartBubbles.IcoCopy), bare: true);
        copy.VerticalAlignment = VerticalAlignment.Center;
        var head = new Grid { Height = 34 };
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(lang);
        Grid.SetColumn(copy, 1);
        head.Children.Add(copy);
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 0, 3, 0), Child = head }
            .Res(Border.BorderBrushProperty, "Z.Line");

        var text = new TextBlock { Text = code.Text, FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(10, 8, 10, 10) };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "Z.Mono");
        text.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink");
        AutomationProperties.SetName(text, "Code: " + code.Text);
        var scroll = new ScrollViewer
        {
            Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        if (Application.Current?.TryFindResource("Z.ScrollX") is Style sx)
        {
            scroll.Style = sx;
        }
        scroll.PreviewMouseWheel += (_, e) =>
        {
            // Up / down is the thread's, not this block's.
            e.Handled = true;
            if (VisualTreeHelper.GetParent(scroll) is UIElement parent)
            {
                parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = scroll });
            }
        };
        var stack = new StackPanel { Children = { header, scroll } };
        return new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), MinWidth = 220, Child = stack, ClipToBounds = true,
            SnapsToDevicePixels = true,
        }.Res(Border.BackgroundProperty, "Z.Fill").Res(Border.BorderBrushProperty, "Z.Line");
    }

    /// <summary>
    /// The link's preview card (<c>.z7-link</c>): the site's first letter in a 36 px tile (the tray never loads the icon from
    /// the web), the title and the site, and the open-outside arrow. A click opens the link in the default browser.
    /// </summary>
    internal static Button LinkCard(SmartLink link)
    {
        var p = link.Preview;
        var host = CardHost(link.Url);
        var initial = new TextBlock
        {
            Text = (host.Length > 0 ? host[..1] : p.Site.Length > 0 ? p.Site[..1] : "?").ToUpperInvariant(), FontSize = 14, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, "Z.Ink2");
        var tile = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = initial }
            .Res(Border.BackgroundProperty, "Z.Fill").Res(Border.BorderBrushProperty, "Z.Line");
        var title = Ui.Text(p.Title, 13, FontWeights.SemiBold, "Z.Ink", trim: true);
        var site = Ui.Text(SiteLine(p.Site, host), 12, fg: "Z.Muted", trim: true);
        var texts = new StackPanel { Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Children = { title, site } };
        var arrow = new Mark(SmartBubbles.IcoOpen, "Z.Muted", 15) { VerticalAlignment = VerticalAlignment.Center };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(tile);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        Grid.SetColumn(arrow, 2);
        grid.Children.Add(arrow);
        var face = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(8, 8, 10, 8), Child = grid }
            .Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, "Z.Line");
        var b = new Button
        {
            Content = face, Style = (Style)Application.Current.FindResource("Z.TvBare"), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = link,
            ToolTip = link.Url,
        };
        AutomationProperties.SetName(b, $"Open {p.Title} on {(host.Length > 0 ? host : p.Site)} in your browser");
        b.MouseEnter += (_, _) => face.SetResourceReference(Border.BorderBrushProperty, "Z.Ink2");
        b.MouseLeave += (_, _) => face.SetResourceReference(Border.BorderBrushProperty, "Z.Line");
        b.Click += (_, e) =>
        {
            e.Handled = true;
            ChatLinks.OpenOutside(link.Url);
        };
        return b;
    }

    /// <summary>
    /// The host a card's click opens, as ASCII (punycode for an international name, so a look-alike can't pass as the
    /// real one), without "www.". Empty when the address can't be read.
    /// </summary>
    internal static string CardHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }
        var host = uri.IdnHost.TrimEnd('.');
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    /// <summary>
    /// The line under a card's title. The site's name comes from the page (its author picks it), so it never stands
    /// alone: the host the click opens is always on the line ("lumen.in", or "PayPal · evil.example").
    /// </summary>
    internal static string SiteLine(string site, string host)
    {
        site = site.Trim();
        if (host.Length == 0)
        {
            return site;
        }
        var bare = site.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? site[4..] : site;
        return site.Length == 0 || bare.Equals(host, StringComparison.OrdinalIgnoreCase) ? host : site + " · " + host;
    }

    /// <summary>
    /// A stroked 24-unit icon drawn straight onto the element (no Viewbox, Canvas or Path: a thread with many chips opens
    /// about as fast as one without).
    /// </summary>
    internal sealed class Mark : FrameworkElement
    {
        public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
            nameof(Ink), typeof(Brush), typeof(Mark), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        private static readonly Dictionary<string, Geometry> Shapes = [];
        private Geometry _shape;

        public Mark(string data, string inkKey, double size)
        {
            Width = Height = size;
            _shape = Shape(data);
            Data = data;
            IsHitTestVisible = false;
            SetResourceReference(InkProperty, inkKey);
        }

        /// <summary>The icon drawn now (tests).</summary>
        public string Data { get; private set; }

        public Brush? Ink
        {
            get => (Brush?)GetValue(InkProperty);
            set => SetValue(InkProperty, value);
        }

        public void Show(string data, string inkKey)
        {
            _shape = Shape(data);
            Data = data;
            SetResourceReference(InkProperty, inkKey);
            InvalidateVisual();
        }

        private static Geometry Shape(string data)
        {
            lock (Shapes)
            {
                if (!Shapes.TryGetValue(data, out var g))
                {
                    g = Geometry.Parse(data);
                    g.Freeze();
                    Shapes[data] = g;
                }
                return g;
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (Ink is not { } ink)
            {
                return;
            }
            var size = Math.Min(Width, Height);
            dc.PushTransform(new ScaleTransform(size / 24, size / 24));
            dc.DrawGeometry(null, new Pen(ink, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, _shape);
            dc.Pop();
        }
    }
}
