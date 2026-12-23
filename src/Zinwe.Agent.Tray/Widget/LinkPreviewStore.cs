using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// v1.7 (CHAT-03) · the preview cards the tray knows, asked of the service over the pipe ("preview"), never of the network.
/// <see cref="Lookup"/> answers at once from what is known (null = no card, or not known yet) and queues an ask for an
/// address it hasn't seen; at most <see cref="MaxInFlight"/> asks run at once. A found card or a "no card" is kept for the
/// session; "ask later" (the service couldn't reach the backend) or no service at all is asked again after
/// <see cref="RetryAfter"/>. A service without previews ("not supported") stops all asking: plain links only.
/// <see cref="Changed"/> fires (on the thread that created the store) when the asks in hand are done and at least one
/// card came in, so a thread full of links is drawn again once, not once per link.
/// </summary>
public sealed class LinkPreviewStore
{
    public const int MaxInFlight = 2;
    /// <summary>
    /// Answers kept (a card is a title and a site: a few hundred bytes). More than a fully opened long thread holds: with
    /// fewer, drawing such a thread dropped cards that its next drawing asked for again, and so on without end.
    /// </summary>
    public const int MaxKept = 2000;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);

    private readonly Func<string, Task<LinkPreviewReply?>> _ask;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SynchronizationContext? _context;
    private readonly Dictionary<string, LinkPreview?> _known = new(StringComparer.Ordinal);
    private readonly Queue<string> _keptOrder = new();
    private readonly Dictionary<string, DateTimeOffset> _later = new(StringComparer.Ordinal);
    private readonly Queue<string> _queue = new();
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _inFlight;
    private bool _found;

    public LinkPreviewStore(Func<string, Task<LinkPreviewReply?>> ask, Func<DateTimeOffset>? clock = null)
    {
        _ask = ask;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _context = SynchronizationContext.Current;
    }

    /// <summary>Goes up each time a card came in (the views put it in what they compare before drawing again).</summary>
    public int Version { get; private set; }

    /// <summary>The service said it has no previews: nothing is asked any more.</summary>
    public bool Unsupported { get; private set; }

    /// <summary>Asks the service has been sent (tests).</summary>
    public int Asked { get; private set; }

    /// <summary>Asks sent and not answered yet (tests: an answer is fully taken in once this is back to 0).</summary>
    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight;
            }
        }
    }

    /// <summary>Cards came in and the asks in hand are done.</summary>
    public event Action? Changed;

    /// <summary>The card for <paramref name="url"/> if one is known now; never asks (the views' "draw again?" check).</summary>
    public LinkPreview? Peek(string url)
    {
        lock (_gate)
        {
            return _known.TryGetValue(url, out var card) ? card : null;
        }
    }

    /// <summary>The card for <paramref name="url"/> if known; else null, and the address is asked for (once).</summary>
    public LinkPreview? Lookup(string url)
    {
        if (!LinkPreviews.IsPreviewable(url))
        {
            return null;
        }
        lock (_gate)
        {
            if (_known.TryGetValue(url, out var card))
            {
                return card;
            }
            if (Unsupported || _waiting.Contains(url) || (_later.TryGetValue(url, out var at) && _clock() - at < RetryAfter))
            {
                return null;
            }
            _later.Remove(url);
            _waiting.Add(url);
            _queue.Enqueue(url);
        }
        Pump();
        return null;
    }

    private void Pump()
    {
        while (true)
        {
            string url;
            lock (_gate)
            {
                if (_inFlight >= MaxInFlight || !_queue.TryDequeue(out url!))
                {
                    return;
                }
                _inFlight++;
                Asked++;
            }
            _ = RunAsync(url);
        }
    }

    private async Task RunAsync(string url)
    {
        LinkPreviewReply? reply;
        try
        {
            reply = await _ask(url).ConfigureAwait(false);
        }
        catch (Exception)
        {
            reply = null; // the pipe failed: like no service, asked again later
        }
        bool raise;
        lock (_gate)
        {
            _inFlight--;
            _waiting.Remove(url);
            if (reply is { Supported: false })
            {
                Unsupported = true;
                _queue.Clear();
                _waiting.Clear();
            }
            else if (reply is null || reply.Later)
            {
                _later[url] = _clock();
            }
            else
            {
                Keep(url, reply.Preview);
                if (reply.Preview is not null)
                {
                    _found = true;
                    Version++;
                }
            }
            raise = _found && _inFlight == 0 && _queue.Count == 0;
            if (raise)
            {
                _found = false;
            }
        }
        if (raise)
        {
            if (_context is { } context)
            {
                context.Post(_ => Changed?.Invoke(), null);
            }
            else
            {
                Changed?.Invoke();
            }
        }
        Pump();
    }

    private void Keep(string url, LinkPreview? card)
    {
        while (_known.Count >= MaxKept && _keptOrder.TryDequeue(out var oldest))
        {
            _known.Remove(oldest);
        }
        _known[url] = card;
        _keptOrder.Enqueue(url);
    }
}
