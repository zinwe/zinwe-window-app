using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Ipc;
using Zinwe.Agent.Tray.Widget;

namespace Zinwe.Agent.Tray;

/// <summary>
/// v1.7 (CHAT-03) · smart bubbles: the link preview cards the bubbles show (asked of the service, never of the network,
/// only while this PC is connected), and how many earlier windows of a long task thread are drawn (L31).
/// </summary>
public sealed partial class TrayModel
{
    private LinkPreviewStore? _previews;
    private Func<string, Task<LinkPreviewReply?>> _previewPipe = url => AgentPipeClient.GetLinkPreviewAsync(url, TimeSpan.FromSeconds(6));
    private readonly Dictionary<string, int> _earlier = new(StringComparer.Ordinal);

    /// <summary>The preview cards known in this run of the tray.</summary>
    internal LinkPreviewStore Previews
    {
        get
        {
            if (_previews is null)
            {
                _previews = new LinkPreviewStore(url => _previewPipe(url));
                // Never inside a render that asked for a card: the views draw again on their own turn.
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                _previews.Changed += () => dispatcher.BeginInvoke(Raise);
            }
            return _previews;
        }
    }

    /// <summary>Tests: the service's "preview" answers without a service (set before the first bubble asks).</summary>
    internal void UsePreviewPipe(Func<string, Task<LinkPreviewReply?>> pipe)
    {
        _previewPipe = pipe;
        _previewPipeSet = true;
        _previews = null;
    }

    private bool _previewPipeSet;

    /// <summary>A preview (tests, the board screens) never asks the real service: no cards unless a test gives some.</summary>
    private void NoPreviewPipe()
    {
        if (!_previewPipeSet)
        {
            _previewPipe = _ => Task.FromResult<LinkPreviewReply?>(new LinkPreviewReply(false));
            _previews = null;
        }
    }

    /// <summary>
    /// The preview card for a link in a bubble, when the service has one; asks for it (once) when not known yet. None while
    /// the PC isn't connected: the bubble keeps the plain link with its inline Copy.
    /// </summary>
    public LinkPreview? PreviewFor(string url) => Status is { State: AgentState.Connected } ? Previews.Lookup(url) : null;

    /// <summary>Goes up when a card comes in (the thread views compare it before drawing again).</summary>
    public int PreviewsVersion => _previews?.Version ?? 0;

    /// <summary>How many times "Show earlier messages" was pressed in the thread <paramref name="key"/> (a task's chat).</summary>
    public int EarlierPages(string key) => _earlier.TryGetValue(key, out var n) ? n : 0;

    /// <summary>"Show earlier messages" in a task's chat: one more window of older lines.</summary>
    public void ShowEarlier(string key)
    {
        _earlier[key] = EarlierPages(key) + 1;
        Raise();
    }
}
