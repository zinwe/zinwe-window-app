using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.8 · a screen reader's view of the Drive parts: one choice of a group (the ask sheet's two places, the picker's kind
/// chips) reads as a radio button with its selection state, not a plain button; the upload bar reads as a progress bar
/// with its value. The look stays the drawn one (the theme's button styles), only the automation peer changes.
/// </summary>
internal sealed class ChoiceButton : Button
{
    /// <summary>This choice is the picked one of its group.</summary>
    public bool Chosen { get; set; }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChoicePeer(this);

    private sealed class ChoicePeer(ChoiceButton owner) : ButtonAutomationPeer(owner), ISelectionItemProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.RadioButton;

        protected override string GetClassNameCore() => "RadioButton";

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.SelectionItem ? this : base.GetPattern(patternInterface);

        public bool IsSelected => owner.Chosen;

        public IRawElementProviderSimple? SelectionContainer => null;

        public void Select()
        {
            if (!owner.Chosen)
            {
                ((IInvokeProvider)this).Invoke();
            }
        }

        public void AddToSelection() => throw new InvalidOperationException("One choice at a time.");

        public void RemoveFromSelection() => throw new InvalidOperationException("Pick the other choice instead.");
    }
}

/// <summary>The drawn upload bar (a grid with a filled part): a read-only progress bar 0–100 for a screen reader.</summary>
internal sealed class ProgressGrid : Grid
{
    public double Value { get; init; }

    protected override AutomationPeer OnCreateAutomationPeer() => new ProgressPeer(this);

    private sealed class ProgressPeer(ProgressGrid owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override string GetClassNameCore() => "ProgressBar";

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);

        public double Value => owner.Value;

        public bool IsReadOnly => true;

        public double Maximum => 100;

        public double Minimum => 0;

        public double LargeChange => 10;

        public double SmallChange => 1;

        public void SetValue(double value) => throw new InvalidOperationException("The upload sets its own progress.");
    }
}

/// <summary>Builders for the accessible Drive controls (styled like <see cref="Tv"/>'s buttons).</summary>
internal static class DriveA11y
{
    /// <summary>A choice styled as <see cref="Tv.Bare"/> around <paramref name="content"/>.</summary>
    public static ChoiceButton BareChoice(UIElement content, bool chosen, Action pick, string aria) =>
        Wire(new ChoiceButton { Content = content, Chosen = chosen, Style = (Style)Application.Current.FindResource("Z.TvBare") }, pick, aria);

    /// <summary>A chip styled as a compact <see cref="Tv.Btn"/> (the primary look when chosen).</summary>
    public static ChoiceButton ChipChoice(string label, bool chosen, Action pick) =>
        Wire(new ChoiceButton { Content = label, Chosen = chosen, Style = (Style)Application.Current.FindResource(chosen ? "Z.TvBtnXs.Pri" : "Z.TvBtnXs") },
            pick, label);

    private static ChoiceButton Wire(ChoiceButton b, Action pick, string aria)
    {
        b.Click += (_, e) =>
        {
            e.Handled = true;
            pick();
        };
        AutomationProperties.SetName(b, aria);
        AutomationProperties.SetItemStatus(b, b.Chosen ? "Selected" : "");
        return b;
    }
}
