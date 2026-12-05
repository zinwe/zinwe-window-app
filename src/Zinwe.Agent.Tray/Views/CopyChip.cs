using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.6 (CHAT-01) · the small Copy button right after a link, email or phone number in a chat bubble (the WinChat
/// board's <c>.zw-cp</c>: 18 px wide, a 12 px glyph). A click copies the token, then shows a tick (Z.Ok) for
/// <see cref="BubbleText.CopiedFor"/>. Hand cursor; tooltip and Narrator name "Copy link" / "Copy email address" /
/// "Copy number"; Narrator sees a button it can invoke.
/// <para>
/// It draws its glyph itself (no Button, template, Viewbox or Path): a thread of 500 lines with links opens about as fast
/// as one without.
/// </para>
/// </summary>
internal sealed class CopyChip : FrameworkElement
{
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink), typeof(Brush), typeof(CopyChip), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Geometry CopyGlyph = Frozen(BubbleText.IcoCopy);
    private static readonly Geometry CheckGlyph = Frozen(Ui.Icon.Check);

    private DispatcherTimer? _back;

    public CopyChip(BubbleSeg seg)
    {
        Seg = seg;
        Width = BubbleText.ChipWidth;
        Height = BubbleText.ChipHeight;
        Cursor = Cursors.Hand;
        Focusable = false; // inside the words: the mouse uses it; the keyboard copies with the menu
        ToolTip = seg.CopyLabel;
        AutomationProperties.SetName(this, seg.CopyLabel);
        SetResourceReference(InkProperty, "Z.Muted");
    }

    /// <summary>The token it copies.</summary>
    public BubbleSeg Seg { get; }

    /// <summary>Showing the tick (just copied).</summary>
    public bool Copied { get; private set; }

    public Brush? Ink
    {
        get => (Brush?)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    /// <summary>Copy the token and show the tick for a moment. Does nothing when the clipboard is busy.</summary>
    internal void Click()
    {
        if (!ChatLinks.Copy(Seg.CopyValue))
        {
            return;
        }
        Show(copied: true);
        _back?.Stop();
        _back = new DispatcherTimer { Interval = BubbleText.CopiedFor };
        _back.Tick += (_, _) =>
        {
            _back.Stop();
            Show(copied: false);
        };
        _back.Start();
    }

    private void Show(bool copied)
    {
        Copied = copied;
        SetResourceReference(InkProperty, copied ? "Z.Ok" : "Z.Muted");
        ToolTip = copied ? "Copied" : Seg.CopyLabel;
        AutomationProperties.SetName(this, copied ? "Copied" : Seg.CopyLabel);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // the whole box takes the click
        if (Ink is not { } ink)
        {
            return;
        }
        // The 24-unit glyph at 12 px, centred; stroke 2 (the tick 2.5) in glyph units, round ends like Ui.Glyph.
        var glyph = BubbleText.ChipGlyph;
        dc.PushTransform(new TranslateTransform((RenderSize.Width - glyph) / 2, (RenderSize.Height - glyph) / 2));
        dc.PushTransform(new ScaleTransform(glyph / 24, glyph / 24));
        var pen = new Pen(ink, Copied ? 2.5 : 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(null, pen, Copied ? CheckGlyph : CopyGlyph);
        dc.Pop();
        dc.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true; // not the start of a selection in the bubble
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!IsMouseCaptured)
        {
            return;
        }
        ReleaseMouseCapture();
        if (new Rect(RenderSize).Contains(e.GetPosition(this)))
        {
            Click();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static Geometry Frozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    /// <summary>Narrator: a button named "Copy link" (etc.) that Invoke copies.</summary>
    private sealed class Peer(CopyChip chip) : FrameworkElementAutomationPeer(chip), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override string GetClassNameCore() => "Button";

        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.Invoke ? this : base.GetPattern(pattern);

        public void Invoke() => chip.Click();
    }
}
