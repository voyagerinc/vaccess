using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Stores licensed software builds (currently the RemoteApp Server Manager EXE) uploaded by platform admins.
/// Uploaded builds live in Voyager:SoftwareStorePath (persistent volume); a build shipped inside the
/// container under downloads/ is used as a fallback.
/// </summary>
public sealed class SoftwareStoreService(IWebHostEnvironment env, IOptions<VoyagerOptions> options)
{
    public const string RemoteAppServerManager = "Voyager_RemoteApp_Server_Manager.exe";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public sealed record PackageInfo(string FilePath, string? Version, long SizeBytes, string Sha256, DateTimeOffset UpdatedAt);

    private sealed record Metadata(string? Version, string Sha256, long SizeBytes, DateTimeOffset UpdatedAt, string UploadedBy);

    private string StoreDir => string.IsNullOrWhiteSpace(options.Value.SoftwareStorePath)
        ? Path.Combine(env.ContentRootPath, "App_Data", "software")
        : options.Value.SoftwareStorePath!;

    public async Task<PackageInfo?> GetAsync(string fileName, CancellationToken ct = default)
    {
        var uploaded = Path.Combine(StoreDir, fileName);
        if (File.Exists(uploaded))
        {
            var meta = await ReadMetadataAsync(uploaded, ct);
            var fi = new FileInfo(uploaded);
            if (meta is not null && meta.SizeBytes == fi.Length)
                return new PackageInfo(uploaded, meta.Version, fi.Length, meta.Sha256, meta.UpdatedAt);

            return new PackageInfo(uploaded, meta?.Version, fi.Length, await HashFileAsync(uploaded, ct), fi.LastWriteTimeUtc);
        }

        var bundled = Path.Combine(env.ContentRootPath, "downloads", fileName);
        if (File.Exists(bundled))
        {
            var fi = new FileInfo(bundled);
            return new PackageInfo(bundled, null, fi.Length, await HashFileAsync(bundled, ct), fi.LastWriteTimeUtc);
        }

        return null;
    }

    public async Task<PackageInfo> SaveAsync(string fileName, Stream content, string? version, string uploadedBy, CancellationToken ct = default)
    {
        Directory.CreateDirectory(StoreDir);
        var target = Path.Combine(StoreDir, fileName);
        var temp = target + ".uploading";

        string sha;
        long size;
        await using (var fs = File.Create(temp))
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            size = fs.Length;
            sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        File.Move(temp, target, overwrite: true);
        var meta = new Metadata(string.IsNullOrWhiteSpace(version) ? null : version.Trim(), sha, size, DateTimeOffset.UtcNow, uploadedBy);
        await File.WriteAllTextAsync(target + ".json", JsonSerializer.Serialize(meta, JsonOpts), ct);
        return new PackageInfo(target, meta.Version, size, sha, meta.UpdatedAt);
    }

    private static async Task<Metadata?> ReadMetadataAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath + ".json", ct);
            return JsonSerializer.Deserialize<Metadata>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}
