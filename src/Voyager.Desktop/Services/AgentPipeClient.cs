using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Voyager.Shared.Models;

namespace Voyager.Desktop.Services;

public sealed record PipeIpcRequest(string Action, string? PayloadJson = null);
public sealed record PipeIpcResponse(bool Success, string? Error, string? PayloadJson = null);

public sealed class AgentPipeClient
{
    public const string PipeName = "VoyagerRemoteAccessAgent";

    public async Task<(bool Connected, AgentStatusSnapshot? Status, string? Error)> GetStatusAsync()
    {
        var res = await SendAsync("GetStatus", null);
        if (!res.Success) return (false, null, res.Error);
        var snap = JsonSerializer.Deserialize<AgentStatusSnapshot>(res.PayloadJson ?? "");
        return (true, snap, null);
    }

    public async Task<(bool Ok, string Message)> EnrollAsync(AgentEnrollCommand cmd)
    {
        var res = await SendAsync("Enroll", JsonSerializer.Serialize(cmd));
        return (res.Success, res.Error ?? "Enrolled successfully.");
    }

    public async Task<(bool Ok, ActiveTunnelInfo? Tunnel, string? Error)> ConnectTunnelAsync(AgentConnectCommand cmd)
    {
        var res = await SendAsync("ConnectTunnel", JsonSerializer.Serialize(cmd));
        if (!res.Success) return (false, null, res.Error);
        var info = JsonSerializer.Deserialize<ActiveTunnelInfo>(res.PayloadJson ?? "");
        return (true, info, null);
    }

    public async Task<bool> DisconnectAllAsync()
    {
        var res = await SendAsync("DisconnectAll", null);
        return res.Success;
    }

    private static async Task<PipeIpcResponse> SendAsync(string action, string? payloadJson)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(cts.Token);

            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

            await writer.WriteLineAsync(JsonSerializer.Serialize(new PipeIpcRequest(action, payloadJson)));
            var line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(line))
                return new PipeIpcResponse(false, "No response from Voyager Agent service.");

            return JsonSerializer.Deserialize<PipeIpcResponse>(line)
                   ?? new PipeIpcResponse(false, "Malformed IPC response.");
        }
        catch (TimeoutException)
        {
            return new PipeIpcResponse(false, "Voyager Agent service is not running locally.");
        }
        catch (Exception ex)
        {
            return new PipeIpcResponse(false, $"Agent IPC unavailable: {ex.Message}");
        }
    }
}
