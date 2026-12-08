using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using Voyager.Shared.Crypto;

namespace Voyager.Relay;

/// <summary>
/// Forwards opaque encrypted WireGuard/tunnel UDP datagrams between authorized peers
/// without ever decrypting payload bytes.
///
/// Protocol: a peer joins a room with <c>VREG|session|device|token</c> (the token must be signed for that
/// session and name the device) and repeats it as a keepalive. Data is <c>VFWD|session(N)|device(N)|payload</c>
/// and is accepted only from the address that registered, so nobody can inject packets or redirect a
/// peer's traffic by knowing the ids. Rooms whose peers stop registering are removed.
/// </summary>
public sealed class UdpRelayService(
    RelaySessionStore store,
    IOptions<RelayOptions> options,
    ILogger<UdpRelayService> logger) : BackgroundService
{
    private readonly RelayOptions _options = options.Value;
    private static readonly byte[] RegPrefix = Encoding.ASCII.GetBytes("VREG|");
    private static readonly byte[] FwdPrefix = Encoding.ASCII.GetBytes("VFWD|");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var udp = new UdpClient(_options.UdpListenPort);
        logger.LogInformation("Voyager UDP Relay listening on port {Port}.", _options.UdpListenPort);
        var nextCleanup = DateTimeOffset.UtcNow.AddMinutes(1);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= nextCleanup)
                {
                    RemoveStalePeers(DateTimeOffset.UtcNow.Subtract(StalePeerAfter));
                    nextCleanup = DateTimeOffset.UtcNow.AddMinutes(1);
                }

                var received = await udp.ReceiveAsync(stoppingToken);
                var data = received.Buffer;
                if (data.Length < 6) continue;

                if (data.AsSpan(0, 5).SequenceEqual(RegPrefix))
                {
                    await HandleRegisterAsync(udp, received.RemoteEndPoint, data, stoppingToken);
                }
                else if (data.AsSpan(0, 5).SequenceEqual(FwdPrefix))
                {
                    await HandleForwardAsync(udp, received.RemoteEndPoint, data, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error in UDP relay packet loop.");
            }
        }
    }

    private async Task HandleRegisterAsync(UdpClient udp, IPEndPoint remote, byte[] data, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(data);
        var parts = text.Split('|', 4);
        if (parts.Length < 4 || !Guid.TryParse(parts[1], out var sessionId) || !Guid.TryParse(parts[2], out var deviceId))
            return;

        var token = parts[3].Trim();
        if (!RelayTokenHelper.TryVerifyToken(token, _options.RelaySharedSecret, out var payload) || payload is null)
        {
            var err = Encoding.UTF8.GetBytes("VERR|UNAUTHORIZED");
            await udp.SendAsync(err, remote, ct);
            return;
        }

        if (payload.SessionId != sessionId)
        {
            var err = Encoding.UTF8.GetBytes("VERR|SESSION_MISMATCH");
            await udp.SendAsync(err, remote, ct);
            return;
        }

        if (deviceId != payload.SourceDeviceId && deviceId != payload.TargetDeviceId)
        {
            var err = Encoding.UTF8.GetBytes("VERR|DEVICE_MISMATCH");
            await udp.SendAsync(err, remote, ct);
            return;
        }

        var room = store.UdpRooms.GetOrAdd(sessionId, _ => new ConcurrentDictionary<Guid, UdpPeerSlot>());
        room.AddOrUpdate(
            deviceId,
            _ => new UdpPeerSlot { DeviceId = deviceId, EndPoint = remote, LastSeenUtc = DateTimeOffset.UtcNow },
            (_, existing) => { existing.EndPoint = remote; existing.LastSeenUtc = DateTimeOffset.UtcNow; return existing; });

        var ok = Encoding.UTF8.GetBytes($"VOK|{sessionId:N}");
        await udp.SendAsync(ok, remote, ct);
    }

    private async Task HandleForwardAsync(UdpClient udp, IPEndPoint remote, byte[] data, CancellationToken ct)
    {
        // Format: VFWD|<32-hex-sessionId>|<32-hex-senderDeviceId>|<opaque-payload>
        // Minimum header: 5 + 32 + 1 + 32 + 1 = 71 bytes
        if (data.Length < 72) return;

        var header = Encoding.ASCII.GetString(data, 0, 71);
        var parts = header.Split('|');
        if (parts.Length < 3 ||
            !Guid.TryParseExact(parts[1], "N", out var sessionId) ||
            !Guid.TryParseExact(parts[2], "N", out var senderDeviceId))
        {
            return;
        }

        if (!store.UdpRooms.TryGetValue(sessionId, out var room)) return;
        if (!room.TryGetValue(senderDeviceId, out var senderSlot)) return;

        // Only the registered (token-authenticated) address may send for this device. A peer whose NAT
        // mapping changed simply registers again from its new address.
        if (!senderSlot.EndPoint.Equals(remote)) return;
        senderSlot.LastSeenUtc = DateTimeOffset.UtcNow;

        var payloadBytes = data.AsMemory(71);
        store.RecordBytes(payloadBytes.Length);

        foreach (var kv in room)
        {
            if (kv.Key == senderDeviceId) continue;
            await udp.SendAsync(payloadBytes, kv.Value.EndPoint, ct);
        }
    }

    /// <summary>Peers send VREG at least every 25 s; a peer silent for this long has gone.</summary>
    internal static readonly TimeSpan StalePeerAfter = TimeSpan.FromMinutes(3);

    internal void RemoveStalePeers(DateTimeOffset olderThan)
    {
        foreach (var (sessionId, room) in store.UdpRooms)
        {
            foreach (var (deviceId, slot) in room)
            {
                if (slot.LastSeenUtc < olderThan) room.TryRemove(deviceId, out _);
            }
            if (room.IsEmpty) store.UdpRooms.TryRemove(sessionId, out _);
        }
    }
}
