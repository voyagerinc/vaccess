using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace Voyager.Desktop.Services;

public sealed class DesktopSettings
{
    public string ControlApiUrl { get; set; } = "https://vaccess.voyager.co.in";
    public Guid ClientDeviceId { get; set; } = Guid.NewGuid();
}

/// <summary>
/// Allows a traveling laptop running Voyager.Desktop standalone (without the background Windows Service)
/// to bridge local mstsc.exe traffic over an authenticated WebSocket tunnel to the Cloud Relay.
/// </summary>
public sealed class LocalRelayBridge : IDisposable
{
    private readonly ConcurrentDictionary<Guid, (TcpListener Listener, CancellationTokenSource Cts)> _sessions = new();
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VoyagerRemoteAccess",
        "desktop-settings.json");

    public static DesktopSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(SettingsPath));
                if (loaded is not null && loaded.ClientDeviceId != Guid.Empty) return loaded;
            }
        }
        catch { }

        var created = new DesktopSettings();
        SaveSettings(created);
        return created;
    }

    public static void SaveSettings(DesktopSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public string StartLoopbackBridge(Guid targetDeviceId, Guid clientDeviceId, string relayWsEndpoint, string relayToken)
    {
        StopBridge(targetDeviceId);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource();
        _sessions[targetDeviceId] = (listener, cts);

        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ws = new ClientWebSocket())
                        {
                            var sep = relayWsEndpoint.Contains('?') ? "&" : "?";
                            var uri = new Uri($"{relayWsEndpoint}{sep}token={Uri.EscapeDataString(relayToken)}&deviceId={clientDeviceId}");
                            await ws.ConnectAsync(uri, cts.Token);

                            var stream = tcp.GetStream();
                            var t1 = PumpStreamToWsAsync(stream, ws, cts.Token);
                            var t2 = PumpWsToStreamAsync(ws, stream, cts.Token);
                            await Task.WhenAny(t1, t2);
                        }
                    }, cts.Token);
                }
                catch
                {
                    break;
                }
            }
        }, cts.Token);

        return $"127.0.0.1:{port}";
    }

    public void StopBridge(Guid targetDeviceId)
    {
        if (_sessions.TryRemove(targetDeviceId, out var entry))
        {
            try { entry.Cts.Cancel(); } catch { }
            try { entry.Listener.Stop(); } catch { }
            entry.Cts.Dispose();
        }
    }

    public void StopAll()
    {
        foreach (var id in _sessions.Keys.ToList()) StopBridge(id);
    }

    private static async Task PumpStreamToWsAsync(NetworkStream stream, ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            int read = await stream.ReadAsync(buf, ct);
            if (read <= 0) break;
            await ws.SendAsync(new ArraySegment<byte>(buf, 0, read), WebSocketMessageType.Binary, true, ct);
        }
    }

    private static async Task PumpWsToStreamAsync(ClientWebSocket ws, NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) break;
            if (res.Count > 0) await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
        }
    }

    public void Dispose() => StopAll();
}
