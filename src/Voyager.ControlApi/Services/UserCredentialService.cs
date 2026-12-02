using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Crypto;

namespace Voyager.ControlApi.Services;

public enum CredentialCheckOutcome
{
    Success,
    InvalidCredentials,
    MfaRequired,
    InvalidMfaCode
}

/// <summary>Email + password (+ TOTP / recovery code) verification shared by the portal login and the RemoteApp activation.</summary>
public sealed class UserCredentialService(VoyagerDbContext db)
{
    public async Task<(CredentialCheckOutcome Outcome, UserEntity? User)> VerifyAsync(
        string? email,
        string? password,
        string? totpCode,
        CancellationToken ct = default)
    {
        var normEmail = (email ?? string.Empty).Trim().ToUpperInvariant();
        if (normEmail.Length == 0 || string.IsNullOrEmpty(password))
            return (CredentialCheckOutcome.InvalidCredentials, null);

        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail, ct);
        if (user is null || user.Status != "Active" || !SecurityHelpers.VerifyPassword(user, password))
            return (CredentialCheckOutcome.InvalidCredentials, null);

        if (!user.MfaEnabled)
            return (CredentialCheckOutcome.Success, user);

        if (string.IsNullOrWhiteSpace(totpCode))
            return (CredentialCheckOutcome.MfaRequired, user);

        var totpOk = !string.IsNullOrWhiteSpace(user.MfaSecretBase32) &&
                     TotpHelper.VerifyCode(user.MfaSecretBase32, totpCode);

        if (!totpOk)
        {
            var recoveryCodes = JsonSerializer.Deserialize<List<string>>(user.RecoveryCodesJson) ?? [];
            var hashedInput = SecurityHelpers.Sha256Hex(totpCode.Trim().ToUpperInvariant());
            if (recoveryCodes.Remove(hashedInput))
            {
                user.RecoveryCodesJson = JsonSerializer.Serialize(recoveryCodes);
                await db.SaveChangesAsync(ct);
                totpOk = true;
            }
        }

        return totpOk
            ? (CredentialCheckOutcome.Success, user)
            : (CredentialCheckOutcome.InvalidMfaCode, user);
    }
}
