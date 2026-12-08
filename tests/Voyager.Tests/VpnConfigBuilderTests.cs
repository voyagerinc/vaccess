using System.Net;
using Voyager.Shared.Crypto;
using Voyager.Shared.Networking;
using Xunit;

namespace Voyager.Tests;

public sealed class VpnConfigBuilderTests
{
    private static readonly IPEndPoint Shim = new(IPAddress.Loopback, 50123);

    [Fact]
    public void Gateway_OwnsLaptopRange_AndListsEachLaptopViaItsShim()
    {
        var gw = WireGuardKeyPair.Generate();
        var laptop = WireGuardKeyPair.Generate();
        var conf = VpnConfigBuilder.BuildGatewayConfig(gw.PrivateKeyBase64, "100.64.12.10", "100.96.12.0/24",
        [
            new VpnGatewayPeer(laptop.PublicKeyBase64, "100.96.12.2", Shim, "alice@corp.test"),
            new VpnGatewayPeer(WireGuardKeyPair.Generate().PublicKeyBase64, "100.96.99.2", Shim, "outside the range"),
            new VpnGatewayPeer("bogus", "100.96.12.3", Shim, "bad key")
        ]);

        Assert.Contains("Address = 100.64.12.10/32, 100.96.12.1/24", conf);
        Assert.Contains("ListenPort = 51820", conf);
        Assert.Contains($"PublicKey = {laptop.PublicKeyBase64}", conf);
        Assert.Contains("AllowedIPs = 100.96.12.2/32", conf);
        Assert.Contains("Endpoint = 127.0.0.1:50123", conf);
        Assert.Single(conf.Split("[Peer]").Skip(1)); // the out-of-range and bad-key peers are dropped
    }

    [Fact]
    public void Gateway_CommentCannotInjectConfigLines()
    {
        var conf = VpnConfigBuilder.BuildGatewayConfig(WireGuardKeyPair.Generate().PrivateKeyBase64, "100.64.12.10", "100.96.12.0/24",
            [new VpnGatewayPeer(WireGuardKeyPair.Generate().PublicKeyBase64, "100.96.12.2", Shim, "x\n[Peer]\nAllowedIPs = 0.0.0.0/0")]);
        Assert.DoesNotContain("0.0.0.0/0", conf.Split('\n').Where(l => !l.StartsWith('#')));
    }

    [Fact]
    public void Client_RoutesOnlyTheOfficeDevice()
    {
        var conf = VpnConfigBuilder.BuildClientConfig(WireGuardKeyPair.Generate().PrivateKeyBase64, "100.96.12.2",
            WireGuardKeyPair.Generate().PublicKeyBase64, ["100.64.12.10/32"], Shim);
        Assert.Contains("Address = 100.96.12.2/32", conf);
        Assert.Contains("AllowedIPs = 100.64.12.10/32", conf);
        Assert.Contains("PersistentKeepalive = 25", conf);
        Assert.Contains("ListenPort = 51822", conf);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("8.8.8.0/24")]
    [InlineData("100.0.0.0/8")]
    [InlineData("1.2.3.4")]
    [InlineData("100.64.1.1/32\nEndpoint = evil:1")]
    public void Client_RefusesDefaultRouteAndPublicRanges(string route)
    {
        Assert.Throws<ArgumentException>(() => VpnConfigBuilder.ValidateClientRoutes([route]));
    }

    [Theory]
    [InlineData("100.64.12.10", "100.64.12.10/32")]
    [InlineData("192.168.1.0/24", "192.168.1.0/24")]
    [InlineData("10.20.0.0/16", "10.20.0.0/16")]
    [InlineData("172.16.5.9/24", "172.16.5.0/24")]
    public void Client_AcceptsOverlayAndOfficeLanRanges(string route, string expected)
    {
        Assert.Equal([expected], VpnConfigBuilder.ValidateClientRoutes([route]));
    }

    [Fact]
    public void StripForSync_RemovesInterfaceOnlyLines()
    {
        var conf = VpnConfigBuilder.BuildGatewayConfig(WireGuardKeyPair.Generate().PrivateKeyBase64, "100.64.12.10", "100.96.12.0/24", []);
        var stripped = VpnConfigBuilder.StripForSync(conf);
        Assert.DoesNotContain("Address", stripped);
        Assert.DoesNotContain("MTU", stripped);
        Assert.Contains("PrivateKey", stripped);
        Assert.Contains("ListenPort", stripped);
    }
}
