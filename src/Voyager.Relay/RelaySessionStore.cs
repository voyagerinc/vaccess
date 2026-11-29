using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;

namespace Voyager.Relay;

public sealed class RelayOptions
{
    public string RelayName { get; set; } = "relay-primary-1";
    public string PublicUdpEndpoint { get; set; } = "127.0.0.1:51821";
    public string PublicWebSocketEndpoint { get; set; } = "ws://127.0.0.1:51822/relay";
    public int UdpListenPort { get; set; } = 51821;
    public string ControlApiUrl { get; set; } = "http://localhost:5100";
    public string RelaySharedSecret { get; set; } = "Voyager-Relay-HMAC-Secret-Change-In-Prod-2026!";
    public int MaxBytesPerSecondPerSession { get; set; } = 10_485_760;
}

public sealed class UdpPeerSlot
{
    public required Guid DeviceId { get; init; }
    public required IPEndPoint EndPoint { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record QueuedRelayFrame(byte[] Data, WebSocketMessageType MessageType, bool EndOfMessage);

public sealed class WsRelayRoom
{
    public ConcurrentDictionary<Guid, WebSocket> Peers { get; } = new();
    public ConcurrentDictionary<Guid, ConcurrentQueue<QueuedRelayFrame>> PendingBySender { get; } = new();
}

public sealed class RelaySessionStore
{
    private long _bytesRelayed;
    public ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, UdpPeerSlot>> UdpRooms { get; } = new();
    public ConcurrentDictionary<Guid, WsRelayRoom> WsRooms { get; } = new();

    public long TotalBytesRelayed => Interlocked.Read(ref _bytesRelayed);
    public int ActiveSessionCount => UdpRooms.Count + WsRooms.Count;

    public void RecordBytes(int count) => Interlocked.Add(ref _bytesRelayed, count);
}
