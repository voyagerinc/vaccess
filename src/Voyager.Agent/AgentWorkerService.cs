using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Voyager.Shared.Models;

namespace Voyager.Agent;

public sealed class AgentWorkerService(
    AgentStateStore stateStore,
    WireGuardTunnelManager tunnelManager,
    VpnManager vpn,
    AgentUpdater updater,
    HttpClient httpClient,
    ILogger<AgentWorkerService> logger) : BackgroundService
{
    private readonly ConcurrentQueue<string> _recentLogs = new();
    private DeviceStatus _currentStatus = DeviceStatus.Pending;
    private DateTimeOffset? _lastHeartbeatUtc;
    private string? _lastError;
    private int _consecutiveFailures;

    /// <summary>Set at build time from VoyagerClientVersion (Directory.Build.props).</summary>
    public static readonly string AgentVersion = Voyager.Shared.VoyagerVersion.Current;

    public AgentStatusSnapshot GetSnapshot()
    {
        var st = stateStore.State;
        return new AgentStatusSnapshot(
            true,
            st.DeviceId,
            st.OrganizationId,
            Environment.MachineName,
            AgentVersion,
            _currentStatus,
            st.PrivateOverlayIp,
            st.PublicKeyBase64,
            null,
            DetectLocalNatLabel(),
            tunnelManager.IsWireGuardInstalled,
            tunnelManager.TransportMode,
            tunnelManager.GetActiveTunnels().FirstOrDefault()?.ConnectionType ?? ConnectionType.None,
            _lastHeartbeatUtc,
            _lastError,
            tunnelManager.GetActiveTunnels(),
            _recentLogs.ToList());
    }

    public async Task<(bool Ok, string Message)> EnrollAsync(AgentEnrollCommand cmd, CancellationToken ct)
    {
        try
        {
            var req = new DeviceEnrollRequest(
                Environment.MachineName,
                string.IsNullOrWhiteSpace(cmd.DisplayName) ? Environment.MachineName : cmd.DisplayName.Trim(),
                RuntimeInformation.OSDescription,
                AgentVersion,
                stateStore.State.HardwareFingerprint,
                stateStore.State.PublicKeyBase64,
                cmd.EnrollmentToken,
                null,
                cmd.Tags);

            var url = $"{cmd.ControlApiUrl.TrimEnd('/')}/api/devices/enroll";
            using var resp = await httpClient.PostAsJsonAsync(url, req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                AddLog($"Enrollment failed ({(int)resp.StatusCode}): {body}");
                return (false, $"Enrollment failed: {body}");
            }

            var enroll = await resp.Content.ReadFromJsonAsync<DeviceEnrollResponse>(ct);
            if (enroll is null) return (false, "Empty enrollment response.");

            stateStore.UpdateEnrollment(
                enroll.DeviceId,
                enroll.OrganizationId,
                enroll.DeviceSecret,
                enroll.PrivateOverlayIp,
                cmd.ControlApiUrl);

            _currentStatus = enroll.Status;
            _lastError = null;
            AddLog($"Enrolled '{Environment.MachineName}' in '{enroll.OrganizationName}' as {enroll.Status} ({enroll.PrivateOverlayIp}).");
            return (true, $"Enrolled as {enroll.Status} with overlay IP {enroll.PrivateOverlayIp}.");
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AddLog($"Enrollment error: {ex.Message}");
            return (false, ex.Message);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AddLog($"Voyager Windows Agent v{AgentVersion} started on {Environment.MachineName}.");
        vpn.Log = AddLog;
        try { await vpn.CleanUpStaleClientTunnelAsync(stoppingToken); }
        catch (Exception ex) { logger.LogDebug(ex, "VPN start-up cleanup failed."); }

        while (!stoppingToken.IsCancellationRequested)
        {
            var state = stateStore.State;
            if (state.DeviceId is Guid deviceId && !string.IsNullOrWhiteSpace(state.EncryptedDeviceSecret))
            {
                try
                {
                    await SendHeartbeatAsync(deviceId, state.ControlApiUrl, stoppingToken);
                    _consecutiveFailures = 0;
                    _lastError = null;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _consecutiveFailures++;
                    _lastError = $"Control plane unreachable: {ex.Message}";
                    AddLog(_lastError);
                    logger.LogDebug(ex, "Heartbeat failed (attempt {Attempt}); active tunnels remain undisturbed.", _consecutiveFailures);
                }
            }

            // Fast 5s heartbeat so incoming remote RDP relay requests connect promptly; backoff up to 120s on outage
            int delaySeconds = _consecutiveFailures == 0
                ? 5
                : Math.Min(120, 15 * (1 << Math.Min(_consecutiveFailures, 3)));

            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
        }
    }

    /// <summary>Port Windows Remote Desktop listens on (changed per server by admins or the RDP Server Manager).</summary>
    private static int? ReadRdpPort()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            return key?.GetValue("PortNumber") is int port && port is >= 1 and <= 65535 ? port : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task SendHeartbeatAsync(Guid deviceId, string controlApiUrl, CancellationToken ct)
    {
        var localIp = GetPrimaryLanIp();
        var req = new DeviceHeartbeatRequest(
            deviceId,
            stateStore.GetDeviceSecret(),
            AgentVersion,
            RuntimeInformation.OSDescription,
            null,
            localIp is not null ? $"{localIp}:51820" : null,
            DetectLocalNatLabel(),
            tunnelManager.GetActiveTunnels().FirstOrDefault()?.ConnectionType ?? ConnectionType.None,
            tunnelManager.GetActiveTunnels().FirstOrDefault()?.LatencyMs,
            ReadRdpPort());

        var url = $"{controlApiUrl.TrimEnd('/')}/api/devices/heartbeat";
        using var resp = await httpClient.PostAsJsonAsync(url, req, ct);
        resp.EnsureSuccessStatusCode();

        var hb = await resp.Content.ReadFromJsonAsync<DeviceHeartbeatResponse>(ct);
        if (hb is null) return;

        _lastHeartbeatUtc = DateTimeOffset.UtcNow;
        _currentStatus = hb.Status;
        stateStore.UpdateOverlayIp(hb.PrivateOverlayIp);

        if (hb.Revoked)
        {
            _currentStatus = DeviceStatus.Revoked;
            tunnelManager.TearDownAllTunnels("Device revoked by administrator");
            _ = vpn.SyncGatewayAsync([], hb.VpnClientSubnet, 3389, CancellationToken.None);
            AddLog("CRITICAL: Device has been revoked by administrator. Tunnels closed.");
            return;
        }

        if (hb.Status is DeviceStatus.Online or DeviceStatus.Approved)
        {
            tunnelManager.SyncWireGuardConfig(hb.Peers);

            // Laptops connected to this office PC by VPN. Runs in the background: the first one may install WireGuard.
            var vpnClients = hb.VpnClients ?? [];
            var rdpPort = ReadRdpPort() ?? 3389;
            _ = Task.Run(() => vpn.SyncGatewayAsync(vpnClients, hb.VpnClientSubnet, rdpPort, ct), CancellationToken.None);

            if (hb.PendingTunnels is { Count: > 0 })
            {
                foreach (var pending in hb.PendingTunnels)
                {
                    AddLog($"Incoming RDP relay session {pending.SessionId:N} -> 127.0.0.1:{pending.TargetRdpPort}");
                    await tunnelManager.AcceptHostRelayTunnelAsync(pending, ct);
                }
            }

            if (hb.PendingUpdate is not null &&
                Voyager.Shared.VoyagerVersion.IsNewer(hb.PendingUpdate.Version, AgentVersion))
            {
                AddLog($"License/Control server pushed Agent update v{hb.PendingUpdate.Version}; starting verified download...");
                _ = Task.Run(() => updater.TryApplyUpdateAsync(hb.PendingUpdate, AgentVersion, CancellationToken.None), CancellationToken.None);
            }
        }
    }

    public void AddLog(string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
        _recentLogs.Enqueue(line);
        while (_recentLogs.Count > 100) _recentLogs.TryDequeue(out _);
    }

    private static string? GetPrimaryLanIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string DetectLocalNatLabel() => "Outbound NAT / Firewall Traversal";
}
