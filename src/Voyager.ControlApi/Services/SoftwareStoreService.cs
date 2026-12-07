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

    /// <summary>One entry of a program's release history (stored next to the build as {file}.history.json).</summary>
    public sealed record ReleaseInfo(string Version, string Sha256, long SizeBytes, string? Notes, string PublishedBy, DateTimeOffset PublishedAt);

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

    /// <summary>Published builds, newest first. Builds published before history was kept appear as one entry.</summary>
    public async Task<List<ReleaseInfo>> HistoryAsync(string fileName, CancellationToken ct = default)
    {
        var path = Path.Combine(StoreDir, fileName + ".history.json");
        List<ReleaseInfo> list = [];
        if (File.Exists(path))
        {
            try { list = JsonSerializer.Deserialize<List<ReleaseInfo>>(await File.ReadAllTextAsync(path, ct), JsonOpts) ?? []; }
            catch (JsonException) { list = []; }
        }
        if (list.Count == 0)
        {
            var current = Path.Combine(StoreDir, fileName);
            var meta = File.Exists(current) ? await ReadMetadataAsync(current, ct) : null;
            if (meta?.Version is not null)
                list.Add(new ReleaseInfo(meta.Version, meta.Sha256, meta.SizeBytes, null, meta.UploadedBy, meta.UpdatedAt));
        }
        return list.OrderByDescending(r => r.PublishedAt).ToList();
    }

    /// <summary>
    /// Saves a new build. <paramref name="validate"/> runs on the uploaded file before it replaces the
    /// published one and returns an error message to reject it.
    /// </summary>
    public async Task<PackageInfo> SaveAsync(string fileName, Stream content, string? version, string uploadedBy, CancellationToken ct = default,
        string? notes = null, Func<string, string?>? validate = null)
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

        var problem = validate?.Invoke(temp);
        if (problem is not null)
        {
            File.Delete(temp);
            throw new InvalidOperationException(problem);
        }

        var history = await HistoryAsync(fileName, ct);
        File.Move(temp, target, overwrite: true);
        var meta = new Metadata(string.IsNullOrWhiteSpace(version) ? null : version.Trim(), sha, size, DateTimeOffset.UtcNow, uploadedBy);
        await File.WriteAllTextAsync(target + ".json", JsonSerializer.Serialize(meta, JsonOpts), ct);
        if (meta.Version is not null)
        {
            history.Insert(0, new ReleaseInfo(meta.Version, sha, size, string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(), uploadedBy, meta.UpdatedAt));
            await File.WriteAllTextAsync(target + ".history.json", JsonSerializer.Serialize(history.Take(50).ToList(), JsonOpts), ct);
        }
        return new PackageInfo(target, meta.Version, size, sha, meta.UpdatedAt);
    }

    /// <summary>
    /// The "ProductVersion" (else "FileVersion") string from a Windows EXE's version resource, or null when the
    /// EXE has none. Reads the raw bytes, so it works on Linux too.
    /// </summary>
    public static string? ReadExeVersion(string path)
    {
        var bytes = File.ReadAllBytes(path);
        foreach (var key in new[] { "ProductVersion", "FileVersion" })
        {
            var pattern = System.Text.Encoding.Unicode.GetBytes(key + "\0");
            var at = bytes.AsSpan().LastIndexOf(pattern);
            if (at < 0) continue;
            var i = at + pattern.Length;
            while (i + 1 < bytes.Length && bytes[i] == 0 && bytes[i + 1] == 0) i += 2;   // padding to the value
            var sb = new System.Text.StringBuilder();
            for (; i + 1 < bytes.Length && sb.Length < 40; i += 2)
            {
                var c = (char)(bytes[i] | (bytes[i + 1] << 8));
                if (c == '\0') break;
                sb.Append(c);
            }
            var value = sb.ToString().Trim();
            if (value.Length > 0) return value;
        }
        return null;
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
