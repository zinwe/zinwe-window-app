using System.IO;
using Zinwe.Agent.Core.Ipc;

namespace Zinwe.Agent.Tray;

/// <summary>
/// v1.7 · L74(1) · the tray window was shown: tell the service, which takes back a live socket that another tab or PC
/// replaced (4409) instead of waiting its 60 minutes. At most once per <see cref="ShownTellGap"/>; an older service answers
/// "not supported" and nothing changes. Never waited on: the window opens at once.
/// </summary>
public sealed partial class TrayModel
{
    /// <summary>Shows closer together than this are told once (the service has its own longer gap).</summary>
    public static readonly TimeSpan ShownTellGap = TimeSpan.FromSeconds(10);

    private Func<Task> _shownPipe = () => AgentPipeClient.WindowShownAsync(TimeSpan.FromSeconds(2));
    private DateTimeOffset _shownToldAt = DateTimeOffset.MinValue;

    /// <summary>The window became visible. True when the service is told (tests).</summary>
    public bool OnWindowShown(DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        if (Stage != Stage.App || at - _shownToldAt < ShownTellGap)
        {
            return false;
        }
        _shownToldAt = at;
        _ = TellShownAsync();
        return true;
    }

    private async Task TellShownAsync()
    {
        try
        {
            await _shownPipe();
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            // the service isn't there: the live channel keeps its own timer
        }
    }

    /// <summary>Tests: the "shown" request without a service.</summary>
    internal void UseShownPipe(Func<Task> pipe) => _shownPipe = pipe;
}
