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
    ILogger<AgentIpcServer> logger) : BackgroundService
{
    public const string PipeName = "VoyagerRemoteAccessAgent";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Agent IPC Named Pipe listening on \\\\.\\pipe\\{PipeName}", PipeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(stoppingToken);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(stoppingToken);
                if (string.IsNullOrWhiteSpace(line)) continue;

                var req = JsonSerializer.Deserialize<IpcRequest>(line);
                var resp = req is null
                    ? new IpcResponse(false, "Malformed IPC request.")
                    : await DispatchAsync(req, stoppingToken);

                await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "IPC pipe iteration error.");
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
            default:
                return new IpcResponse(false, $"Unknown action '{req.Action}'.");
        }
    }
}
