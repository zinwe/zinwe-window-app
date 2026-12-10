using System.Net.WebSockets;
using System.Text;

namespace Zinwe.Agent.Core.Live;

/// <summary>A text WebSocket, small enough to fake in tests.</summary>
public interface ILiveSocket : IDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken ct);

    Task SendAsync(string text, CancellationToken ct);

    /// <summary>The next whole text frame; null once the server closed the socket.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);

    /// <summary>The close code, once closed (null when the socket just broke).</summary>
    int? CloseCode { get; }

    void Abort();
}

/// <summary><see cref="ClientWebSocket"/> behind <see cref="ILiveSocket"/>. Frames over 1 MB break the socket (<see cref="LiveFrameTooBigException"/>).</summary>
public sealed class ClientLiveSocket : ILiveSocket
{
    public const int MaxFrameBytes = 1024 * 1024;

    private readonly ClientWebSocket _socket = new();

    public ClientLiveSocket()
    {
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _socket.Options.SetRequestHeader("User-Agent", $"ZinweAgent/{AgentInfo.Version}");
    }

    public int? CloseCode => _socket.CloseStatus is { } code ? (int)code : null;

    public Task ConnectAsync(Uri uri, CancellationToken ct) => _socket.ConnectAsync(uri, ct);

    public Task SendAsync(string text, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var whole = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            whole.Write(buffer, 0, result.Count);
            if (whole.Length > MaxFrameBytes)
            {
                _socket.Abort();
                throw new LiveFrameTooBigException("A live frame was too big.");
            }
            if (result.EndOfMessage)
            {
                return result.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(whole.GetBuffer(), 0, (int)whole.Length) : "";
            }
        }
    }

    public void Abort() => _socket.Abort();

    public void Dispose() => _socket.Dispose();
}
