using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;
using Voyager.Shared.Crypto;

namespace Voyager.Relay;

/// <summary>
/// WebSocket relay endpoint (/relay) for environments where UDP is blocked by restrictive NAT/firewalls.
/// Forwards opaque encrypted frames between authorized peers in the same session room and buffers
/// initial handshake frames briefly until the second peer joins.
/// </summary>
public static class WebSocketRelayHandler
{
    private const int MaxQueuedFramesPerSender = 64;

    public static async Task HandleAsync(
        HttpContext context,
        RelaySessionStore store,
        IOptions<RelayOptions> options,
        ILogger logger)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket upgrade required.");
            return;
        }

        var token = context.Request.Query["token"].ToString();
        var deviceIdRaw = context.Request.Query["deviceId"].ToString();

        if (!Guid.TryParse(deviceIdRaw, out var deviceId) ||
            !RelayTokenHelper.TryVerifyToken(token, options.Value.RelaySharedSecret, out var payload) ||
            payload is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Invalid or expired relay authorization token.");
            return;
        }

        if (deviceId != payload.SourceDeviceId && deviceId != payload.TargetDeviceId)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Device is not authorized for this relay session.");
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        var room = store.WsRooms.GetOrAdd(payload.SessionId, _ => new WsRelayRoom());
        room.Peers[deviceId] = ws;
        logger.LogInformation("WebSocket peer {DeviceId} joined relay session {SessionId}.", deviceId, payload.SessionId);

        // Flush any frames buffered by the other peer while waiting for us to join
        foreach (var kv in room.PendingBySender)
        {
            if (kv.Key == deviceId) continue;
            while (kv.Value.TryDequeue(out var frame) && ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(frame.Data, frame.MessageType, frame.EndOfMessage, context.RequestAborted);
            }
        }

        var buffer = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.Count <= 0) continue;

                store.RecordBytes(result.Count);
                var delivered = false;

                foreach (var kv in room.Peers)
                {
                    if (kv.Key == deviceId) continue;
                    var peerWs = kv.Value;
                    if (peerWs.State == WebSocketState.Open)
                    {
                        await peerWs.SendAsync(
                            new ArraySegment<byte>(buffer, 0, result.Count),
                            result.MessageType,
                            result.EndOfMessage,
                            context.RequestAborted);
                        delivered = true;
                    }
                }

                if (!delivered)
                {
                    var q = room.PendingBySender.GetOrAdd(deviceId, _ => new ConcurrentQueue<QueuedRelayFrame>());
                    if (q.Count < MaxQueuedFramesPerSender)
                    {
                        var copy = buffer.AsSpan(0, result.Count).ToArray();
                        q.Enqueue(new QueuedRelayFrame(copy, result.MessageType, result.EndOfMessage));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            room.Peers.TryRemove(deviceId, out _);
            room.PendingBySender.TryRemove(deviceId, out _);
            if (room.Peers.IsEmpty) store.WsRooms.TryRemove(payload.SessionId, out _);
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None); }
                catch { }
            }
        }
    }
}
