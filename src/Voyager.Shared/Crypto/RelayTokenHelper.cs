using System.Security.Cryptography;
using System.Text;

namespace Voyager.Shared.Crypto;

public sealed record RelayTokenPayload(
    Guid SessionId,
    Guid OrganizationId,
    Guid SourceDeviceId,
    Guid TargetDeviceId,
    long ExpiresUnixSeconds
);

/// <summary>
/// Issues and verifies short-lived HMAC-SHA256 relay authorization tokens so the relay
/// enforces session authorization without storing application secrets or decrypting traffic.
/// </summary>
public static class RelayTokenHelper
{
    public static string SignToken(RelayTokenPayload payload, string sharedSecret)
    {
        var body = $"{payload.SessionId:N}|{payload.OrganizationId:N}|{payload.SourceDeviceId:N}|{payload.TargetDeviceId:N}|{payload.ExpiresUnixSeconds}";
        var sig = ComputeHmac(body, sharedSecret);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{body}|{sig}"));
    }

    public static bool TryVerifyToken(string? token, string sharedSecret, out RelayTokenPayload? payload, DateTimeOffset? utcNow = null)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(token)) return false;

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(token.Trim()));
            var parts = decoded.Split('|');
            if (parts.Length != 6) return false;

            var body = string.Join('|', parts[0], parts[1], parts[2], parts[3], parts[4]);
            var expectedSig = ComputeHmac(body, sharedSecret);
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expectedSig),
                Encoding.ASCII.GetBytes(parts[5])))
            {
                return false;
            }

            if (!Guid.TryParse(parts[0], out var sessionId) ||
                !Guid.TryParse(parts[1], out var orgId) ||
                !Guid.TryParse(parts[2], out var srcId) ||
                !Guid.TryParse(parts[3], out var dstId) ||
                !long.TryParse(parts[4], out var expUnix))
            {
                return false;
            }

            var nowUnix = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            if (expUnix < nowUnix) return false;

            payload = new RelayTokenPayload(sessionId, orgId, srcId, dstId, expUnix);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeHmac(string body, string sharedSecret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sharedSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(body));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
