using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Releases of the VPN server agent and client app. Each publish adds a row (release history); the newest row is the
/// current release. Versions only go up, and the packages served are the ones built on this server
/// (version = VoyagerClientVersion of this build).
/// </summary>
public sealed class AgentReleaseService(VoyagerDbContext db, IWebHostEnvironment env)
{
    public const string ServerPackageFile = "VoyagerRemoteAccess-win-x64.zip";
    public const string DesktopExeFile = "Voyager.Desktop.exe";
    /// <summary>Do not re-offer the same version to a device more often than this (failed update / rollback).</summary>
    public static readonly TimeSpan ReofferInterval = TimeSpan.FromMinutes(30);

    private static readonly Dictionary<string, (DateTime Stamp, long Size, string Hash)> HashCache = new();

    public string DownloadsDir => Path.Combine(env.ContentRootPath, "downloads");
    public string ServerPackagePath => Path.Combine(DownloadsDir, ServerPackageFile);
    public string DesktopExePath => Path.Combine(DownloadsDir, DesktopExeFile);

    /// <summary>Version of the packages built on this server, or null when they are not built (local development).</summary>
    public string? BuiltVersion => File.Exists(ServerPackagePath) ? VoyagerVersion.Current : null;

    public async Task<AgentReleaseEntity> GetOrCreateCurrentAsync(CancellationToken ct = default)
    {
        var release = await db.AgentReleases.OrderByDescending(r => r.UpdatedAtUtc).FirstOrDefaultAsync(ct);
        if (release is not null) return release;

        release = new AgentReleaseEntity
        {
            Version = VoyagerVersion.Current,
            MinimumSupportedVersion = "1.0.0",
            ReleaseNotes = "Voyager Remote Access server agent and client app.",
            AutoUpdateEnabled = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedByEmail = "system@voyager.local"
        };
        db.AgentReleases.Add(release);
        await db.SaveChangesAsync(ct);
        return release;
    }

    public async Task<List<AgentReleaseHistoryDto>> HistoryAsync(CancellationToken ct = default)
    {
        var rows = await db.AgentReleases.OrderByDescending(r => r.UpdatedAtUtc).Take(50).ToListAsync(ct);
        return rows.Select((r, i) => new AgentReleaseHistoryDto(r.Version, r.ReleaseNotes, r.AutoUpdateEnabled,
            r.UpdatedAtUtc, r.UpdatedByEmail, i == 0)).ToList();
    }

    public async Task<AgentReleaseDto> ToDtoAsync(AgentReleaseEntity release, string baseUrl, CancellationToken ct = default)
    {
        var cleanBase = baseUrl.TrimEnd('/');
        // The update package is served unmodified so its SHA-256 matches (server-setup.zip is rewritten per download).
        var packageUrl = string.IsNullOrWhiteSpace(release.PackageUrl)
            ? $"{cleanBase}/api/downloads/agent-update.zip"
            : release.PackageUrl;
        var desktopUrl = string.IsNullOrWhiteSpace(release.DesktopDownloadUrl)
            ? $"{cleanBase}/api/downloads/{DesktopExeFile}"
            : release.DesktopDownloadUrl;

        return new AgentReleaseDto(
            release.Version,
            release.MinimumSupportedVersion,
            release.ReleaseNotes,
            packageUrl,
            desktopUrl,
            await Sha256OfAsync(ServerPackagePath, ct),
            release.AutoUpdateEnabled,
            release.UpdatedAtUtc,
            release.UpdatedByEmail,
            await Sha256OfAsync(DesktopExePath, ct),
            BuiltVersion);
    }

    public Task<string?> ComputeServerPackageSha256Async(CancellationToken ct = default) => Sha256OfAsync(ServerPackagePath, ct);

    private static async Task<string?> Sha256OfAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        lock (HashCache)
        {
            if (HashCache.TryGetValue(path, out var c) && c.Stamp == info.LastWriteTimeUtc && c.Size == info.Length)
                return c.Hash;
        }

        await using var fs = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        lock (HashCache) HashCache[path] = (info.LastWriteTimeUtc, info.Length, hash);
        return hash;
    }

    /// <summary>Should this device be told to update now? Only to a higher version, and the same version at most
    /// once per <see cref="ReofferInterval"/> (so a failing update does not restart the service on every heartbeat).</summary>
    public static bool ShouldOffer(DeviceEntity device, AgentReleaseEntity release, DateTimeOffset now)
    {
        if (device.Status == DeviceStatus.Revoked) return false;
        if (!VoyagerVersion.IsNewer(release.Version, device.AgentVersion)) return false;
        if (!device.UpdateRequested && !release.AutoUpdateEnabled) return false;
        return !(string.Equals(device.UpdateOfferedVersion, release.Version, StringComparison.OrdinalIgnoreCase)
                 && device.UpdateOfferedAt is { } at && now - at < ReofferInterval);
    }
}
