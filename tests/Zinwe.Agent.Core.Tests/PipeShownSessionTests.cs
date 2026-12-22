using Zinwe.Agent.Core.Ipc;

namespace Zinwe.Agent.Core.Tests;

/// <summary>
/// Review win-n4n6 (wave 10) finding 19 · L74(1): the service counts "the tray window was shown" only from a tray in the
/// Windows session in use (WTSActive), so a background or disconnected session can't pull the live socket back.
/// </summary>
public sealed class PipeShownSessionTests
{
    [Fact]
    public void Shown_counts_only_from_the_session_in_use()
    {
        Assert.True(PipePeers.IsActiveSessionState(0)); // WTSActive
        Assert.False(PipePeers.IsActiveSessionState(4)); // WTSDisconnected: a user switched away, a closed RDP window
        Assert.False(PipePeers.IsActiveSessionState(1)); // WTSConnected without a desktop
        Assert.True(PipePeers.CountsAsShown(true));
        Assert.False(PipePeers.CountsAsShown(false));
        Assert.True(PipePeers.CountsAsShown(null)); // Windows can't say: as before
    }
}
