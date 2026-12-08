using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Voyager.Shared.Crypto;
using Voyager.Shared.Networking;
using Xunit;

namespace Voyager.Tests;

/// <summary>
/// Real UDP relay + two shims, with plain UDP sockets standing in for WireGuard on each side:
/// packets cross the relay both ways, and the relay refuses wrong-session tokens and spoofed senders.
/// </summary>
public sealed class RelayShimTests : IAsyncLifetime
{
    private const string Secret = "relay-shim-test-secret-0123456789abcdef";
    private WebApplicationFactory<RelayProgram> _relay = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            _port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        _relay = new WebApplicationFactory<RelayProgram>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Relay:UdpListenPort", _port.ToString());
            b.UseSetting("Relay:RelaySharedSecret", Secret);
        });
        _ = _relay.Server; // starts the host and the UDP relay
        await Task.Delay(300);
    }

    public Task DisposeAsync()
    {
        _relay.Dispose();
        return Task.CompletedTask;
    }

    private string Token(Guid session, Guid a, Guid b) => RelayTokenHelper.SignToken(
        new RelayTokenPayload(session, Guid.NewGuid(), a, b, DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()), Secret);

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), what);
    }

    private static async Task<string?> ReceiveText(UdpClient socket, int timeoutMs = 2000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var r = await socket.ReceiveAsync(cts.Token);
            return Encoding.UTF8.GetString(r.Buffer);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    [Fact]
    public async Task WireGuardPackets_CrossTheRelay_BothWays()
    {
        Guid session = Guid.NewGuid(), office = Guid.NewGuid(), laptop = Guid.NewGuid();
        var token = Token(session, office, laptop);
        using var wgOffice = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var wgLaptop = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var shimOffice = new RelayUdpShim($"127.0.0.1:{_port}", session, office, token, ((IPEndPoint)wgOffice.Client.LocalEndPoint!).Port);
        await using var shimLaptop = new RelayUdpShim($"127.0.0.1:{_port}", session, laptop, token, ((IPEndPoint)wgLaptop.Client.LocalEndPoint!).Port);
        await shimOffice.StartAsync();
        await shimLaptop.StartAsync();
        await WaitUntil(() => shimOffice.Registered && shimLaptop.Registered, "both shims registered");

        await wgLaptop.SendAsync(Encoding.UTF8.GetBytes("handshake-init"), shimLaptop.LocalEndpoint);
        Assert.Equal("handshake-init", await ReceiveText(wgOffice));

        await wgOffice.SendAsync(Encoding.UTF8.GetBytes("handshake-response"), shimOffice.LocalEndpoint);
        Assert.Equal("handshake-response", await ReceiveText(wgLaptop));

        var big = new byte[1400];
        Random.Shared.NextBytes(big);
        await wgLaptop.SendAsync(big, shimLaptop.LocalEndpoint);
        using var cts = new CancellationTokenSource(2000);
        var got = await wgOffice.ReceiveAsync(cts.Token);
        Assert.Equal(big, got.Buffer);
    }

    [Fact]
    public async Task Relay_RefusesTokenForAnotherSession_AndSpoofedSenders()
    {
        Guid session = Guid.NewGuid(), office = Guid.NewGuid(), laptop = Guid.NewGuid();
        using var wgOffice = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var shimOffice = new RelayUdpShim($"127.0.0.1:{_port}", session, office, Token(session, office, laptop),
            ((IPEndPoint)wgOffice.Client.LocalEndPoint!).Port);
        await shimOffice.StartAsync();
        await WaitUntil(() => shimOffice.Registered, "office registered");

        // A valid token for a different session cannot join this room.
        using var wgIntruder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await using var intruder = new RelayUdpShim($"127.0.0.1:{_port}", session, laptop, Token(Guid.NewGuid(), office, laptop),
            ((IPEndPoint)wgIntruder.Client.LocalEndPoint!).Port);
        await intruder.StartAsync();
        await WaitUntil(() => intruder.LastError is not null, "intruder refused");
        Assert.Contains("SESSION_MISMATCH", intruder.LastError);
        await wgIntruder.SendAsync(Encoding.UTF8.GetBytes("should-not-arrive"), intruder.LocalEndpoint);
        Assert.Null(await ReceiveText(wgOffice, 700));

        // Knowing the ids is not enough: VFWD from an address that never registered is dropped.
        using var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var spoof = Encoding.ASCII.GetBytes($"VFWD|{session:N}|{laptop:N}|spoofed");
        await raw.SendAsync(spoof, new IPEndPoint(IPAddress.Loopback, _port));
        Assert.Null(await ReceiveText(wgOffice, 700));
    }
}
