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

    public async Task<(string? PublicKey, string? Error)> GetVpnPublicKeyAsync()
    {
        var res = await SendAsync("GetVpnPublicKey", null);
        if (!res.Success) return (null, res.Error);
        using var doc = JsonDocument.Parse(res.PayloadJson ?? "{}");
        return (doc.RootElement.TryGetProperty("publicKey", out var k) ? k.GetString() : null, null);
    }

    /// <summary>Bring the VPN up. The first time can take a minute or two (the agent installs WireGuard).</summary>
    public async Task<(AgentVpnStatus? Status, string? Error)> VpnUpAsync(VpnSessionResponse session)
    {
        var res = await SendAsync("VpnUp", JsonSerializer.Serialize(new AgentVpnUpCommand(session)), TimeSpan.FromMinutes(6));
        var status = string.IsNullOrWhiteSpace(res.PayloadJson) ? null : JsonSerializer.Deserialize<AgentVpnStatus>(res.PayloadJson);
        return (status, res.Success ? null : res.Error ?? status?.Error ?? "The VPN could not be started.");
    }

    public async Task VpnDownAsync() => await SendAsync("VpnDown", null, TimeSpan.FromSeconds(60));

    public async Task<AgentVpnStatus?> GetVpnStatusAsync()
    {
        var res = await SendAsync("VpnStatus", null);
        return res.Success && !string.IsNullOrWhiteSpace(res.PayloadJson) ? JsonSerializer.Deserialize<AgentVpnStatus>(res.PayloadJson) : null;
    }

    private static async Task<PipeIpcResponse> SendAsync(string action, string? payloadJson, TimeSpan? timeout = null)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(connectCts.Token);
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));

            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

            await writer.WriteLineAsync(JsonSerializer.Serialize(new PipeIpcRequest(action, payloadJson)));
            var line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(line))
                return new PipeIpcResponse(false, "No response from Voyager Agent service.");

            return JsonSerializer.Deserialize<PipeIpcResponse>(line)
                   ?? new PipeIpcResponse(false, "Malformed IPC response.");
        }
        catch (OperationCanceledException)
        {
            return new PipeIpcResponse(false, "The Voyager Agent service did not answer in time.");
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
