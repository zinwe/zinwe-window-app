namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// v1.7 · CHAT-02 (N1) and TASK-04 (N2) in the tray: the status poll while the window is seen, and the add-task sheet.
/// </summary>
public sealed class V17LiveTaskTests
{
    [Theory]
    [InlineData(false, false, 5)]
    [InlineData(false, true, 1)] // new: the window is seen, so a live event shows within a second
    [InlineData(true, false, 1)] // an update or a file moving (as before)
    [InlineData(true, true, 1)]
    public void Status_is_asked_every_second_while_the_window_is_seen(bool busy, bool visible, int seconds) =>
        Assert.Equal(seconds, TrayModel.StatusSeconds(busy, visible));
}
