using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/downloads")]
public sealed class DownloadsController(
    IWebHostEnvironment env,
    SoftwareStoreService softwareStore,
    RemoteAppLicenseService remoteAppLicenses,
    PlatformAdminService platformAdmins,
    AuditService auditService,
    Microsoft.Extensions.Options.IOptions<VoyagerOptions> options) : ControllerBase
{
    private const long MaxSoftwareUploadBytes = 300L * 1024 * 1024;

    /// <summary>Availability / checksum of the licensed RemoteApp Server Manager and whether this admin may download it.</summary>
    [HttpGet("remoteapp-server-manager/info")]
    [Authorize]
    public async Task<ActionResult<SoftwarePackageDto>> GetRemoteAppServerManagerInfo(CancellationToken ct)
    {
        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        var (allowed, reason) = await CanDownloadLicensedSoftwareAsync(ct);
        return Ok(new SoftwarePackageDto(
            SoftwareStoreService.RemoteAppServerManager,
            pkg is not null,
            pkg?.Version,
            pkg?.SizeBytes ?? 0,
            pkg?.Sha256,
            pkg?.UpdatedAt,
            allowed && pkg is not null,
            pkg is null ? "The software has not been published yet. Please contact Voyager." : reason));
    }

    /// <summary>Licensed download: company administrators with a valid (non-expired) license only.</summary>
    [HttpGet("remoteapp-server-manager")]
    [Authorize]
    public async Task<IActionResult> DownloadRemoteAppServerManager(CancellationToken ct)
    {
        var (allowed, reason) = await CanDownloadLicensedSoftwareAsync(ct);
        if (!allowed) return StatusCode(StatusCodes.Status403Forbidden, new { error = reason });

        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        if (pkg is null)
            return NotFound(new { error = "The RemoteApp Server Manager has not been published yet. Please contact Voyager." });

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "SoftwareDownloaded", "Software", SoftwareStoreService.RemoteAppServerManager,
            "Success", HttpContext.GetClientIp(), $"Downloaded RemoteApp Server Manager {pkg.Version ?? ""} (sha256 {pkg.Sha256[..12]}...).", ct);

        Response.Headers["X-Content-SHA256"] = pkg.Sha256;
        return PhysicalFile(pkg.FilePath, "application/octet-stream", SoftwareStoreService.RemoteAppServerManager);
    }

    /// <summary>
    /// Publishes a new build of the RemoteApp Server Manager EXE (multipart field "file").
    /// Callers: a platform admin from the portal, or the GitHub Actions build with header X-Voyager-Release-Token.
    /// A version that is not newer than the published one returns 409, so CI runs without a version bump are skipped.
    /// </summary>
    [HttpPost("remoteapp-server-manager")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxSoftwareUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxSoftwareUploadBytes)]
    public async Task<ActionResult<SoftwarePackageDto>> UploadRemoteAppServerManager(
        IFormFile? file,
        [FromForm] string? version,
        [FromForm] string? notes,
        CancellationToken ct)
    {
        Guid auditOrgId;
        string publisher;
        if (Request.Headers.TryGetValue(ReleaseTokenHeader, out var presented))
        {
            if (!IsValidReleaseToken(presented.ToString()))
                return Unauthorized(new { error = "Invalid or disabled release token." });
            auditOrgId = await platformAdmins.GetVendorOrganizationIdAsync(ct) ?? Guid.Empty;
            publisher = "GitHub Actions";
        }
        else
        {
            if (User.Identity?.IsAuthenticated != true) return Unauthorized();
            if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
            auditOrgId = User.GetOrgId();
            publisher = User.GetEmail();
        }

        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Choose the Voyager_RemoteApp_Server_Manager.exe file to upload." });

        // Every published build needs a new, higher version number: servers compare it to decide to update.
        if (!Voyager.Shared.VoyagerVersion.IsValid(version))
            return BadRequest(new { error = "Enter the build's version number, for example 1.3.0." });
        version = Voyager.Shared.VoyagerVersion.Normalize(version!);
        var current = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        if (current?.Version is not null && !Voyager.Shared.VoyagerVersion.IsNewer(version, current.Version))
            return Conflict(new { error = $"Version {version} is not newer than the published {current.Version}. Raise APP_VERSION in voyager_license.py, rebuild, and upload again." });

        await using (var probe = file.OpenReadStream())
        {
            var mz = new byte[2];
            if (await probe.ReadAsync(mz, ct) != 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z')
                return BadRequest(new { error = "The uploaded file is not a Windows executable (.exe)." });
        }

        await using var stream = file.OpenReadStream();
        SoftwareStoreService.PackageInfo pkg;
        try
        {
            pkg = await softwareStore.SaveAsync(SoftwareStoreService.RemoteAppServerManager, stream, version, publisher, ct, notes,
                validate: path =>
                {
                    // A build that reports a different version than published would be offered the update forever.
                    var built = SoftwareStoreService.ReadExeVersion(path);
                    if (built is null || !Voyager.Shared.VoyagerVersion.IsValid(built)) return null;
                    return Voyager.Shared.VoyagerVersion.Normalize(built) == version
                        ? null
                        : $"This EXE is version {Voyager.Shared.VoyagerVersion.Normalize(built)}, not {version}. Enter {Voyager.Shared.VoyagerVersion.Normalize(built)} or upload the right build.";
                });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        await auditService.LogAuditAsync(
            auditOrgId, publisher, "SoftwarePublished", "Software", SoftwareStoreService.RemoteAppServerManager,
            "Success", HttpContext.GetClientIp(), $"Published RemoteApp Server Manager {pkg.Version ?? ""} ({pkg.SizeBytes} bytes, sha256 {pkg.Sha256}).", ct);

        return Ok(new SoftwarePackageDto(SoftwareStoreService.RemoteAppServerManager, true, pkg.Version, pkg.SizeBytes, pkg.Sha256, pkg.UpdatedAt, true, null));
    }

    /// <summary>Recently published Server Manager versions (newest first). Uploader shown to Voyager admins only.</summary>
    [HttpGet("remoteapp-server-manager/history")]
    [Authorize]
    public async Task<ActionResult<List<SoftwareReleaseDto>>> GetRemoteAppServerManagerHistory(CancellationToken ct)
    {
        var vendor = await platformAdmins.IsPlatformAdminAsync(User, ct);
        if (!vendor && !User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var history = await softwareStore.HistoryAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        return Ok(history.Take(20).Select(r => new SoftwareReleaseDto(
            r.Version, r.PublishedAt, r.SizeBytes, r.Sha256, r.Notes, vendor ? r.PublishedBy : null)).ToList());
    }

    private const string ReleaseTokenHeader = "X-Voyager-Release-Token";

    private bool IsValidReleaseToken(string presented)
    {
        var expected = options.Value.ReleaseUploadToken;
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < 32 || string.IsNullOrEmpty(presented)) return false;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
    }

    private async Task<(bool Allowed, string? Reason)> CanDownloadLicensedSoftwareAsync(CancellationToken ct)
    {
        if (await platformAdmins.IsPlatformAdminAsync(User, ct)) return (true, null);
        if (!User.GetOrgRole().IsAdminOrOwner())
            return (false, "Only company administrators can download the RemoteApp Server Manager.");

        var (usable, reason, _) = await remoteAppLicenses.CheckOrganizationAsync(User.GetOrgId(), ct);
        return (usable, reason);
    }

    /// <summary>
    /// Downloads the Target Server / Office PC installer bundle (.zip) containing
    /// Install-VoyagerServer.cmd, Voyager.Agent.exe, and pre-filled enrollment config when token is provided.
    /// </summary>
    [HttpGet("server-setup.zip")]
    [HttpGet("windows-agent.zip")]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadServerSetup([FromQuery] string? token = null, CancellationToken ct = default)
    {
        var baseZipPath = Path.Combine(env.ContentRootPath, "downloads", "VoyagerRemoteAccess-win-x64.zip");
        if (!System.IO.File.Exists(baseZipPath))
        {
            return NotFound(new
            {
                error = "Windows server package is not built in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Replace("\r", "").Replace("\n", "").Trim();

        var ms = new MemoryStream();
        await using (var fs = System.IO.File.OpenRead(baseZipPath))
        {
            await fs.CopyToAsync(ms, ct);
        }

        ms.Position = 0;
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            archive.GetEntry("voyager-install.env")?.Delete();
            var entry = archive.CreateEntry("voyager-install.env", CompressionLevel.Fastest);
            await using var writer = new StreamWriter(entry.Open(), Encoding.ASCII);
            await writer.WriteAsync($"API_URL={baseUrl}\r\nENROLL_TOKEN={cleanToken}\r\n");
        }

        ms.Position = 0;
        return File(ms, "application/zip", "VoyagerServerSetup.zip");
    }

    /// <summary>Unmodified server agent package used by agent self-updates (its SHA-256 is in the release manifest).</summary>
    [HttpGet("agent-update.zip")]
    [AllowAnonymous]
    public IActionResult DownloadAgentUpdate()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", AgentReleaseService.ServerPackageFile);
        if (!System.IO.File.Exists(path))
            return NotFound(new { error = "The server agent package is not built on this server. Deploy via Docker (deploy/Dockerfile.api)." });
        return PhysicalFile(path, "application/zip", $"VoyagerRemoteAccess-{Voyager.Shared.VoyagerVersion.Current}.zip");
    }

    /// <summary>Uninstaller for Voyager Remote Access (VPN agent + client app) and the RDP Server Manager.</summary>
    [HttpGet("uninstaller.zip")]
    [AllowAnonymous]
    public IActionResult DownloadUninstaller()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerUninstaller.zip");
        if (!System.IO.File.Exists(path))
            return NotFound(new { error = "The uninstaller is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)." });
        return PhysicalFile(path, "application/zip", "VoyagerUninstaller.zip");
    }

    /// <summary>
    /// Direct download of the standalone Windows Laptop / Remote Client executable.
    /// </summary>
    [HttpGet("Voyager.Desktop.exe")]
    [AllowAnonymous]
    public IActionResult DownloadDesktopExe()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "Voyager.Desktop.exe");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Voyager.Desktop.exe is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        return PhysicalFile(path, "application/octet-stream", "Voyager.Desktop.exe");
    }

    /// <summary>
    /// Zip download of the Remote Laptop / Client software.
    /// </summary>
    [HttpGet("remote-client.zip")]
    [HttpGet("windows-desktop.zip")]
    [AllowAnonymous]
    public IActionResult DownloadDesktopClient()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerDesktop-win-x64.zip");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Desktop client zip is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        return PhysicalFile(path, "application/zip", "VoyagerRemoteClient.zip");
    }

    /// <summary>
    /// PowerShell bootstrap script for automated / unattended enrollment.
    /// </summary>
    [HttpGet("install.ps1")]
    [AllowAnonymous]
    public ContentResult GetBootstrapInstallScript([FromQuery] string? token = null)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Trim();

        var script = $$"""
$ErrorActionPreference = 'Stop'
$ApiUrl = '{{baseUrl}}'
$EnrollToken = '{{cleanToken}}'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Please run this command in an elevated Administrator PowerShell prompt."
}

if ([string]::IsNullOrWhiteSpace($EnrollToken)) {
    $EnrollToken = Read-Host 'Enter your Voyager Enrollment Token'
}

$agentExe = Join-Path "$env:ProgramFiles\VoyagerRemoteAccess\agent" 'Voyager.Agent.exe'
if (-not (Test-Path $agentExe)) {
    $stageDir = Join-Path $env:TEMP ("voyager-setup-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $zipPath = Join-Path $stageDir 'VoyagerServerSetup.zip'

    Invoke-WebRequest -Uri "$ApiUrl/api/downloads/server-setup.zip?token=$([uri]::EscapeDataString($EnrollToken))" -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $stageDir -Force

    $installerScript = Join-Path $stageDir 'installer\Install-VoyagerAgent.ps1'
    & $installerScript -SourcePublishDir (Join-Path $stageDir 'publish') -ControlApiUrl $ApiUrl -EnrollmentToken $EnrollToken
    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
}
else {
    & $agentExe --enroll $EnrollToken --api $ApiUrl
    Restart-Service -Name 'VoyagerRemoteAgent' -ErrorAction SilentlyContinue
}
""";

        return Content(script, "text/plain; charset=utf-8");
    }
}
