using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.6 (TASK-03) · "Undo m:ss" on a task the member just finished (the card's foot, the panel's What's happening):
/// the plain (non-primary) task button, its count going down each second on its own, so the views don't redraw every
/// second. At 0 it hides; the model then redraws the views once (<c>UndoTick</c>) and the task's usual button is back.
/// </summary>
public static class UndoButton
{
    /// <summary>The button, or null when this task has no Undo now.</summary>
    public static Button? For(TaskItem it, TrayModel m, bool compact = false, bool small = false)
    {
        var key = it.Key;
        var left = m.UndoLeft(it);
        if (left <= 0)
        {
            return null;
        }
        var b = Tv.Btn(UndoWindows.Label(left), primary: false, () => m.UndoDone(key), UndoWindows.Aria(left), small: small, compact: compact);
        b.ToolTip = m.UndoHint(it);
        void Tick()
        {
            var s = m.UndoLeft(key);
            if (s <= 0)
            {
                b.Visibility = Visibility.Collapsed;
                return;
            }
            b.Content = UndoWindows.Label(s);
            AutomationProperties.SetName(b, UndoWindows.Aria(s));
        }
        b.Loaded += (_, _) =>
        {
            m.Ticked -= Tick;
            m.Ticked += Tick;
            Tick();
        };
        b.Unloaded += (_, _) => m.Ticked -= Tick;
        return b;
    }
}
