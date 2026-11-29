using Voyager.Shared.Crypto;
using Voyager.Shared.Models;
using Voyager.Shared.Networking;
using Xunit;

namespace Voyager.Tests;

public sealed class CryptoAndConfigTests
{
    [Fact]
    public void WireGuardKeyPair_GeneratesValid32ByteKeys_AndDerivesMatchingPublicKey()
    {
        var kp = WireGuardKeyPair.Generate();
        Assert.True(WireGuardKeyPair.IsValidWireGuardKey(kp.PrivateKeyBase64));
        Assert.True(WireGuardKeyPair.IsValidWireGuardKey(kp.PublicKeyBase64));
        Assert.Equal(kp.PublicKeyBase64, WireGuardKeyPair.DerivePublicKey(kp.PrivateKeyBase64));
    }

    [Fact]
    public void TotpHelper_GeneratesAndVerifiesRfc6238Codes()
    {
        var secret = TotpHelper.GenerateSecretBase32();
        var now = DateTimeOffset.UtcNow;
        var code = TotpHelper.ComputeCode(secret, now);

        Assert.Equal(6, code.Length);
        Assert.True(TotpHelper.VerifyCode(secret, code, 1, now));
        Assert.False(TotpHelper.VerifyCode(secret, "000000", 0, now.AddHours(1)));
    }

    [Fact]
    public void RelayTokenHelper_SignsVerifiesAndRejectsExpiredOrTampered()
    {
        const string secret = "test-relay-hmac-secret";
        var now = DateTimeOffset.UtcNow;
        var payload = new RelayTokenPayload(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            now.AddMinutes(10).ToUnixTimeSeconds());

        var token = RelayTokenHelper.SignToken(payload, secret);
        Assert.True(RelayTokenHelper.TryVerifyToken(token, secret, out var decoded, now));
        Assert.NotNull(decoded);
        Assert.Equal(payload.SessionId, decoded!.SessionId);

        Assert.False(RelayTokenHelper.TryVerifyToken(token, "wrong-secret", out _, now));
        Assert.False(RelayTokenHelper.TryVerifyToken(token, secret, out _, now.AddMinutes(20)));
    }

    [Fact]
    public void WireGuardConfigBuilder_RendersValidIniAndRejectsBadEndpoints()
    {
        var clientKeys = WireGuardKeyPair.Generate();
        var serverKeys = WireGuardKeyPair.Generate();

        var peer = new PeerConfigDto(
            Guid.NewGuid(),
            "PROD-SRV01",
            "100.64.10.10",
            serverKeys.PublicKeyBase64,
            "203.0.113.5:51820",
            "192.168.1.10:51820",
            25,
            "127.0.0.1:51821",
            "tok");

        var conf = WireGuardConfigBuilder.BuildInterfaceConfig(clientKeys.PrivateKeyBase64, "100.64.10.11", 51820, [peer]);
        Assert.Contains("[Interface]", conf);
        Assert.Contains("Address = 100.64.10.11/32", conf);
        Assert.Contains("[Peer]", conf);
        Assert.Contains($"PublicKey = {serverKeys.PublicKeyBase64}", conf);
        Assert.Contains("Endpoint = 203.0.113.5:51820", conf);
        Assert.False(WireGuardConfigBuilder.IsSafeEndpoint("1.2.3.4:51820\nPostUp = evil"));
    }
}
