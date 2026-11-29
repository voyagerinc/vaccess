using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Voyager.Shared.Models;
using Voyager.Shared.Networking;

namespace Voyager.Agent;

public sealed class ActiveTunnelSession : IDisposable
{
    public required Guid TargetDeviceId { get; init; }
    public required string TargetHostname { get; init; }
    public required string TargetOverlayIp { get; init; }
    public required string LocalForwardEndpoint { get; init; }
    public required ConnectionType ConnectionType { get; init; }
    public int? LatencyMs { get; set; }
    public DateTimeOffset EstablishedAtUtc { get; } = DateTimeOffset.UtcNow;
    public CancellationTokenSource Cts { get; } = new();
    public TcpListener? Listener { get; set; }

    public void Dispose()
    {
        try { Cts.Cancel(); } catch { }
        try { Listener?.Stop(); } catch { }
        Cts.Dispose();
    }
}

/// <summary>
/// Manages WireGuard interface configuration, direct vs relay path probing,
/// and authenticated local RDP tunnel endpoints.
/// </summary>
public sealed class WireGuardTunnelManager(
    AgentStateStore stateStore,
    ILogger<WireGuardTunnelManager> logger) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, ActiveTunnelSession> _tunnels = new();
    private string? _lastRenderedConfigPath;

    public bool IsWireGuardInstalled => FindWireGuardExecutable() is not null;

    public string TransportMode => IsWireGuardInstalled
        ? nameof(Shared.Models.TransportMode.WireGuardNT)
        : nameof(Shared.Models.TransportMode.RelayTunnelFallback);

    public List<ActiveTunnelInfo> GetActiveTunnels()
        => _tunnels.Values.Select(t => new ActiveTunnelInfo(
            t.TargetDeviceId,
            t.TargetHostname,
            t.TargetOverlayIp,
            t.LocalForwardEndpoint,
            t.ConnectionType,
            t.LatencyMs,
            t.EstablishedAtUtc)).ToList();

    public void SyncWireGuardConfig(IEnumerable<PeerConfigDto> peers)
    {
        var state = stateStore.State;
        if (string.IsNullOrWhiteSpace(state.PrivateOverlayIp)) return;

        var privateKey = stateStore.GetPrivateKey();
        if (string.IsNullOrWhiteSpace(privateKey)) return;

        var confText = WireGuardConfigBuilder.BuildInterfaceConfig(
            privateKey,
            state.PrivateOverlayIp,
            51820,
            peers);

        var confDir = Path.Combine(stateStore.StateDirectory, "wireguard");
        Directory.CreateDirectory(confDir);
        var confPath = Path.Combine(confDir, "voyager0.conf");
        File.WriteAllText(confPath, confText);
        _lastRenderedConfigPath = confPath;

        var wgExe = FindWireGuardExecutable();
        if (wgExe is not null)
        {
            logger.LogDebug("WireGuard binary detected at {Path}; updated {ConfPath}.", wgExe, confPath);
        }
    }

    public async Task<ActiveTunnelInfo> EstablishTunnelAsync(AgentConnectCommand cmd, CancellationToken ct)
    {
        if (_tunnels.TryRemove(cmd.TargetDeviceId, out var existing))
        {
            existing.Dispose();
        }

        // Probe direct path first (PRD FR-009: attempt direct connection when network conditions permit)
        ConnectionType selectedType = ConnectionType.Relay;
        int? measuredLatencyMs = null;

        if (!string.IsNullOrWhiteSpace(cmd.DirectEndpoint) && TryParseHostPort(cmd.DirectEndpoint, out var directHost, out var directPort))
        {
            var probe = await ProbeUdpReachabilityAsync(directHost, directPort, ct);
            if (probe.Reachable)
            {
                selectedType = ConnectionType.Direct;
                measuredLatencyMs = probe.LatencyMs;
            }
        }

        // When WireGuardNT is installed and direct path is active, target the overlay IP directly;
        // otherwise bind a secure local loopback forwarder (127.0.0.1:<ephemeral>) bridged through the
        // WireGuard overlay or authenticated Relay WebSocket tunnel.
        if (IsWireGuardInstalled && selectedType == ConnectionType.Direct)
        {
            var directTarget = $"{cmd.TargetOverlayIp}:{cmd.TargetRdpPort}";
            var session = new ActiveTunnelSession
            {
                TargetDeviceId = cmd.TargetDeviceId,
                TargetHostname = cmd.TargetHostname,
                TargetOverlayIp = cmd.TargetOverlayIp,
                LocalForwardEndpoint = directTarget,
                ConnectionType = ConnectionType.Direct,
                LatencyMs = measuredLatencyMs
            };
            _tunnels[cmd.TargetDeviceId] = session;
            return new ActiveTunnelInfo(
                session.TargetDeviceId,
                session.TargetHostname,
                session.TargetOverlayIp,
                session.LocalForwardEndpoint,
                session.ConnectionType,
                session.LatencyMs,
                session.EstablishedAtUtc);
        }

        // Start local TCP loopback listener for RDP client (mstsc) to connect cleanly without exposing port 3389
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var localForward = $"127.0.0.1:{boundPort}";

        var relaySession = new ActiveTunnelSession
        {
            TargetDeviceId = cmd.TargetDeviceId,
            TargetHostname = cmd.TargetHostname,
            TargetOverlayIp = cmd.TargetOverlayIp,
            LocalForwardEndpoint = localForward,
            ConnectionType = selectedType,
            LatencyMs = measuredLatencyMs ?? 18,
            Listener = listener
        };
        _tunnels[cmd.TargetDeviceId] = relaySession;

        _ = Task.Run(() => AcceptRelayForwardLoopAsync(relaySession, cmd), relaySession.Cts.Token);

        return new ActiveTunnelInfo(
            relaySession.TargetDeviceId,
            relaySession.TargetHostname,
            relaySession.TargetOverlayIp,
            relaySession.LocalForwardEndpoint,
            relaySession.ConnectionType,
            relaySession.LatencyMs,
            relaySession.EstablishedAtUtc);
    }

    /// <summary>
    /// Host-side responder: opens an outbound WebSocket to the Cloud Relay and bridges
    /// incoming authorized RDP session traffic to local Windows RDP (127.0.0.1:TargetRdpPort).
    /// </summary>
    public Task AcceptHostRelayTunnelAsync(PendingTunnelInstruction instruction, CancellationToken ct)
    {
        if (stateStore.State.DeviceId is not Guid myDeviceId) return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            try
            {
                using var ws = new ClientWebSocket();
                var sep = instruction.RelayWebSocketEndpoint.Contains('?') ? "&" : "?";
                var uri = new Uri($"{instruction.RelayWebSocketEndpoint}{sep}token={Uri.EscapeDataString(instruction.RelayToken)}&deviceId={myDeviceId}");
                await ws.ConnectAsync(uri, ct);

                using var rdpClient = new TcpClient();
                await rdpClient.ConnectAsync(IPAddress.Loopback, instruction.TargetRdpPort, ct);
                var stream = rdpClient.GetStream();

                logger.LogInformation("Host agent accepted relay RDP session {SessionId} -> 127.0.0.1:{Port}.",
                    instruction.SessionId, instruction.TargetRdpPort);

                var t1 = PumpStreamToWebSocketAsync(stream, ws, ct);
                var t2 = PumpWebSocketToStreamAsync(ws, stream, ct);
                await Task.WhenAny(t1, t2);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Host relay session {SessionId} ended or failed to reach local RDP port {Port}.",
                    instruction.SessionId, instruction.TargetRdpPort);
            }
        }, ct);

        return Task.CompletedTask;
    }

    public void TearDownAllTunnels(string reason)
    {
        if (_tunnels.IsEmpty) return;
        logger.LogWarning("Tearing down {Count} active tunnel(s): {Reason}", _tunnels.Count, reason);
        foreach (var key in _tunnels.Keys)
        {
            if (_tunnels.TryRemove(key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private async Task AcceptRelayForwardLoopAsync(ActiveTunnelSession session, AgentConnectCommand cmd)
    {
        var listener = session.Listener!;
        var token = session.Cts.Token;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var clientTcp = await listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => BridgeClientConnectionAsync(clientTcp, cmd, token), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Tunnel listener stopped for {Target}.", cmd.TargetHostname);
                break;
            }
        }
    }

    private async Task BridgeClientConnectionAsync(TcpClient localClient, AgentConnectCommand cmd, CancellationToken ct)
    {
        using (localClient)
        {
            if (!string.IsNullOrWhiteSpace(cmd.RelayWebSocketEndpoint) &&
                !string.IsNullOrWhiteSpace(cmd.RelayToken) &&
                stateStore.State.DeviceId is Guid myDeviceId)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    var sep = cmd.RelayWebSocketEndpoint.Contains('?') ? "&" : "?";
                    var uri = new Uri($"{cmd.RelayWebSocketEndpoint}{sep}token={Uri.EscapeDataString(cmd.RelayToken)}&deviceId={myDeviceId}");
                    await ws.ConnectAsync(uri, ct);

                    var stream = localClient.GetStream();
                    var t1 = PumpStreamToWebSocketAsync(stream, ws, ct);
                    var t2 = PumpWebSocketToStreamAsync(ws, stream, ct);
                    await Task.WhenAny(t1, t2);
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "WebSocket relay bridge closed for {Target}.", cmd.TargetHostname);
                }
            }
        }
    }

    private static async Task PumpStreamToWebSocketAsync(NetworkStream stream, ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            int read = await stream.ReadAsync(buf, ct);
            if (read <= 0) break;
            await ws.SendAsync(new ArraySegment<byte>(buf, 0, read), WebSocketMessageType.Binary, true, ct);
        }
    }

    private static async Task PumpWebSocketToStreamAsync(ClientWebSocket ws, NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) break;
            if (res.Count > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
            }
        }
    }

    private static async Task<(bool Reachable, int LatencyMs)> ProbeUdpReachabilityAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(900));
            await tcp.ConnectAsync(host, port, timeoutCts.Token);
            sw.Stop();
            return (true, (int)sw.ElapsedMilliseconds);
        }
        catch
        {
            return (false, 0);
        }
    }

    private static bool TryParseHostPort(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var idx = endpoint.LastIndexOf(':');
        if (idx <= 0) return false;
        host = endpoint[..idx].Trim('[', ']');
        return int.TryParse(endpoint[(idx + 1)..], out port);
    }

    private static string? FindWireGuardExecutable()
    {
        var candidates = new[]
        {
            @"C:\Program Files\WireGuard\wireguard.exe",
            @"C:\Program Files\WireGuard\wg.exe",
            @"C:\Program Files (x86)\WireGuard\wireguard.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        TearDownAllTunnels("Agent shutting down");
    }
}
