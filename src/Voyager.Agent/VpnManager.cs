using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Voyager.Shared.Models;
using Voyager.Shared.Networking;

namespace Voyager.Agent;

/// <summary>
/// Real WireGuard VPN between a user's laptop and an office device, carried through the Voyager UDP relay.
///
/// Office side (gateway): the heartbeat lists the laptops allowed in. The agent keeps one relay shim per laptop,
/// a WireGuard tunnel "voyager-gw" with one peer per laptop, and a firewall rule letting the laptop range reach
/// Remote Desktop, shared folders (SMB) and ping.
///
/// Laptop side (client): the Desktop app gets a session from the control plane and hands it to the agent, which
/// brings up the tunnel "voyager-vpn" with the office device as its only peer and the relay shim as its endpoint.
///
/// WireGuard for Windows is installed on first use from the official MSI, pinned by SHA-256.
/// </summary>
public sealed class VpnManager(AgentStateStore stateStore, HttpClient httpClient, ILogger<VpnManager> logger) : IAsyncDisposable
{
    private const string WireGuardMsiUrl = "https://download.wireguard.com/windows-client/wireguard-amd64-1.1.1.msi";
    private const string WireGuardMsiSha256 = "7bfed60ad61b785c914b38b61555a975488e1d3ec472dbfb2fcdf498fca75242";
    private const string WireGuardDir = @"C:\Program Files\WireGuard";
    private const string FirewallGroup = "Voyager VPN";

    private readonly SemaphoreSlim _installGate = new(1, 1);
    private readonly SemaphoreSlim _gatewayGate = new(1, 1);
    private readonly SemaphoreSlim _clientGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, RelayUdpShim> _gatewayShims = new();
    private string? _appliedGatewayConfig;
    private string? _appliedFirewall;
    private bool _gatewayTunnelUp;

    private RelayUdpShim? _clientShim;
    private VpnSessionResponse? _clientSession;
    private string? _clientError;
    private string _clientState = "Disconnected";

    public Action<string>? Log { get; set; }

    private static string WireGuardExe => Path.Combine(WireGuardDir, "wireguard.exe");
    private static string WgExe => Path.Combine(WireGuardDir, "wg.exe");
    public static bool IsWireGuardInstalled => File.Exists(WireGuardExe) && File.Exists(WgExe);

    private string ConfigDirectory
    {
        get
        {
            var dir = Path.Combine(stateStore.StateDirectory, "vpn");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                RestrictToAdmins(dir);
            }
            return dir;
        }
    }

    public int GatewayClientCount => _gatewayShims.Count;

    // ------------------------------------------------------------------ office gateway

    /// <summary>Called after every heartbeat with the laptops currently allowed to connect.</summary>
    public async Task SyncGatewayAsync(IReadOnlyList<VpnClientPeerDto> clients, string? clientSubnet, int rdpPort, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Nothing to serve and no tunnel yet: don't install anything on offices nobody uses the VPN for.
        if (clients.Count == 0 && !_gatewayTunnelUp && _gatewayShims.IsEmpty) return;
        if (!await _gatewayGate.WaitAsync(0, ct)) return; // a previous sync (e.g. the WireGuard install) is still running

        try
        {
            var overlay = stateStore.State.PrivateOverlayIp;
            if (string.IsNullOrWhiteSpace(overlay) || string.IsNullOrWhiteSpace(clientSubnet) || stateStore.State.DeviceId is not Guid myId)
                return;

            // Relay shims: one per laptop session; refresh tokens, drop ended sessions.
            var wanted = clients.ToDictionary(c => c.SessionId);
            foreach (var (sessionId, shim) in _gatewayShims)
            {
                if (wanted.ContainsKey(sessionId)) continue;
                if (_gatewayShims.TryRemove(sessionId, out var gone))
                {
                    await gone.DisposeAsync();
                    Write($"VPN laptop disconnected (session {sessionId:N}).");
                }
            }
            foreach (var c in clients)
            {
                if (_gatewayShims.TryGetValue(c.SessionId, out var existing))
                {
                    existing.UpdateToken(c.RelayToken);
                    continue;
                }
                var shim = new RelayUdpShim(c.RelayEndpoint, c.SessionId, myId, c.RelayToken, VpnConfigBuilder.GatewayListenPort, Write);
                try
                {
                    await shim.StartAsync(ct);
                    _gatewayShims[c.SessionId] = shim;
                    Write($"VPN laptop allowed: {c.UserEmail} as {c.ClientAddress}.");
                }
                catch (Exception ex)
                {
                    await shim.DisposeAsync();
                    Write($"VPN relay for {c.ClientAddress} failed: {ex.Message}");
                }
            }

            if (!await EnsureWireGuardInstalledAsync(ct)) return;

            var peers = clients
                .Where(c => _gatewayShims.ContainsKey(c.SessionId))
                .Select(c => new VpnGatewayPeer(c.ClientPublicKey, c.ClientAddress, _gatewayShims[c.SessionId].LocalEndpoint, c.UserEmail))
                .ToList();
            var config = VpnConfigBuilder.BuildGatewayConfig(stateStore.GetPrivateKey(), overlay, clientSubnet, peers);

            await EnsureFirewallAsync(clientSubnet, rdpPort, ct);

            if (config == _appliedGatewayConfig && _gatewayTunnelUp) return;
            var path = Path.Combine(ConfigDirectory, VpnConfigBuilder.GatewayTunnelName + ".conf");
            await File.WriteAllTextAsync(path, config, ct);

            var running = await IsTunnelRunningAsync(VpnConfigBuilder.GatewayTunnelName, ct);
            var addressesChanged = _appliedGatewayConfig is not null && FirstInterfaceLines(_appliedGatewayConfig) != FirstInterfaceLines(config);
            if (running && !addressesChanged)
            {
                var syncPath = Path.Combine(ConfigDirectory, VpnConfigBuilder.GatewayTunnelName + ".sync.conf");
                await File.WriteAllTextAsync(syncPath, VpnConfigBuilder.StripForSync(config), ct);
                var (code, output) = await RunAsync(WgExe, $"syncconf {VpnConfigBuilder.GatewayTunnelName} \"{syncPath}\"", ct);
                if (code != 0) throw new InvalidOperationException("wg syncconf failed: " + output);
            }
            else
            {
                if (running) await RunAsync(WireGuardExe, $"/uninstalltunnelservice {VpnConfigBuilder.GatewayTunnelName}", ct);
                var (code, output) = await RunAsync(WireGuardExe, $"/installtunnelservice \"{path}\"", ct);
                if (code != 0) throw new InvalidOperationException("Starting the office VPN tunnel failed: " + output);
                Write("Office VPN tunnel started (WireGuard 'voyager-gw').");
            }
            _gatewayTunnelUp = true;
            _appliedGatewayConfig = config;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Write("Office VPN: " + ex.Message);
            logger.LogWarning(ex, "Gateway VPN sync failed.");
        }
        finally
        {
            _gatewayGate.Release();
        }
    }

    private static string FirstInterfaceLines(string config)
        => string.Join("\n", config.Split('\n').TakeWhile(l => !l.StartsWith("[Peer]")).Where(l => !l.StartsWith('#')));

    /// <summary>Lets VPN laptops reach Remote Desktop, shared folders and ping on this PC, from the laptop range only.</summary>
    private async Task EnsureFirewallAsync(string clientSubnet, int rdpPort, CancellationToken ct)
    {
        var signature = $"{clientSubnet}|{rdpPort}";
        if (_appliedFirewall == signature) return;
        if (VpnConfigBuilder.ParseCidr(clientSubnet) is null) return;
        var ports = string.Join(",", new[] { rdpPort, 445, 139 }.Distinct());
        var script =
            $"Get-NetFirewallRule -Group '{FirewallGroup}' -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
            $"New-NetFirewallRule -DisplayName 'Voyager VPN - Remote Desktop and shared folders' -Group '{FirewallGroup}' -Direction Inbound -Action Allow " +
            $"-Protocol TCP -LocalPort {ports} -RemoteAddress {clientSubnet} -Profile Any | Out-Null; " +
            $"New-NetFirewallRule -DisplayName 'Voyager VPN - Ping' -Group '{FirewallGroup}' -Direction Inbound -Action Allow " +
            $"-Protocol ICMPv4 -IcmpType 8 -RemoteAddress {clientSubnet} -Profile Any | Out-Null";
        var (code, output) = await RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"", ct);
        if (code != 0) throw new InvalidOperationException("Firewall rule for VPN laptops failed: " + output);
        _appliedFirewall = signature;
        Write($"Firewall: VPN laptops ({clientSubnet}) may use Remote Desktop (port {rdpPort}) and shared folders.");
    }

    // ------------------------------------------------------------------ laptop (client)

    public string GetClientPublicKey() => stateStore.GetOrCreateVpnKeyPair().PublicKey;

    public async Task<AgentVpnStatus> UpAsync(VpnSessionResponse session, CancellationToken ct)
    {
        await _clientGate.WaitAsync(ct);
        try
        {
            var (_, privateKey) = stateStore.GetOrCreateVpnKeyPair();

            // Same session renewed: only the relay token changes.
            if (_clientSession?.SessionId == session.SessionId && _clientShim is not null)
            {
                _clientShim.UpdateToken(session.RelayToken);
                _clientSession = session;
                return BuildStatus();
            }

            // Validate everything before touching the network configuration.
            var routes = VpnConfigBuilder.ValidateClientRoutes(session.AllowedIps);
            _clientError = null;
            _clientState = "Preparing";
            await TearDownClientAsync(ct);

            _clientState = "Installing WireGuard";
            if (!await EnsureWireGuardInstalledAsync(ct))
                throw new InvalidOperationException(_clientError ?? "WireGuard could not be installed.");

            _clientState = "Connecting";
            var shim = new RelayUdpShim(session.RelayEndpoint, session.SessionId, session.ClientPeerId, session.RelayToken,
                VpnConfigBuilder.ClientListenPort, Write);
            await shim.StartAsync(ct);
            _clientShim = shim;
            _clientSession = session;

            var config = VpnConfigBuilder.BuildClientConfig(privateKey, session.ClientAddress, session.GatewayPublicKey, routes, shim.LocalEndpoint);
            var path = Path.Combine(ConfigDirectory, VpnConfigBuilder.ClientTunnelName + ".conf");
            await File.WriteAllTextAsync(path, config, ct);
            var (code, output) = await RunAsync(WireGuardExe, $"/installtunnelservice \"{path}\"", ct);
            if (code != 0) throw new InvalidOperationException("Starting the VPN tunnel failed: " + output);

            Write($"VPN to {session.GatewayHostname} started: this PC is {session.ClientAddress}, office PC is {session.GatewayOverlayIp}.");
            return BuildStatus();
        }
        catch (Exception ex)
        {
            _clientError = ex.Message;
            _clientState = "Failed";
            Write("VPN: " + ex.Message);
            await TearDownClientAsync(CancellationToken.None);
            return BuildStatus();
        }
        finally
        {
            _clientGate.Release();
        }
    }

    public async Task DownAsync(CancellationToken ct)
    {
        await _clientGate.WaitAsync(ct);
        try
        {
            var had = _clientSession is not null;
            await TearDownClientAsync(ct);
            _clientError = null;
            _clientState = "Disconnected";
            if (had) Write("VPN disconnected.");
        }
        finally
        {
            _clientGate.Release();
        }
    }

    public AgentVpnStatus GetStatus() => BuildStatus();

    private AgentVpnStatus BuildStatus()
    {
        var shim = _clientShim;
        var s = _clientSession;
        var state = _clientState;
        var connected = false;
        if (shim is not null && s is not null)
        {
            // WireGuard keepalives every 25 s: recent traffic from the office means the tunnel is working.
            connected = shim.LastReceivedUtc is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(70);
            state = connected ? "Connected"
                : !shim.Registered ? "Reaching relay"
                : "Waiting for office PC";
        }
        return new AgentVpnStatus(connected, state, s?.SessionId, s?.GatewayHostname, s?.GatewayOverlayIp, s?.GatewayRdpPort,
            s?.ClientAddress, shim?.Registered ?? false, shim?.BytesSent ?? 0, shim?.BytesReceived ?? 0, shim?.LastReceivedUtc,
            _clientError ?? shim?.LastError, stateStore.State.VpnPublicKeyBase64);
    }

    private async Task TearDownClientAsync(CancellationToken ct)
    {
        if (IsWireGuardInstalled && await IsTunnelRunningAsync(VpnConfigBuilder.ClientTunnelName, ct))
            await RunAsync(WireGuardExe, $"/uninstalltunnelservice {VpnConfigBuilder.ClientTunnelName}", ct);
        if (_clientShim is not null) await _clientShim.DisposeAsync();
        _clientShim = null;
        _clientSession = null;
    }

    /// <summary>On agent start: a laptop tunnel left from before can't work without its relay shim, so remove it.</summary>
    public async Task CleanUpStaleClientTunnelAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !IsWireGuardInstalled) return;
        if (await IsTunnelRunningAsync(VpnConfigBuilder.ClientTunnelName, ct))
        {
            await RunAsync(WireGuardExe, $"/uninstalltunnelservice {VpnConfigBuilder.ClientTunnelName}", ct);
            Write("Removed a VPN tunnel left over from before the agent restarted.");
        }
    }

    // ------------------------------------------------------------------ WireGuard install / helpers

    private async Task<bool> EnsureWireGuardInstalledAsync(CancellationToken ct)
    {
        if (IsWireGuardInstalled) return true;
        await _installGate.WaitAsync(ct);
        try
        {
            if (IsWireGuardInstalled) return true;
            Write("Installing WireGuard for Windows (needed for the VPN)...");
            var dir = Path.Combine(ConfigDirectory, "installer");
            Directory.CreateDirectory(dir);
            var msi = Path.Combine(dir, "wireguard-amd64.msi");

            using (var resp = await httpClient.GetAsync(WireGuardMsiUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var file = File.Create(msi);
                await resp.Content.CopyToAsync(file, ct);
            }

            await using (var check = File.OpenRead(msi))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
                if (!hash.Equals(WireGuardMsiSha256, StringComparison.OrdinalIgnoreCase))
                {
                    _clientError = "The downloaded WireGuard installer did not match its expected checksum; not installed.";
                    Write(_clientError);
                    return false;
                }
            }

            var (code, output) = await RunAsync("msiexec.exe", $"/i \"{msi}\" /qn /norestart DO_NOT_LAUNCH=1", ct, TimeSpan.FromMinutes(5));
            try { File.Delete(msi); } catch { }
            if (code != 0 || !IsWireGuardInstalled)
            {
                _clientError = $"WireGuard install failed (code {code}). {output}".Trim();
                Write(_clientError);
                return false;
            }
            Write("WireGuard installed.");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _clientError = "WireGuard could not be downloaded: " + ex.Message;
            Write(_clientError);
            return false;
        }
        finally
        {
            _installGate.Release();
        }
    }

    private static async Task<bool> IsTunnelRunningAsync(string tunnel, CancellationToken ct)
    {
        var (code, output) = await RunAsync("sc.exe", $"query \"WireGuardTunnel${tunnel}\"", ct);
        return code == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int Code, string Output)> RunAsync(string exe, string args, CancellationToken ct, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        return (p.ExitCode, ((await stdout) + (await stderr)).Trim());
    }

    /// <summary>VPN configs hold private keys: only SYSTEM and Administrators may read or change them.</summary>
    private static void RestrictToAdmins(string dir)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(sec);
        }
        catch
        {
            // Not elevated (e.g. a developer run): keep default permissions.
        }
    }

    private void Write(string message)
    {
        Log?.Invoke(message);
        logger.LogInformation("{Message}", message);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var shim in _gatewayShims.Values) await shim.DisposeAsync();
        _gatewayShims.Clear();
        if (_clientShim is not null) await _clientShim.DisposeAsync();
    }
}
