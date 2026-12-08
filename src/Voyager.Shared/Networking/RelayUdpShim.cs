using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Voyager.Shared.Networking;

/// <summary>
/// Carries a WireGuard peer's UDP packets through the Voyager UDP relay, so two machines behind NAT can
/// form a tunnel with no port forwarding.
///
/// WireGuard is told that the peer lives at <see cref="LocalEndpoint"/> (127.0.0.1:port). Packets WireGuard
/// sends there are wrapped as <c>VFWD|session|device|payload</c> and sent to the relay; packets the relay
/// delivers are handed to the local WireGuard listen port from that same loopback socket, so WireGuard keeps
/// seeing one stable peer address. The shim re-registers (<c>VREG</c>) every 20 seconds as a keepalive and
/// to follow NAT changes. Payloads stay WireGuard-encrypted end to end; the relay never sees plaintext.
/// </summary>
public sealed class RelayUdpShim : IAsyncDisposable
{
    public const int HeaderLength = 71; // "VFWD|" + 32 + "|" + 32 + "|"
    private static readonly TimeSpan RegisterInterval = TimeSpan.FromSeconds(20);

    private readonly string _relayEndpoint;
    private readonly Guid _sessionId;
    private readonly Guid _deviceId;
    private readonly int _wireGuardListenPort;
    private readonly Action<string>? _log;
    private readonly byte[] _header;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _relaySocket;
    private UdpClient? _loopbackSocket;
    private IPEndPoint? _relayAddress;
    private volatile string _token;
    private Task? _loops;

    public RelayUdpShim(string relayEndpoint, Guid sessionId, Guid deviceId, string token, int wireGuardListenPort, Action<string>? log = null)
    {
        _relayEndpoint = relayEndpoint;
        _sessionId = sessionId;
        _deviceId = deviceId;
        _token = token;
        _wireGuardListenPort = wireGuardListenPort;
        _log = log;
        _header = Encoding.ASCII.GetBytes($"VFWD|{sessionId:N}|{deviceId:N}|");
    }

    public Guid SessionId => _sessionId;

    /// <summary>Address to use as the WireGuard peer Endpoint (valid after <see cref="StartAsync"/>).</summary>
    public IPEndPoint LocalEndpoint => (IPEndPoint)(_loopbackSocket?.Client.LocalEndPoint
        ?? throw new InvalidOperationException("Shim not started."));

    public bool Registered { get; private set; }
    public string? LastError { get; private set; }
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }
    public DateTimeOffset? LastReceivedUtc { get; private set; }

    /// <summary>Use a fresh relay token (tokens expire; the control plane hands out new ones).</summary>
    public void UpdateToken(string token)
    {
        if (!string.IsNullOrWhiteSpace(token)) _token = token;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _relayAddress = await ResolveAsync(_relayEndpoint, ct);
        _relaySocket = new UdpClient(_relayAddress.AddressFamily);
        _relaySocket.Client.Bind(new IPEndPoint(_relayAddress.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        _loopbackSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        DisableConnectionResetErrors(_relaySocket);
        DisableConnectionResetErrors(_loopbackSocket);

        await RegisterAsync(ct);
        var token = _cts.Token;
        _loops = Task.WhenAll(
            Task.Run(() => FromWireGuardLoopAsync(token), token),
            Task.Run(() => FromRelayLoopAsync(token), token),
            Task.Run(() => KeepAliveLoopAsync(token), token));
    }

    private async Task RegisterAsync(CancellationToken ct)
    {
        var msg = Encoding.UTF8.GetBytes($"VREG|{_sessionId}|{_deviceId}|{_token}");
        await _relaySocket!.SendAsync(msg, _relayAddress!, ct);
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RegisterInterval, ct);
                await RegisterAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Fail("relay keepalive failed: " + ex.Message); }
        }
    }

    private async Task FromWireGuardLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[HeaderLength + 65535];
        Buffer.BlockCopy(_header, 0, buffer, 0, HeaderLength);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await _loopbackSocket!.ReceiveAsync(ct);
                // Only the local WireGuard service may use the shim.
                if (!IPAddress.IsLoopback(received.RemoteEndPoint.Address)) continue;
                var payload = received.Buffer;
                Buffer.BlockCopy(payload, 0, buffer, HeaderLength, payload.Length);
                await _relaySocket!.SendAsync(buffer.AsMemory(0, HeaderLength + payload.Length), _relayAddress!, ct);
                BytesSent += payload.Length;
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { Fail("send to relay failed: " + ex.Message); }
        }
    }

    private async Task FromRelayLoopAsync(CancellationToken ct)
    {
        var wireGuard = new IPEndPoint(IPAddress.Loopback, _wireGuardListenPort);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await _relaySocket!.ReceiveAsync(ct);
                if (!received.RemoteEndPoint.Equals(_relayAddress)) continue;
                var data = received.Buffer;
                if (StartsWith(data, "VOK|"))
                {
                    if (!Registered) _log?.Invoke($"Relay session {_sessionId:N} registered.");
                    Registered = true;
                    LastError = null;
                    continue;
                }
                if (StartsWith(data, "VERR|"))
                {
                    Registered = false;
                    Fail("relay refused: " + Encoding.ASCII.GetString(data, 5, Math.Min(data.Length - 5, 64)));
                    continue;
                }
                await _loopbackSocket!.SendAsync(data, wireGuard, ct);
                BytesReceived += data.Length;
                LastReceivedUtc = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { Fail("receive from relay failed: " + ex.Message); }
        }
    }

    private void Fail(string message)
    {
        if (LastError == message) return;
        LastError = message;
        _log?.Invoke($"Relay session {_sessionId:N}: {message}");
    }

    private static bool StartsWith(byte[] data, string prefix)
    {
        if (data.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
            if (data[i] != (byte)prefix[i]) return false;
        return true;
    }

    /// <summary>Windows reports an ICMP "port unreachable" as an error on the next receive; ignore it.</summary>
    private static void DisableConnectionResetErrors(UdpClient client)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = -1744830452;
        try { client.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch { }
    }

    public static async Task<IPEndPoint> ResolveAsync(string endpoint, CancellationToken ct)
    {
        var idx = endpoint.LastIndexOf(':');
        if (idx <= 0 || !int.TryParse(endpoint[(idx + 1)..], out var port) || port is < 1 or > 65535)
            throw new FormatException($"Relay endpoint '{endpoint}' must be host:port.");
        var host = endpoint[..idx].Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        var pick = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
        return new IPEndPoint(pick, port);
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        _relaySocket?.Dispose();
        _loopbackSocket?.Dispose();
        if (_loops is not null)
        {
            try { await _loops.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        _cts.Dispose();
    }
}
