using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public static class SecurityHelpers
{
    private static readonly PasswordHasher<UserEntity> PasswordHasher = new();

    public static string HashPassword(UserEntity user, string password)
        => PasswordHasher.HashPassword(user, password);

    public static bool VerifyPassword(UserEntity user, string password)
        => PasswordHasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;

    public static string Sha256Hex(string raw)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string GenerateSecureToken(int byteCount = 32)
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    public static bool ConstantTimeEqualsHex(string a, string b)
    {
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(a),
            Encoding.ASCII.GetBytes(b));
    }

    public static Guid GetUserId(this ClaimsPrincipal user)
    {
        var val = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(val, out var id) ? id : Guid.Empty;
    }

    public static Guid GetOrgId(this ClaimsPrincipal user)
    {
        var val = user.FindFirstValue("org_id");
        return Guid.TryParse(val, out var id) ? id : Guid.Empty;
    }

    public static string GetEmail(this ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email") ?? "unknown";

    public static OrganizationRole GetOrgRole(this ClaimsPrincipal user)
    {
        var val = user.FindFirstValue("org_role");
        return Enum.TryParse<OrganizationRole>(val, out var role) ? role : OrganizationRole.StandardUser;
    }

    public static bool IsAdminOrOwner(this OrganizationRole role)
        => role is OrganizationRole.Owner or OrganizationRole.Admin;

    public static string GetClientIp(this HttpContext ctx)
        => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
