using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Voyager.Shared.Models;

namespace Voyager.Agent;

public sealed record IpcRequest(string Action, string? PayloadJson = null);
public sealed record IpcResponse(bool Success, string? Error, string? PayloadJson = null);

/// <summary>
/// Named Pipe IPC server allowing the Voyager Desktop Client to inspect agent status,
/// trigger device enrollment, and establish/teardown RDP tunnels securely.
/// </summary>
public sealed class AgentIpcServer(
    AgentWorkerService worker,
    WireGuardTunnelManager tunnelManager,
    VpnManager vpn,
    ILogger<AgentIpcServer> logger) : BackgroundService
{
    public const string PipeName = "VoyagerRemoteAccessAgent";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Agent IPC Named Pipe listening on \\\\.\\pipe\\{PipeName}", PipeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(stoppingToken);
                // Each client is served on its own task, so a slow request (e.g. VPN setup installing WireGuard)
                // doesn't block status checks from the desktop app.
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected, stoppingToken), CancellationToken.None);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "IPC pipe iteration error.");
            }
            finally
            {
                if (server is not null) await server.DisposeAsync();
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken stoppingToken)
    {
        await using (server)
        {
            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(stoppingToken);
                if (string.IsNullOrWhiteSpace(line)) return;

                var req = JsonSerializer.Deserialize<IpcRequest>(line);
                var resp = req is null
                    ? new IpcResponse(false, "Malformed IPC request.")
                    : await DispatchAsync(req, stoppingToken);

                await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "IPC client error.");
            }
        }
    }

    private async Task<IpcResponse> DispatchAsync(IpcRequest req, CancellationToken ct)
    {
        switch (req.Action)
        {
            case "GetStatus":
            {
                var snapshot = worker.GetSnapshot();
                return new IpcResponse(true, null, JsonSerializer.Serialize(snapshot));
            }
            case "Enroll":
            {
                var cmd = JsonSerializer.Deserialize<AgentEnrollCommand>(req.PayloadJson ?? "");
                if (cmd is null) return new IpcResponse(false, "Invalid enroll command.");
                var (ok, msg) = await worker.EnrollAsync(cmd, ct);
                return new IpcResponse(ok, ok ? null : msg, JsonSerializer.Serialize(new { message = msg }));
            }
            case "ConnectTunnel":
            {
                var cmd = JsonSerializer.Deserialize<AgentConnectCommand>(req.PayloadJson ?? "");
                if (cmd is null) return new IpcResponse(false, "Invalid connect command.");
                var info = await tunnelManager.EstablishTunnelAsync(cmd, ct);
                worker.AddLog($"Tunnel ready -> {info.TargetHostname} via {info.ConnectionType} ({info.LocalForwardEndpoint}).");
                return new IpcResponse(true, null, JsonSerializer.Serialize(info));
            }
            case "DisconnectAll":
            {
                tunnelManager.TearDownAllTunnels("Requested by desktop client");
                worker.AddLog("Disconnected all active tunnels.");
                return new IpcResponse(true, null);
            }
            case "GetVpnPublicKey":
                return new IpcResponse(true, null, JsonSerializer.Serialize(new { publicKey = vpn.GetClientPublicKey() }));
            case "VpnUp":
            {
                var cmd = JsonSerializer.Deserialize<AgentVpnUpCommand>(req.PayloadJson ?? "");
                if (cmd?.Session is null) return new IpcResponse(false, "Invalid VPN command.");
                var status = await vpn.UpAsync(cmd.Session, ct);
                return new IpcResponse(status.State != "Failed", status.Error, JsonSerializer.Serialize(status));
            }
            case "VpnDown":
            {
                await vpn.DownAsync(ct);
                return new IpcResponse(true, null, JsonSerializer.Serialize(vpn.GetStatus()));
            }
            case "VpnStatus":
                return new IpcResponse(true, null, JsonSerializer.Serialize(vpn.GetStatus()));
            default:
                return new IpcResponse(false, $"Unknown action '{req.Action}'.");
        }
    }
}
