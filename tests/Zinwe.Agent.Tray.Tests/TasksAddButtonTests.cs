using System.Windows;
using System.Windows.Controls;
using Zinwe.Agent.Tray.Views;

namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.6 (TASK-02) guard: the Tasks tab's "+ Add" sits in the fixed top row of the layout, never inside a scroller, so a
/// long list (or big text) can't push it out of sight. Parses the real XAML.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class TasksAddButtonTests
{
    [Fact]
    public void The_Add_button_stays_in_the_fixed_top_row_outside_any_scroller()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.ResourceAssembly ??= typeof(App).Assembly;
                var app = Application.Current as App ?? new App();
                app.InitializeComponent();
                var view = new TasksView();
                var layout = Assert.IsType<Grid>(view.FindName("Layout"));
                var add = Assert.IsType<Button>(view.FindName("AddButton"));
                var list = Assert.IsType<ScrollViewer>(view.FindName("ListScroller"));

                // The top row is sized to its content; the list's row takes the rest.
                Assert.Equal(GridUnitType.Auto, layout.RowDefinitions[0].Height.GridUnitType);
                Assert.Equal(GridUnitType.Star, layout.RowDefinitions[^1].Height.GridUnitType);

                // Walk up from the button to the layout: no scroller on the way, and the layout's child holding it is row 0.
                DependencyObject at = add;
                DependencyObject? child = null;
                while (!ReferenceEquals(at, layout))
                {
                    Assert.IsNotType<ScrollViewer>(at);
                    child = at;
                    at = LogicalTreeHelper.GetParent(at) ?? throw new InvalidOperationException("AddButton is not inside Layout");
                }
                Assert.Equal(0, Grid.GetRow((UIElement)child!));

                // And the list scrolls below it, in the last row.
                at = list;
                while (LogicalTreeHelper.GetParent(at) is { } up && !ReferenceEquals(up, layout))
                {
                    at = up;
                }
                Assert.Equal(layout.RowDefinitions.Count - 1, Grid.GetRow((UIElement)at));
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }
}
