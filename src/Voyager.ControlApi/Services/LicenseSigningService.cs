using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Signs offline license documents with an RSA-3072 key (RSASSA-PKCS1-v1_5 / SHA-256).
/// The private key is generated once and persisted in the database so it survives container rebuilds;
/// clients verify with the public modulus/exponent (no third-party crypto library needed on Windows servers).
/// </summary>
public sealed class LicenseSigningService
{
    private const string SecretName = "RemoteAppLicenseSigningKey.v1";
    private readonly SemaphoreSlim _lock = new(1, 1);
    private RSA? _rsa;
    private LicensePublicKeyDto? _publicKey;

    public async Task<LicensePublicKeyDto> GetPublicKeyAsync(VoyagerDbContext db, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(db, ct);
        return _publicKey!;
    }

    public async Task<SignedLicenseDocument> SignAsync(VoyagerDbContext db, byte[] payloadUtf8, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(db, ct);
        var signature = _rsa!.SignData(payloadUtf8, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return new SignedLicenseDocument(
            Convert.ToBase64String(payloadUtf8),
            Convert.ToBase64String(signature),
            _publicKey!.KeyId);
    }

    private async Task EnsureLoadedAsync(VoyagerDbContext db, CancellationToken ct)
    {
        if (_rsa is not null) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_rsa is not null) return;

            var row = await db.PlatformSecrets.AsNoTracking().FirstOrDefaultAsync(s => s.Name == SecretName, ct);
            if (row is null)
            {
                using var generated = RSA.Create(3072);
                db.PlatformSecrets.Add(new PlatformSecretEntity
                {
                    Name = SecretName,
                    Value = Convert.ToBase64String(generated.ExportPkcs8PrivateKey())
                });
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    // Another instance created the key concurrently - use theirs.
                    db.ChangeTracker.Clear();
                }

                row = await db.PlatformSecrets.AsNoTracking().FirstAsync(s => s.Name == SecretName, ct);
            }

            var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(row.Value), out _);
            var p = rsa.ExportParameters(false);
            var keyId = Convert.ToHexString(SHA256.HashData(p.Modulus!))[..16].ToLowerInvariant();

            _publicKey = new LicensePublicKeyDto(keyId, Convert.ToBase64String(p.Modulus!), Convert.ToBase64String(p.Exponent!));
            _rsa = rsa;
        }
        finally
        {
            _lock.Release();
        }
    }

    public static bool Verify(LicensePublicKeyDto key, SignedLicenseDocument doc)
    {
        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Convert.FromBase64String(key.Modulus),
            Exponent = Convert.FromBase64String(key.Exponent)
        });
        return rsa.VerifyData(
            Convert.FromBase64String(doc.Payload),
            Convert.FromBase64String(doc.Signature),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
    }

    public static string DecodePayload(SignedLicenseDocument doc)
        => Encoding.UTF8.GetString(Convert.FromBase64String(doc.Payload));
}
