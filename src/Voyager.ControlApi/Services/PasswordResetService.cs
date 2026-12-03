using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;

namespace Voyager.ControlApi.Services;

/// <summary>Password reset by email link, and password changes made by administrators.</summary>
public sealed class PasswordResetService(VoyagerDbContext db, EmailService email, IOptions<VoyagerOptions> options)
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(30);
    /// <summary>A new reset email for the same account is sent at most once per this interval.</summary>
    public static readonly TimeSpan ResendInterval = TimeSpan.FromMinutes(1);
    public const int MinPasswordLength = 8;

    private readonly VoyagerOptions _options = options.Value;

    public bool EmailEnabled => email.IsConfigured;

    public static string GeneratePassword() => $"Voy-{SecurityHelpers.GenerateSecureToken(9)}";

    /// <summary>Creates a one-time reset code (stored hashed) for the user. Returns null when one was issued very recently.</summary>
    public async Task<string?> IssueTokenAsync(UserEntity user, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (user.PasswordResetExpiresAt is { } exp && exp - LinkLifetime + ResendInterval > now)
            return null;

        var token = SecurityHelpers.GenerateSecureToken(18);
        user.PasswordResetTokenHash = SecurityHelpers.Sha256Hex(token);
        user.PasswordResetExpiresAt = now.Add(LinkLifetime);
        await db.SaveChangesAsync(ct);
        return token;
    }

    /// <summary>Emails the reset link (when a portal URL is configured) and the code. False when email is off or failed.</summary>
    public Task<bool> SendResetEmailAsync(UserEntity user, string token, string? requestedBy, CancellationToken ct)
    {
        var portal = (_options.PortalUrl ?? string.Empty).Trim().TrimEnd('/');
        string? link = portal.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                       || portal.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)
            ? $"{portal}/#reset={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(user.Email)}"
            : null;

        var who = string.IsNullOrWhiteSpace(requestedBy)
            ? "Someone (hopefully you) asked to reset the password"
            : "Your administrator started a password reset";
        var minutes = (int)LinkLifetime.TotalMinutes;

        var text =
            $"Hello {user.FullName},\n\n{who} for your Voyager account {user.Email}.\n\n" +
            (link is null ? "" : $"Open this link to choose a new password:\n{link}\n\n") +
            $"Or, on the portal sign-in page, click \"Forgot password?\" > \"I already have a code\" and enter this code:\n{token}\n\n" +
            $"The link and code work once and expire in {minutes} minutes. " +
            "If you did not ask for this, ignore this email - your password stays the same.\n\nVoyager";

        var e = (string s) => WebUtility.HtmlEncode(s);
        var html =
            "<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1e293b;max-width:560px\">" +
            $"<p>Hello {e(user.FullName)},</p><p>{e(who)} for your Voyager account <b>{e(user.Email)}</b>.</p>" +
            (link is null ? "" :
                $"<p><a href=\"{e(link)}\" style=\"display:inline-block;background:#0284c7;color:#fff;padding:10px 18px;" +
                "border-radius:8px;text-decoration:none;font-weight:600\">Choose a new password</a></p>") +
            "<p>Or, on the portal sign-in page, click <i>Forgot password?</i> &gt; <i>I already have a code</i> and enter this code:</p>" +
            $"<p style=\"font-family:Consolas,monospace;font-size:16px;background:#f1f5f9;padding:8px 12px;border-radius:6px\">{e(token)}</p>" +
            $"<p style=\"color:#64748b\">The link and code work once and expire in {minutes} minutes. " +
            "If you did not ask for this, ignore this email - your password stays the same.</p><p>Voyager</p></div>";

        return email.SendAsync(user.Email, "Reset your Voyager password", text, html, ct);
    }

    /// <summary>Checks a reset code; on success sets the password, clears the code and signs out all sessions.</summary>
    public async Task<bool> ConfirmAsync(UserEntity user, string token, string newPassword, CancellationToken ct)
    {
        if (user.PasswordResetTokenHash is null || user.PasswordResetExpiresAt is null
            || user.PasswordResetExpiresAt < DateTimeOffset.UtcNow)
            return false;
        if (!SecurityHelpers.ConstantTimeEqualsHex(user.PasswordResetTokenHash, SecurityHelpers.Sha256Hex(token.Trim())))
            return false;

        await SetPasswordAsync(user, newPassword, disableMfa: false, ct);
        return true;
    }

    /// <summary>Sets a new password, invalidates any reset code and revokes every signed-in session of the user.</summary>
    public async Task SetPasswordAsync(UserEntity user, string newPassword, bool disableMfa, CancellationToken ct)
    {
        user.PasswordHash = SecurityHelpers.HashPassword(user, newPassword);
        user.PasswordResetTokenHash = null;
        user.PasswordResetExpiresAt = null;
        if (disableMfa)
        {
            user.MfaEnabled = false;
            user.MfaSecretBase32 = null;
            user.RecoveryCodesJson = "[]";
        }

        var now = DateTimeOffset.UtcNow;
        var sessions = await db.RefreshSessions.Where(s => s.UserId == user.Id && s.RevokedAt == null).ToListAsync(ct);
        foreach (var s in sessions) s.RevokedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public static string? ValidateNewPassword(string? password) =>
        string.IsNullOrWhiteSpace(password) || password.Length < MinPasswordLength
            ? $"New password must be at least {MinPasswordLength} characters."
            : password.Length > 256 ? "New password is too long." : null;
}
