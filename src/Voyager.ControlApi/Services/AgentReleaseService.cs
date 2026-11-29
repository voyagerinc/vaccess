using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class AgentReleaseService(
    VoyagerDbContext db,
    IWebHostEnvironment env,
    IOptions<VoyagerOptions> options)
{
    private readonly VoyagerOptions _options = options.Value;

    public async Task<AgentReleaseEntity> GetOrCreateCurrentAsync(CancellationToken ct = default)
    {
        var release = await db.AgentReleases.OrderByDescending(r => r.UpdatedAtUtc).FirstOrDefaultAsync(ct);
        if (release is not null) return release;

        release = new AgentReleaseEntity
        {
            Version = _options.LatestAgentVersion,
            MinimumSupportedVersion = "1.0.0",
            ReleaseNotes = "Voyager Remote Access Windows Agent (WireGuardNT + Cloud Relay + Auto-Update)",
            AutoUpdateEnabled = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedByEmail = "system@voyager.local"
        };
        db.AgentReleases.Add(release);
        await db.SaveChangesAsync(ct);
        return release;
    }

    public async Task<AgentReleaseDto> ToDtoAsync(AgentReleaseEntity release, string baseUrl, CancellationToken ct = default)
    {
        var cleanBase = baseUrl.TrimEnd('/');
        var packageUrl = string.IsNullOrWhiteSpace(release.PackageUrl)
            ? $"{cleanBase}/api/downloads/server-setup.zip"
            : release.PackageUrl;
        var desktopUrl = string.IsNullOrWhiteSpace(release.DesktopDownloadUrl)
            ? $"{cleanBase}/api/downloads/Voyager.Desktop.exe"
            : release.DesktopDownloadUrl;

        var sha256 = await ComputeServerPackageSha256Async(ct);

        return new AgentReleaseDto(
            release.Version,
            release.MinimumSupportedVersion,
            release.ReleaseNotes,
            packageUrl,
            desktopUrl,
            sha256,
            release.AutoUpdateEnabled,
            release.UpdatedAtUtc,
            release.UpdatedByEmail);
    }

    public async Task<string?> ComputeServerPackageSha256Async(CancellationToken ct = default)
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerRemoteAccess-win-x64.zip");
        if (!File.Exists(path)) return null;

        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
