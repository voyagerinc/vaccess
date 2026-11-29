using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Voyager.Shared.Crypto;

/// <summary>
/// Generates standard RFC 7748 Curve25519 (X25519) key pairs compatible with WireGuard.
/// Uses BouncyCastle rather than any custom cryptographic implementation.
/// </summary>
public static class WireGuardKeyPair
{
    public sealed record KeyPair(string PrivateKeyBase64, string PublicKeyBase64);

    public static KeyPair Generate()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();

        var privateParams = (X25519PrivateKeyParameters)pair.Private;
        var publicParams = (X25519PublicKeyParameters)pair.Public;

        return new KeyPair(
            Convert.ToBase64String(privateParams.GetEncoded()),
            Convert.ToBase64String(publicParams.GetEncoded())
        );
    }

    public static string DerivePublicKey(string privateKeyBase64)
    {
        var privateBytes = Convert.FromBase64String(privateKeyBase64);
        if (privateBytes.Length != 32)
        {
            throw new ArgumentException("WireGuard X25519 private key must be 32 bytes.", nameof(privateKeyBase64));
        }

        var privateParams = new X25519PrivateKeyParameters(privateBytes, 0);
        var publicParams = privateParams.GeneratePublicKey();
        return Convert.ToBase64String(publicParams.GetEncoded());
    }

    public static bool IsValidWireGuardKey(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key)) return false;
        try
        {
            var bytes = Convert.FromBase64String(base64Key.Trim());
            return bytes.Length == 32;
        }
        catch
        {
            return false;
        }
    }
}
