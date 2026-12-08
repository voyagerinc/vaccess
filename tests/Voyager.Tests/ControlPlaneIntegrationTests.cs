using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Services;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;
using Xunit;

namespace Voyager.Tests;

/// <summary>Captures outgoing email instead of using SMTP.</summary>
public sealed class CapturingEmailService() : EmailService(Options.Create(new VoyagerOptions()), NullLogger<EmailService>.Instance)
{
    public List<(string To, string Subject, string Text)> Sent { get; } = [];
    public override bool IsConfigured => true;

    public override Task<bool> SendAsync(string to, string subject, string textBody, string htmlBody, CancellationToken ct)
    {
        lock (Sent) Sent.Add((to, subject, textBody));
        return Task.FromResult(true);
    }

    public List<(string To, string Subject, string Text)> To(string email)
    {
        lock (Sent) return Sent.Where(m => string.Equals(m.To, email, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}

public sealed class VoyagerApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string PlatformAdminEmail = "vendor-admin@voyager.test";
    public CapturingEmailService Email { get; } = new();
    public const string ReleaseToken = "test-release-token-0123456789abcdef0123456789";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voyager_test_{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Sqlite"] = $"Data Source={_dbPath}",
                ["ConnectionStrings:Postgres"] = "",
                ["Voyager:SeedDemoData"] = "false",
                ["Voyager:AuthRateLimitPerMinute"] = "1000",
                ["Voyager:PlatformAdminEmails:0"] = PlatformAdminEmail,
                ["Voyager:PortalUrl"] = "https://portal.voyager.test",
                ["Voyager:ReleaseUploadToken"] = ReleaseToken,
                ["Voyager:SoftwareStorePath"] = Path.Combine(Path.GetTempPath(), $"voyager_sw_{Guid.NewGuid():N}")
            });
        });
        builder.ConfigureTestServices(services => services.AddSingleton<EmailService>(Email));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public new Task DisposeAsync()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        return Task.CompletedTask;
    }
}

public sealed class ControlPlaneIntegrationTests(VoyagerApiFactory factory) : IClassFixture<VoyagerApiFactory>
{
    [Fact]
    public async Task FullMvpLifecycle_EnrollApprovePolicyConnectRevokeAndAudit()
    {
        var client = factory.CreateClient();

        // 1. Register Organization + Owner
        var regResp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"owner_{Guid.NewGuid():N}@acme.test",
            "StrongPass!2026",
            "Alice Owner",
            "Acme Logistics"));
        regResp.EnsureSuccessStatusCode();
        var ownerAuth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(ownerAuth?.AccessToken);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerAuth!.AccessToken);

        // 2. Enroll Server (unauthenticated with non-auto-approve token -> Pending)
        var tokenResp = await client.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("Manual Approval Servers", AutoApprove: false, MaxUses: 5, ExpiresInHours: 24));
        tokenResp.EnsureSuccessStatusCode();
        var enrollTok = await tokenResp.Content.ReadFromJsonAsync<EnrollmentTokenDto>();
        Assert.NotNull(enrollTok);

        var srvKeys = WireGuardKeyPair.Generate();
        var srvEnrollResp = await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "ACME-RDS-01",
            "Acme ERP Server",
            "Windows Server 2022",
            "1.0.0",
            "HW-SRV-001",
            srvKeys.PublicKeyBase64,
            enrollTok!.Token,
            null,
            ["finance", "erp"]));
        srvEnrollResp.EnsureSuccessStatusCode();
        var srvEnrolled = await srvEnrollResp.Content.ReadFromJsonAsync<DeviceEnrollResponse>();
        Assert.Equal(DeviceStatus.Pending, srvEnrolled!.Status);
        Assert.StartsWith("100.64.", srvEnrolled.PrivateOverlayIp);

        // 3. Duplicate enrollment detection returns same DeviceId & IP
        var dupResp = await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "ACME-RDS-01",
            "Acme ERP Server",
            "Windows Server 2022",
            "1.0.0",
            "HW-SRV-001",
            srvKeys.PublicKeyBase64,
            enrollTok.Token));
        dupResp.EnsureSuccessStatusCode();
        var dupEnrolled = await dupResp.Content.ReadFromJsonAsync<DeviceEnrollResponse>();
        Assert.Equal(srvEnrolled.DeviceId, dupEnrolled!.DeviceId);
        Assert.Equal(srvEnrolled.PrivateOverlayIp, dupEnrolled.PrivateOverlayIp);

        // 4. Unapproved Pending device CANNOT be connected to
        var blockedPending = await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId));
        blockedPending.EnsureSuccessStatusCode();
        var blockedPendingRes = await blockedPending.Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.False(blockedPendingRes!.Authorized);
        Assert.Contains("pending", blockedPendingRes.DenialReason!, StringComparison.OrdinalIgnoreCase);

        // 5. Approve server & send heartbeat -> Online, then Owner can connect via Relay fallback
        var approveResp = await client.PostAsync($"/api/devices/{srvEnrolled.DeviceId}/approve", null);
        approveResp.EnsureSuccessStatusCode();

        var hbResp = await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            srvEnrolled.DeviceId, dupEnrolled.DeviceSecret, "1.0.0", "Windows Server 2022",
            null, "192.168.1.20:51820", "Symmetric NAT", ConnectionType.Relay, 22));
        hbResp.EnsureSuccessStatusCode();
        var hb = await hbResp.Content.ReadFromJsonAsync<DeviceHeartbeatResponse>();
        Assert.Equal(DeviceStatus.Online, hb!.Status);

        var okConnectResp = await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId));
        var okConnect = await okConnectResp.Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.True(okConnect!.Authorized);
        Assert.Equal(ConnectionType.Relay, okConnect.RecommendedPath);
        Assert.False(string.IsNullOrWhiteSpace(okConnect.RelayToken));
        Assert.Equal(srvEnrolled.PrivateOverlayIp, okConnect.TargetDevice!.PrivateOverlayIp);

        // 6. Standard User RBAC + Access Policy check
        var userEmail = $"staff_{Guid.NewGuid():N}@acme.test";
        var inviteResp = await client.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(userEmail, "Bob Staff", OrganizationRole.StandardUser, "StaffPass!2026"));
        inviteResp.EnsureSuccessStatusCode();
        var member = await inviteResp.Content.ReadFromJsonAsync<MemberDto>();

        var staffClient = factory.CreateClient();
        var staffLogin = await staffClient.PostAsJsonAsync("/api/auth/login", new LoginRequest(userEmail, "StaffPass!2026"));
        var staffAuth = await staffLogin.Content.ReadFromJsonAsync<AuthResponse>();
        staffClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staffAuth!.AccessToken);

        // Denied before policy
        var deniedConn = await (await staffClient.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.False(deniedConn!.Authorized);

        // Create Access Policy allowing Bob Staff -> tag "erp"
        var policyResp = await client.PostAsJsonAsync("/api/policies", new UpsertAccessPolicyRequest(
            "Staff ERP Access", "Allows Bob RDP to ERP servers", true, [member!.UserId], [], ["erp"], true));
        policyResp.EnsureSuccessStatusCode();

        var allowedConn = await (await staffClient.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.True(allowedConn!.Authorized);
        Assert.Equal("StaffPass!2026", member.InitialPassword); // password the admin chose, echoed once

        // 6b. Admin adds a user with an auto-generated password and access to all servers:
        // the user signs in on the client app and can connect immediately (no manual policy).
        var autoEmail = $"auto_{Guid.NewGuid():N}@acme.test";
        var autoMember = await (await client.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(autoEmail, "Auto User", OrganizationRole.StandardUser, null, GrantAllServers: true)))
            .Content.ReadFromJsonAsync<MemberDto>();
        Assert.False(autoMember!.ExistingAccount);
        Assert.StartsWith("Voy-", autoMember.InitialPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new LoginRequest(autoEmail, "VoyagerTemp!2026"))).StatusCode);

        var autoClient = factory.CreateClient();
        var autoAuth = await (await autoClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(autoEmail, autoMember.InitialPassword!))).Content.ReadFromJsonAsync<AuthResponse>();
        autoClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", autoAuth!.AccessToken);
        var autoConn = await (await autoClient.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.True(autoConn!.Authorized);

        // 7. Revoke device -> connection denied & heartbeat reports Revoked
        var revokeResp = await client.PostAsync($"/api/devices/{srvEnrolled.DeviceId}/revoke", null);
        revokeResp.EnsureSuccessStatusCode();

        var afterRevokeConn = await (await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.Empty, srvEnrolled.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.False(afterRevokeConn!.Authorized);

        // 8. License activation & Redacted Diagnostics Export
        var licResp = await client.PostAsJsonAsync("/api/licenses/activate", new ActivateLicenseRequest("VOY-BIZ-TEST-9999"));
        licResp.EnsureSuccessStatusCode();
        var lic = await licResp.Content.ReadFromJsonAsync<LicenseDto>();
        Assert.Equal(LicensePlan.Business, lic!.Plan);
        Assert.Equal(100, lic.DeviceLimit);

        var diagResp = await client.GetAsync("/api/audit/diagnostics-export");
        diagResp.EnsureSuccessStatusCode();
        var diag = await diagResp.Content.ReadFromJsonAsync<RedactedDiagnosticsBundle>();
        Assert.NotNull(diag);
        Assert.All(diag!.RecentAuditEvents, a => Assert.Equal("[REDACTED-ACTOR]", a.ActorEmail));
    }

    [Fact]
    public async Task MfaChallenge_RequiresValidTotpCodeWhenEnabled()
    {
        var client = factory.CreateClient();
        var email = $"mfa_{Guid.NewGuid():N}@acme.test";

        var reg = await (await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "MfaPass!2026", "MFA Admin", "MFA Org"))).Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg!.AccessToken);

        var setup = await (await client.PostAsync("/api/auth/mfa/setup", null)).Content.ReadFromJsonAsync<MfaSetupResponse>();
        var validCode = TotpHelper.ComputeCode(setup!.SecretBase32);

        var verify = await client.PostAsJsonAsync("/api/auth/mfa/verify", new MfaVerifyRequest(validCode));
        verify.EnsureSuccessStatusCode();

        // Login without code -> RequiresMfa = true
        var challenge = await (await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, "MfaPass!2026"))).Content.ReadFromJsonAsync<AuthResponse>();
        Assert.True(challenge!.RequiresMfa);
        Assert.Null(challenge.AccessToken);

        // Login with wrong code -> 401
        var badLogin = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, "MfaPass!2026", "000000"));
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        // Login with valid TOTP -> succeeds
        var goodLogin = await (await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, "MfaPass!2026", TotpHelper.ComputeCode(setup.SecretBase32)))).Content.ReadFromJsonAsync<AuthResponse>();
        Assert.False(goodLogin!.RequiresMfa);
        Assert.False(string.IsNullOrWhiteSpace(goodLogin.AccessToken));
    }

    [Fact]
    public async Task CustomerLicenseGeneration_RedeemAndRevokeLifecycle()
    {
        var vendorClient = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendorClient);

        // Generate a custom 42-device Business license for a customer
        var genResp = await vendorClient.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Contoso Manufacturing",
            "it@contoso.test",
            LicensePlan.Business,
            42,
            365,
            72,
            false));
        genResp.EnsureSuccessStatusCode();
        var issued = await genResp.Content.ReadFromJsonAsync<IssuedLicenseDto>();
        Assert.NotNull(issued);
        Assert.StartsWith("VOY-BIZ-", issued!.LicenseKey);
        Assert.Equal("Available", issued.Status);

        // Customer registers their org and activates the generated key
        var customerClient = factory.CreateClient();
        var custReg = await (await customerClient.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"it_{Guid.NewGuid():N}@contoso.test", "CustPass!2026", "Contoso IT", "Contoso Mfg"))).Content.ReadFromJsonAsync<AuthResponse>();
        customerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", custReg!.AccessToken);

        var actResp = await customerClient.PostAsJsonAsync("/api/licenses/activate", new ActivateLicenseRequest(issued.LicenseKey));
        actResp.EnsureSuccessStatusCode();
        var activeLic = await actResp.Content.ReadFromJsonAsync<LicenseDto>();
        Assert.Equal(LicensePlan.Business, activeLic!.Plan);
        Assert.Equal(42, activeLic.DeviceLimit);

        // Another organization cannot reuse the same key
        var thirdClient = factory.CreateClient();
        var thirdReg = await (await thirdClient.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"other_{Guid.NewGuid():N}@other.test", "OtherPass!2026", "Other IT", "Other Co"))).Content.ReadFromJsonAsync<AuthResponse>();
        thirdClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", thirdReg!.AccessToken);
        var reuseResp = await thirdClient.PostAsJsonAsync("/api/licenses/activate", new ActivateLicenseRequest(issued.LicenseKey));
        Assert.Equal(HttpStatusCode.BadRequest, reuseResp.StatusCode);

        // Vendor revokes license -> customer's license becomes Suspended
        var revokeResp = await vendorClient.PostAsync($"/api/licenses/issued/{issued.Id}/revoke", null);
        revokeResp.EnsureSuccessStatusCode();

        var afterRevokeLic = await customerClient.GetFromJsonAsync<LicenseDto>("/api/licenses/current");
        Assert.Equal(LicenseStatus.Suspended, afterRevokeLic!.Status);
    }

    private static async Task SignInAsPlatformAdminAsync(HttpClient client)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(VoyagerApiFactory.PlatformAdminEmail, "VendorPass!2026", "Voyager Vendor", "Voyager Cloud"));
        if (resp.StatusCode == HttpStatusCode.Conflict)
            resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(VoyagerApiFactory.PlatformAdminEmail, "VendorPass!2026", null));
        resp.EnsureSuccessStatusCode();
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
    }

    /// <summary>
    /// Publishes a fake Server Manager build with the next free version (tests share one software store and
    /// every publish must be newer). Versions start at 2.0.0 so they are newer than the 1.x the test servers run.
    /// </summary>
    private static async Task<string> PublishNextServerManagerAsync(HttpClient vendor, string? notes = null)
    {
        var info = await vendor.GetFromJsonAsync<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info");
        var next = info?.Version is { } v && Version.TryParse(v, out var cur) && cur.Major >= 2
            ? $"{cur.Major}.{cur.Minor}.{cur.Build + 1}"
            : "2.0.0";
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.ASCII.GetBytes($"MZ-update-{next}")), "file", "Voyager_RemoteApp_Server_Manager.exe");
        form.Add(new StringContent(next), "version");
        if (notes is not null) form.Add(new StringContent(notes), "notes");
        (await vendor.PostAsync("/api/downloads/remoteapp-server-manager", form)).EnsureSuccessStatusCode();
        return next;
    }

    [Fact]
    public async Task RemoteAppServerManager_LicenseProvisionActivateValidateAndRevoke()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var caps = await vendor.GetFromJsonAsync<LicenseCapabilitiesDto>("/api/licenses/capabilities");
        Assert.True(caps!.IsPlatformAdmin);

        // Vendor publishes the EXE build
        var published = await PublishNextServerManagerAsync(vendor);

        // Vendor creates a 2-server, 30-day RDP license and the company admin account in one step
        var adminEmail = $"admin_{Guid.NewGuid():N}@company.test";
        var gen = await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Sharma Traders", adminEmail, LicensePlan.SmallBusiness, 2, 30, 72, false, null,
            CreateCompanyAccount: true, Product: LicenseProduct.RemoteAppRdp));
        gen.EnsureSuccessStatusCode();
        var issued = await gen.Content.ReadFromJsonAsync<IssuedLicenseDto>();
        Assert.Equal("Redeemed", issued!.Status);
        Assert.StartsWith("VOY-RDP-", issued.LicenseKey);
        Assert.Equal(LicenseProduct.RemoteAppRdp, issued.Product);
        Assert.False(string.IsNullOrWhiteSpace(issued.InitialAdminPassword));
        var password = issued.InitialAdminPassword!;

        // Company admin logs into the portal and downloads the software
        var company = factory.CreateClient();
        var login = await (await company.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(adminEmail, password, null))).Content.ReadFromJsonAsync<AuthResponse>();
        company.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        // RDP and VPN licenses are separate: an RDP-only company has no VPN license (no VPN trial)
        var vpnLic = await company.GetFromJsonAsync<LicenseDto>("/api/licenses/current");
        Assert.Equal(LicensePlan.FreeTrial, vpnLic!.Plan);
        Assert.Equal("NO-VPN-LICENSE", vpnLic.MaskedKey);
        Assert.Equal(LicenseStatus.Expired, vpnLic.Status);
        Assert.Equal(0, vpnLic.DeviceLimit);
        var rdpOnlyTok = await (await company.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("RDP only", AutoApprove: true, MaxUses: 1, ExpiresInHours: 1)))
            .Content.ReadFromJsonAsync<EnrollmentTokenDto>();
        var vpnEnroll = await company.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "RDP-ONLY-01", "No VPN", "Windows Server 2022", "1.0.0", $"HW-{Guid.NewGuid():N}",
            WireGuardKeyPair.Generate().PublicKeyBase64, rdpOnlyTok!.Token, null, []));
        Assert.Equal(HttpStatusCode.PaymentRequired, vpnEnroll.StatusCode);
        Assert.Contains("no VPN license", await vpnEnroll.Content.ReadAsStringAsync());
        var rdpLic = await company.GetFromJsonAsync<RemoteAppLicenseDto>("/api/remoteapp/license");
        Assert.True(rdpLic!.HasLicense);
        Assert.Equal("Active", rdpLic.Status);
        Assert.Equal(2, rdpLic.ServerLimit);

        var companyCaps = await company.GetFromJsonAsync<LicenseCapabilitiesDto>("/api/licenses/capabilities");
        Assert.False(companyCaps!.IsPlatformAdmin);
        var forbiddenGen = await company.PostAsJsonAsync("/api/licenses/generate",
            new GenerateLicenseRequest("Self", "self@x.test", LicensePlan.Business, 999, 3650));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenGen.StatusCode);

        var info = await company.GetFromJsonAsync<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info");
        Assert.True(info!.DownloadAllowed);
        Assert.Equal(published, info.Version);
        var dl = await company.GetAsync("/api/downloads/remoteapp-server-manager");
        dl.EnsureSuccessStatusCode();
        Assert.Equal($"MZ-update-{published}", await dl.Content.ReadAsStringAsync());

        // A company with only a VPN license cannot download the RDP software
        var vpnEmail = $"vpn_{Guid.NewGuid():N}@company.test";
        var vpnIssued = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "VPN Only Co", vpnEmail, LicensePlan.Business, 50, 365, 72, false, null, CreateCompanyAccount: true)))
            .Content.ReadFromJsonAsync<IssuedLicenseDto>();
        Assert.StartsWith("VOY-BIZ-", vpnIssued!.LicenseKey);
        var vpnCompany = factory.CreateClient();
        var vpnLogin = await (await vpnCompany.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(vpnEmail, vpnIssued.InitialAdminPassword!, null))).Content.ReadFromJsonAsync<AuthResponse>();
        vpnCompany.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", vpnLogin!.AccessToken);
        Assert.Equal(LicensePlan.Business, (await vpnCompany.GetFromJsonAsync<LicenseDto>("/api/licenses/current"))!.Plan);
        Assert.False((await vpnCompany.GetFromJsonAsync<RemoteAppLicenseDto>("/api/remoteapp/license"))!.HasLicense);
        Assert.Equal(HttpStatusCode.Forbidden, (await vpnCompany.GetAsync("/api/downloads/remoteapp-server-manager")).StatusCode);

        // A self-registered trial company cannot download it
        var trial = factory.CreateClient();
        var trialAuth = await (await trial.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"trial_{Guid.NewGuid():N}@x.test", "TrialPass!2026", "Trial", "Trial Co"))).Content.ReadFromJsonAsync<AuthResponse>();
        trial.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", trialAuth!.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await trial.GetAsync("/api/downloads/remoteapp-server-manager")).StatusCode);

        // Server Manager on the Windows server: admin signs in -> activation + signed license
        var server = factory.CreateClient();
        var machineA = new string('a', 64);
        var machineB = new string('b', 64);
        var wrongPw = await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, "wrong-password", null, machineA, "RDS-01", "1.1.0"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPw.StatusCode);

        var act = await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, password, null, machineA, "RDS-01", "1.1.0"));
        act.EnsureSuccessStatusCode();
        var activation = await act.Content.ReadFromJsonAsync<RemoteAppActivateResponse>();
        Assert.True(VerifyLicenseSignature(activation!.PublicKey, activation.License));
        using (var doc = JsonDocument.Parse(Convert.FromBase64String(activation.License.Payload)))
        {
            Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("Sharma Traders", doc.RootElement.GetProperty("organizationName").GetString());
            var expires = doc.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
            Assert.InRange((expires - DateTimeOffset.UtcNow).TotalDays, 29.9, 30.1);
        }

        // Tampered payload fails verification
        var tampered = activation.License with { Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")) };
        Assert.False(VerifyLicenseSignature(activation.PublicKey, tampered));

        // Validate with the activation secret; wrong machine id is rejected
        (await server.PostAsJsonAsync("/api/remoteapp/validate",
            new RemoteAppValidateRequest(activation.ActivationId, activation.ActivationSecret, machineA, "1.1.0"))).EnsureSuccessStatusCode();
        var wrongMachine = await server.PostAsJsonAsync("/api/remoteapp/validate",
            new RemoteAppValidateRequest(activation.ActivationId, activation.ActivationSecret, machineB, "1.1.0"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongMachine.StatusCode);

        // Server limit (2): second server ok, third refused
        (await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, password, null, machineB, "RDS-02", "1.1.0"))).EnsureSuccessStatusCode();
        var third = await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, password, null, new string('c', 64), "RDS-03", "1.1.0"));
        Assert.Equal(HttpStatusCode.Forbidden, third.StatusCode);

        // Company admin deactivates RDS-01 from the portal -> next validation says invalid
        var list = await company.GetFromJsonAsync<List<RemoteAppActivationDto>>("/api/remoteapp/activations");
        Assert.Equal(2, list!.Count);
        (await company.PostAsync($"/api/remoteapp/activations/{activation.ActivationId}/revoke", null)).EnsureSuccessStatusCode();
        var afterRevoke = await (await server.PostAsJsonAsync("/api/remoteapp/validate",
            new RemoteAppValidateRequest(activation.ActivationId, activation.ActivationSecret, machineA, "1.1.0"))).Content.ReadFromJsonAsync<RemoteAppValidateResponse>();
        using (var doc = JsonDocument.Parse(Convert.FromBase64String(afterRevoke!.License.Payload)))
            Assert.False(doc.RootElement.GetProperty("valid").GetBoolean());

        // Vendor revokes the RDP key -> activation and download are refused, VPN license unaffected
        (await vendor.PostAsync($"/api/licenses/issued/{issued.Id}/revoke", null)).EnsureSuccessStatusCode();
        var reAct = await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, password, null, machineA, "RDS-01", "1.1.0"));
        Assert.Equal(HttpStatusCode.Forbidden, reAct.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await company.GetAsync("/api/downloads/remoteapp-server-manager")).StatusCode);
        Assert.Equal("Suspended", (await company.GetFromJsonAsync<RemoteAppLicenseDto>("/api/remoteapp/license"))!.Status);
        Assert.NotEqual(LicenseStatus.Suspended, (await company.GetFromJsonAsync<LicenseDto>("/api/licenses/current"))!.Status);
    }

    [Fact]
    public async Task LicenseGenerator_VpnAndRdpBundle_IssuesTwoSeparateKeysForOneCompany()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);

        var email = $"both_{Guid.NewGuid():N}@company.test";
        var resp = await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Both Co", email, LicensePlan.Business, 40, 365, 72, false, null,
            CreateCompanyAccount: true, AlsoIssueRdp: true, RdpServerLimit: 3, RdpDurationDays: 90));
        resp.EnsureSuccessStatusCode();
        var vpn = await resp.Content.ReadFromJsonAsync<IssuedLicenseDto>();

        Assert.StartsWith("VOY-BIZ-", vpn!.LicenseKey);
        Assert.Equal(LicenseProduct.RemoteAccessVpn, vpn.Product);
        Assert.Equal("Redeemed", vpn.Status);
        var rdp = vpn.CompanionLicense;
        Assert.NotNull(rdp);
        Assert.StartsWith("VOY-RDP-", rdp!.LicenseKey);
        Assert.Equal(3, rdp.DeviceLimit);
        Assert.Equal(90, rdp.DurationDays);
        Assert.Equal("Both Co", rdp.CustomerName);
        Assert.Equal("Redeemed", rdp.Status);

        var company = factory.CreateClient();
        var login = await (await company.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, vpn.InitialAdminPassword!, null))).Content.ReadFromJsonAsync<AuthResponse>();
        company.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        var vpnLic = await company.GetFromJsonAsync<LicenseDto>("/api/licenses/current");
        Assert.Equal(LicensePlan.Business, vpnLic!.Plan);
        Assert.Equal(40, vpnLic.DeviceLimit);
        Assert.InRange((vpnLic.ExpiresAt - DateTimeOffset.UtcNow).TotalDays, 364.9, 365.1);

        var rdpLic = await company.GetFromJsonAsync<RemoteAppLicenseDto>("/api/remoteapp/license");
        Assert.True(rdpLic!.HasLicense);
        Assert.Equal(3, rdpLic.ServerLimit);
        Assert.InRange((rdpLic.ExpiresAt!.Value - DateTimeOffset.UtcNow).TotalDays, 89.9, 90.1);

        // Revoking only the RDP key leaves VPN active
        (await vendor.PostAsync($"/api/licenses/issued/{rdp.Id}/revoke", null)).EnsureSuccessStatusCode();
        Assert.Equal("Suspended", (await company.GetFromJsonAsync<RemoteAppLicenseDto>("/api/remoteapp/license"))!.Status);
        Assert.Equal(LicenseStatus.Active, (await company.GetFromJsonAsync<LicenseDto>("/api/licenses/current"))!.Status);
    }

    [Fact]
    public async Task RdpServerManager_SelfUpdateAndSupportTicketsWithSuggestedFix()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var published = await PublishNextServerManagerAsync(vendor);

        async Task<(string Email, string Password)> NewRdpCompany(string name)
        {
            var email = $"sup_{Guid.NewGuid():N}@company.test";
            var issued = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
                name, email, LicensePlan.Business, 2, 30, 72, false, null,
                CreateCompanyAccount: true, Product: LicenseProduct.RemoteAppRdp))).Content.ReadFromJsonAsync<IssuedLicenseDto>();
            return (email, issued!.InitialAdminPassword!);
        }

        var (adminEmail, adminPassword) = await NewRdpCompany("Support Co");
        var server = factory.CreateClient();
        var machine = new string('d', 64);
        var act = await (await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, adminPassword, null, machine, "RDS-SUP", "1.1.0")))
            .Content.ReadFromJsonAsync<RemoteAppActivateResponse>();
        var creds = new RemoteAppValidateRequest(act!.ActivationId, act.ActivationSecret, machine, "1.1.0");

        // Update: newer version offered, downloads with matching SHA-256; wrong secret refused
        var upd = await (await server.PostAsJsonAsync("/api/remoteapp/update/check", creds)).Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>();
        Assert.True(upd!.UpdateAvailable);
        Assert.Equal(published, upd.LatestVersion);
        var current = await (await server.PostAsJsonAsync("/api/remoteapp/update/check", creds with { AppVersion = published }))
            .Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>();
        Assert.False(current!.UpdateAvailable);
        var dl = await server.PostAsJsonAsync("/api/remoteapp/update/download", creds);
        dl.EnsureSuccessStatusCode();
        var bytes = await dl.Content.ReadAsByteArrayAsync();
        Assert.Equal($"MZ-update-{published}", Encoding.ASCII.GetString(bytes));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), upd.Sha256!.ToLowerInvariant());
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.PostAsJsonAsync("/api/remoteapp/update/download",
            creds with { ActivationSecret = "wrong" })).StatusCode);

        // Server opens a ticket with diagnostics
        var open = await server.PostAsJsonAsync("/api/remoteapp/support/tickets", new RemoteAppTicketCreateRequest(
            act.ActivationId, act.ActivationSecret, machine, "1.1.0", "Printing fails", "Users cannot print.", "OS: Windows Server 2022"));
        open.EnsureSuccessStatusCode();

        // Vendor sees it and answers with a suggested fix; an unknown fix is refused
        var all = await vendor.GetFromJsonAsync<List<SupportTicketDto>>("/api/support/tickets");
        var ticket = all!.Single(t => t.Subject == "Printing fails" && t.Hostname == "RDS-SUP");
        Assert.True(ticket.HasDiagnostics);
        Assert.Equal("Support Co", ticket.OrganizationName);
        Assert.Equal(HttpStatusCode.BadRequest, (await vendor.PostAsJsonAsync($"/api/support/tickets/{ticket.Id}/reply",
            new SupportReplyRequest("x", "format_c_drive"))).StatusCode);
        (await vendor.PostAsJsonAsync($"/api/support/tickets/{ticket.Id}/reply",
            new SupportReplyRequest("Please run the printing repair.", SupportActions.RepairPrinting))).EnsureSuccessStatusCode();
        var diag = await vendor.GetStringAsync($"/api/support/tickets/{ticket.Id}/diagnostics");
        Assert.Contains("Windows Server 2022", diag);

        // Server sees the answer + fix, reports back
        var serverView = await (await server.PostAsJsonAsync("/api/remoteapp/support/tickets/list", creds))
            .Content.ReadFromJsonAsync<List<SupportTicketDto>>();
        var answered = serverView!.Single(t => t.Id == ticket.Id);
        Assert.Equal(SupportTicketStatus.Answered, answered.Status);
        Assert.Equal(SupportActions.RepairPrinting, answered.Messages.Last().Action);
        Assert.True(answered.Messages.Last().FromVendor);
        (await server.PostAsJsonAsync($"/api/remoteapp/support/tickets/{ticket.Id}/messages", new RemoteAppTicketMessageRequest(
            act.ActivationId, act.ActivationSecret, machine, "1.1.0", "Fix applied: OK", null))).EnsureSuccessStatusCode();

        // Company admin sees it in the portal; another company sees nothing and cannot reply
        var company = factory.CreateClient();
        var login = await (await company.PostAsJsonAsync("/api/auth/login", new LoginRequest(adminEmail, adminPassword, null)))
            .Content.ReadFromJsonAsync<AuthResponse>();
        company.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        var mine = await company.GetFromJsonAsync<List<SupportTicketDto>>("/api/support/tickets");
        Assert.Equal(SupportTicketStatus.Open, mine!.Single(t => t.Id == ticket.Id).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await company.PostAsJsonAsync($"/api/support/tickets/{ticket.Id}/reply",
            new SupportReplyRequest("hi", SupportActions.RestartRemoteDesktop))).StatusCode);

        var (otherEmail, otherPassword) = await NewRdpCompany("Other Co");
        var other = factory.CreateClient();
        var otherLogin = await (await other.PostAsJsonAsync("/api/auth/login", new LoginRequest(otherEmail, otherPassword, null)))
            .Content.ReadFromJsonAsync<AuthResponse>();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherLogin!.AccessToken);
        Assert.DoesNotContain((await other.GetFromJsonAsync<List<SupportTicketDto>>("/api/support/tickets"))!, t => t.Id == ticket.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/support/tickets/{ticket.Id}/reply",
            new SupportReplyRequest("sneaky"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/support/tickets/{ticket.Id}/diagnostics")).StatusCode);

        // Company admin closes it from the portal
        (await company.PostAsJsonAsync($"/api/support/tickets/{ticket.Id}/status", new SupportStatusRequest("Closed"))).EnsureSuccessStatusCode();
        Assert.Equal(SupportTicketStatus.Closed,
            (await company.GetFromJsonAsync<List<SupportTicketDto>>("/api/support/tickets"))!.Single(t => t.Id == ticket.Id).Status);
    }

    [Fact]
    public async Task PasswordReset_ByEmailLink_CompanyAdmin_AndVendor()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);

        async Task<HttpClient> SignIn(string email, string password)
        {
            var c = factory.CreateClient();
            var r = await c.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password, null));
            r.EnsureSuccessStatusCode();
            var auth = await r.Content.ReadFromJsonAsync<AuthResponse>();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
            return c;
        }
        async Task<HttpStatusCode> LoginStatus(string email, string password) =>
            (await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password, null))).StatusCode;
        async Task<(string Email, string Password)> NewCompany(string name)
        {
            var email = $"pr_{Guid.NewGuid():N}@company.test";
            var issued = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
                name, email, LicensePlan.Business, 2, 30, 72, false, null,
                CreateCompanyAccount: true, Product: LicenseProduct.RemoteAppRdp))).Content.ReadFromJsonAsync<IssuedLicenseDto>();
            return (email, issued!.InitialAdminPassword!);
        }

        var (adminEmail, adminPassword) = await NewCompany("Reset Co");
        var admin = await SignIn(adminEmail, adminPassword);
        var userEmail = $"pc_{Guid.NewGuid():N}@company.test";
        var member = await (await admin.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(userEmail, "Client PC", OrganizationRole.StandardUser))).Content.ReadFromJsonAsync<MemberDto>();
        var anon = factory.CreateClient();

        Assert.True((await anon.GetFromJsonAsync<PasswordResetOptionsDto>("/api/auth/password-reset/options"))!.EmailEnabled);

        // 1) Forgot password: link emailed; unknown accounts get the same answer and no email; no resend within a minute
        (await anon.PostAsJsonAsync("/api/auth/password-reset/request", new PasswordResetRequest(userEmail))).EnsureSuccessStatusCode();
        (await anon.PostAsJsonAsync("/api/auth/password-reset/request", new PasswordResetRequest(userEmail))).EnsureSuccessStatusCode();
        var unknown = await anon.PostAsJsonAsync("/api/auth/password-reset/request", new PasswordResetRequest("nobody@nowhere.test"));
        unknown.EnsureSuccessStatusCode();
        Assert.Empty(factory.Email.To("nobody@nowhere.test"));
        var mails = factory.Email.To(userEmail);
        Assert.Single(mails);
        var link = mails[0].Text.Split('\n').Single(l => l.StartsWith("https://portal.voyager.test/#reset="));
        var code = Uri.UnescapeDataString(link.Split("#reset=")[1].Split('&')[0]);

        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostAsJsonAsync("/api/auth/password-reset/confirm",
            new PasswordResetConfirmRequest(userEmail, "wrong-code", "NewPass!2026"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostAsJsonAsync("/api/auth/password-reset/confirm",
            new PasswordResetConfirmRequest(userEmail, code, "short"))).StatusCode);
        (await anon.PostAsJsonAsync("/api/auth/password-reset/confirm",
            new PasswordResetConfirmRequest(userEmail, code, "NewPass!2026"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostAsJsonAsync("/api/auth/password-reset/confirm",
            new PasswordResetConfirmRequest(userEmail, code, "Again!2026x"))).StatusCode); // one-time code
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginStatus(userEmail, member!.InitialPassword!));
        Assert.Equal(HttpStatusCode.OK, await LoginStatus(userEmail, "NewPass!2026"));

        // 2) Company admin resets their client login (generated password shown once)
        var reset = await (await admin.PostAsJsonAsync($"/api/organizations/current/members/{member.UserId}/reset-password",
            new AdminPasswordResetRequest())).Content.ReadFromJsonAsync<AdminPasswordResetResult>();
        Assert.StartsWith("Voy-", reset!.TemporaryPassword);
        Assert.Equal(HttpStatusCode.OK, await LoginStatus(userEmail, reset.TemporaryPassword!));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(
            $"/api/organizations/current/members/{member.UserId}/reset-password", new AdminPasswordResetRequest("set", "short"))).StatusCode);

        // ... but not users of another company; and one email = one company (another company can't add this login)
        var (otherEmail, otherPassword) = await NewCompany("Other Reset Co");
        var other = await SignIn(otherEmail, otherPassword);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(
            $"/api/organizations/current/members/{member.UserId}/reset-password", new AdminPasswordResetRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(userEmail, "Client PC", OrganizationRole.StandardUser))).StatusCode);

        // 3) Vendor (sysadmin): only platform admins; search by company; email link or set password
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/admin/users?q=reset")).StatusCode);
        var found = await vendor.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users?q=Reset Co");
        var target = found!.Single(u => u.Id == member.UserId);
        Assert.Equal("Reset Co", target.Organizations.Single().OrganizationName);

        var before = factory.Email.To(userEmail).Count;
        var emailed = await (await vendor.PostAsJsonAsync($"/api/admin/users/{member.UserId}/reset-password",
            new AdminPasswordResetRequest(AdminPasswordResetModes.EmailLink))).Content.ReadFromJsonAsync<AdminPasswordResetResult>();
        Assert.True(emailed!.EmailSent);
        Assert.Null(emailed.TemporaryPassword);
        Assert.Equal(before + 1, factory.Email.To(userEmail).Count);
        Assert.Contains("administrator", factory.Email.To(userEmail).Last().Text);

        var set = await (await vendor.PostAsJsonAsync($"/api/admin/users/{member.UserId}/reset-password",
            new AdminPasswordResetRequest(AdminPasswordResetModes.SetPassword, "VendorSet!2026", DisableMfa: true)))
            .Content.ReadFromJsonAsync<AdminPasswordResetResult>();
        Assert.Equal("VendorSet!2026", set!.TemporaryPassword);
        Assert.Equal(HttpStatusCode.OK, await LoginStatus(userEmail, "VendorSet!2026"));

        // 4) The user changes the temporary password
        var user = await SignIn(userEmail, "VendorSet!2026");
        Assert.Equal(HttpStatusCode.BadRequest, (await user.PostAsJsonAsync("/api/auth/change-password",
            new ChangePasswordRequest("wrong", "Mine!2026xyz"))).StatusCode);
        (await user.PostAsJsonAsync("/api/auth/change-password", new ChangePasswordRequest("VendorSet!2026", "Mine!2026xyz")))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await LoginStatus(userEmail, "Mine!2026xyz"));
    }

    [Fact]
    public async Task Vendor_DeletesWholeCustomer_AndEmailBecomesReusable()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var adminEmail = $"del_{Guid.NewGuid():N}@company.test";
        var issued = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Delete Co", adminEmail, LicensePlan.Business, 5, 30, 72, false, null,
            CreateCompanyAccount: true, AlsoIssueRdp: true, RdpServerLimit: 2, RdpDurationDays: 30)))
            .Content.ReadFromJsonAsync<IssuedLicenseDto>();
        var adminPassword = issued!.InitialAdminPassword!;

        var admin = factory.CreateClient();
        var auth = await (await admin.PostAsJsonAsync("/api/auth/login", new LoginRequest(adminEmail, adminPassword, null)))
            .Content.ReadFromJsonAsync<AuthResponse>();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        var staffEmail = $"delstaff_{Guid.NewGuid():N}@company.test";
        var staff = await (await admin.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(staffEmail, "Staff", OrganizationRole.StandardUser, GrantAllServers: true))).Content.ReadFromJsonAsync<MemberDto>();
        (await admin.PostAsJsonAsync("/api/support/tickets", new SupportTicketCreateRequest("Help", "Please help"))).EnsureSuccessStatusCode();

        var server = factory.CreateClient();
        var machine = new string('e', 64);
        var act = await (await server.PostAsJsonAsync("/api/remoteapp/activate",
            new RemoteAppActivateRequest(adminEmail, adminPassword, null, machine, "RDS-DEL", "1.2.0")))
            .Content.ReadFromJsonAsync<RemoteAppActivateResponse>();

        // List: only for the vendor; Voyager's own company is marked and protected
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/admin/customers")).StatusCode);
        var customers = await vendor.GetFromJsonAsync<List<AdminCustomerDto>>("/api/admin/customers");
        var co = customers!.Single(c => c.Admins.Any(a => a.Email == adminEmail));
        Assert.Equal("Delete Co", co.Name);
        Assert.Equal(2, co.UserCount);
        Assert.Equal(1, co.RdpServerCount);
        Assert.False(co.IsVendor);
        var vendorOrg = customers!.Single(c => c.Admins.Any(a => a.Email == VoyagerApiFactory.PlatformAdminEmail));
        Assert.True(vendorOrg.IsVendor);

        async Task<HttpResponseMessage> Delete(Guid id, string confirm, HttpClient? as_ = null) =>
            await (as_ ?? vendor).SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/customers/{id}")
                { Content = JsonContent.Create(new DeleteCustomerRequest(confirm)) });

        Assert.Equal(HttpStatusCode.Forbidden, (await Delete(co.Id, "Delete Co", admin)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Delete(co.Id, "delete co")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Delete(vendorOrg.Id, vendorOrg.Name)).StatusCode);
        var del = await Delete(co.Id, "Delete Co");
        del.EnsureSuccessStatusCode();
        Assert.Contains("2 login(s)", (await del.Content.ReadFromJsonAsync<DeleteCustomerResult>())!.Message);

        // Everything is gone: logins, keys, RDP server activation, the company itself
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new LoginRequest(adminEmail, adminPassword, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new LoginRequest(staffEmail, staff!.InitialPassword!, null))).StatusCode);
        Assert.False((await server.PostAsJsonAsync("/api/remoteapp/validate",
            new RemoteAppValidateRequest(act!.ActivationId, act.ActivationSecret, machine, "1.2.0"))).IsSuccessStatusCode);
        var keys = await vendor.GetFromJsonAsync<List<IssuedLicenseDto>>("/api/licenses/issued");
        Assert.DoesNotContain(keys!, k => k.CustomerEmail == adminEmail);
        Assert.DoesNotContain((await vendor.GetFromJsonAsync<List<AdminCustomerDto>>("/api/admin/customers"))!, c => c.Id == co.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await Delete(co.Id, "Delete Co")).StatusCode);

        // The email is free again: a new customer can be created with it
        var again = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Delete Co 2", adminEmail, LicensePlan.Business, 2, 30, 72, false, null, CreateCompanyAccount: true)))
            .Content.ReadFromJsonAsync<IssuedLicenseDto>();
        Assert.NotNull(again!.InitialAdminPassword);
    }

    private static bool VerifyLicenseSignature(LicensePublicKeyDto key, SignedLicenseDocument doc)
    {
        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Convert.FromBase64String(key.Modulus),
            Exponent = Convert.FromBase64String(key.Exponent)
        });
        return rsa.VerifyData(Convert.FromBase64String(doc.Payload), Convert.FromBase64String(doc.Signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    [Fact]
    public async Task HostPendingTunnelDelivery_AndWebSocketRelayForwarding()
    {
        var client = factory.CreateClient();
        var reg = await (await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"net_{Guid.NewGuid():N}@corp.test", "NetPass!2026", "Net Admin", "Corp Net"))).Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg!.AccessToken);

        var tok = await (await client.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("Cloud Auto", AutoApprove: true, 5, 24))).Content.ReadFromJsonAsync<EnrollmentTokenDto>();

        var hostKeys = WireGuardKeyPair.Generate();
        var hostEnroll = await (await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "OFFICE-HOST-01", "Office Server", "Windows Server 2022", "1.0.0", "HW-HOST-RELAY", hostKeys.PublicKeyBase64, tok!.Token)))
            .Content.ReadFromJsonAsync<DeviceEnrollResponse>();

        var laptopId = Guid.NewGuid();
        var connResp = await (await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(laptopId, hostEnroll!.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.True(connResp!.Authorized);
        Assert.False(string.IsNullOrWhiteSpace(connResp.RelayToken));

        // Host polls heartbeat -> receives PendingTunnels instruction
        var hb = await (await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            hostEnroll.DeviceId, hostEnroll.DeviceSecret, "1.0.0", "Windows Server 2022",
            null, "192.168.1.50:51820", "Symmetric NAT", ConnectionType.Relay, 15)))
            .Content.ReadFromJsonAsync<DeviceHeartbeatResponse>();
        Assert.NotNull(hb?.PendingTunnels);
        Assert.Single(hb!.PendingTunnels!);
        Assert.Equal(connResp.ConnectionSessionId, hb.PendingTunnels![0].SessionId);

        // Verify WebSocket Relay pairs Laptop + Host (even when Laptop sends initial bytes before Host joins)
        using var relayFactory = new WebApplicationFactory<RelayProgram>()
            .WithWebHostBuilder(b => b.UseSetting("Relay:UdpListenPort", "0"));
        var wsClient = relayFactory.Server.CreateWebSocketClient();

        using var laptopWs = await wsClient.ConnectAsync(
            new Uri($"ws://localhost/relay?token={Uri.EscapeDataString(connResp.RelayToken!)}&deviceId={laptopId}"),
            CancellationToken.None);

        var handshakeBytes = Encoding.UTF8.GetBytes("RDP-X224-INIT");
        await laptopWs.SendAsync(handshakeBytes, WebSocketMessageType.Binary, true, CancellationToken.None);

        using var hostWs = await wsClient.ConnectAsync(
            new Uri($"ws://localhost/relay?token={Uri.EscapeDataString(connResp.RelayToken!)}&deviceId={hostEnroll.DeviceId}"),
            CancellationToken.None);

        var buf = new byte[1024];
        var recv = await hostWs.ReceiveAsync(buf, CancellationToken.None);
        Assert.Equal("RDP-X224-INIT", Encoding.UTF8.GetString(buf, 0, recv.Count));
    }

    [Fact]
    public async Task VpnSession_LaptopToOfficeGateway_Lifecycle()
    {
        var admin = factory.CreateClient();
        var adminEmail = $"vpn_{Guid.NewGuid():N}@corp.test";
        var reg = await (await admin.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(adminEmail, "VpnPass!2026", "Vpn Admin", "Corp Vpn"))).Content.ReadFromJsonAsync<AuthResponse>();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg!.AccessToken);
        var tok = await (await admin.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("Auto", AutoApprove: true, 5, 24))).Content.ReadFromJsonAsync<EnrollmentTokenDto>();
        var office = await (await admin.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "OFFICE-GW", "Office Gateway", "Windows Server 2022", "1.2.0", "HW-VPN-GW", WireGuardKeyPair.Generate().PublicKeyBase64, tok!.Token)))
            .Content.ReadFromJsonAsync<DeviceEnrollResponse>();
        async Task<DeviceHeartbeatResponse> Heartbeat() => (await (await admin.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            office!.DeviceId, office.DeviceSecret, "1.2.0", "Windows Server 2022", null, "192.168.1.70:51820", "NAT", ConnectionType.Relay, 10, 3390)))
            .Content.ReadFromJsonAsync<DeviceHeartbeatResponse>())!;
        var first = await Heartbeat();
        Assert.Empty(first.VpnClients!);
        Assert.StartsWith("100.96.", first.VpnClientSubnet);

        // Bad key is refused.
        var bad = await admin.PostAsJsonAsync("/api/vpn/sessions", new VpnSessionRequest(office!.DeviceId, "not-a-key", "LAPTOP-1"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // Admin's laptop connects: gets an address, the gateway's key/IP/RDP port, and a relay token for this session.
        var laptopKey = WireGuardKeyPair.Generate().PublicKeyBase64;
        var resp = await admin.PostAsJsonAsync("/api/vpn/sessions", new VpnSessionRequest(office.DeviceId, laptopKey, "LAPTOP-1"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var vpn = (await resp.Content.ReadFromJsonAsync<VpnSessionResponse>())!;
        Assert.StartsWith("100.96.", vpn.ClientAddress);
        Assert.Equal(office.PrivateOverlayIp, vpn.GatewayOverlayIp);
        Assert.Equal(3390, vpn.GatewayRdpPort);
        Assert.Contains($"{office.PrivateOverlayIp}/32", vpn.AllowedIps);
        Assert.False(string.IsNullOrWhiteSpace(vpn.RelayToken));
        Assert.False(string.IsNullOrWhiteSpace(vpn.RelayEndpoint));

        // The gateway learns the laptop on its next heartbeat, with the same relay session.
        var hb = await Heartbeat();
        var peer = Assert.Single(hb.VpnClients!);
        Assert.Equal(vpn.SessionId, peer.SessionId);
        Assert.Equal(laptopKey, peer.ClientPublicKey);
        Assert.Equal(vpn.ClientAddress, peer.ClientAddress);
        Assert.Equal(vpn.RelayToken, peer.RelayToken);

        // Reconnecting from the same laptop replaces the session and keeps the address.
        var again = (await (await admin.PostAsJsonAsync("/api/vpn/sessions", new VpnSessionRequest(office.DeviceId, laptopKey, "LAPTOP-1")))
            .Content.ReadFromJsonAsync<VpnSessionResponse>())!;
        Assert.Equal(vpn.ClientAddress, again.ClientAddress);
        Assert.Equal(again.SessionId, Assert.Single((await Heartbeat()).VpnClients!).SessionId);

        // A second laptop gets a different address; admins see both.
        var other = (await (await admin.PostAsJsonAsync("/api/vpn/sessions",
            new VpnSessionRequest(office.DeviceId, WireGuardKeyPair.Generate().PublicKeyBase64, "LAPTOP-2"))).Content.ReadFromJsonAsync<VpnSessionResponse>())!;
        Assert.NotEqual(again.ClientAddress, other.ClientAddress);
        Assert.Equal(2, (await admin.GetFromJsonAsync<List<VpnSessionDto>>("/api/vpn/sessions"))!.Count);

        // Renew extends; disconnect removes it from the gateway; renewing an ended session is 410.
        var renewed = await admin.PostAsync($"/api/vpn/sessions/{again.SessionId}/renew", null);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/vpn/sessions/{again.SessionId}")).StatusCode);
        Assert.DoesNotContain((await Heartbeat()).VpnClients!, p => p.SessionId == again.SessionId);
        Assert.Equal(HttpStatusCode.Gone, (await admin.PostAsync($"/api/vpn/sessions/{again.SessionId}/renew", null)).StatusCode);

        // A standard user without an access policy cannot open a VPN to the office.
        var staffEmail = $"staff_{Guid.NewGuid():N}@corp.test";
        var invite = await admin.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(staffEmail, "Staff User", OrganizationRole.StandardUser, "StaffPass!2026"));
        invite.EnsureSuccessStatusCode();
        var staff = factory.CreateClient();
        var staffAuth = await (await staff.PostAsJsonAsync("/api/auth/login", new LoginRequest(staffEmail, "StaffPass!2026", null)))
            .Content.ReadFromJsonAsync<AuthResponse>();
        staff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staffAuth!.AccessToken);
        var denied = await staff.PostAsJsonAsync("/api/vpn/sessions",
            new VpnSessionRequest(office.DeviceId, WireGuardKeyPair.Generate().PublicKeyBase64, "STAFF-PC"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/vpn/sessions")).StatusCode);
    }

    [Fact]
    public async Task CustomRdpPort_ReportedByAgent_IsUsedForConnections()
    {
        var client = factory.CreateClient();
        var reg = await (await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"port_{Guid.NewGuid():N}@corp.test", "PortPass!2026", "Port Admin", "Corp Port"))).Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg!.AccessToken);
        var tok = await (await client.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("Auto", AutoApprove: true, 5, 24))).Content.ReadFromJsonAsync<EnrollmentTokenDto>();
        var host = await (await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "OFFICE-PORT", "Office Server", "Windows Server 2022", "1.0.0", "HW-PORT-1", WireGuardKeyPair.Generate().PublicKeyBase64, tok!.Token)))
            .Content.ReadFromJsonAsync<DeviceEnrollResponse>();

        // Before the agent reports a port, 3389 is used.
        var first = await (await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.NewGuid(), host!.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.Equal(3389, first!.TargetRdpPort);

        // The agent reports RDP on 3390: the device list shows it and new connections use it end to end.
        await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            host.DeviceId, host.DeviceSecret, "1.1.0", "Windows Server 2022", null, "192.168.1.60:51820", "NAT", ConnectionType.Relay, 10, 3390));
        var devices = await client.GetFromJsonAsync<List<DeviceDto>>("/api/devices");
        Assert.Equal(3390, devices!.Single(d => d.Id == host.DeviceId).RdpPort);

        var conn = await (await client.PostAsJsonAsync("/api/coordination/connect",
            new ConnectDeviceRequest(Guid.NewGuid(), host.DeviceId))).Content.ReadFromJsonAsync<ConnectDeviceResponse>();
        Assert.Equal(3390, conn!.TargetRdpPort);
        var hb = await (await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            host.DeviceId, host.DeviceSecret, "1.1.0", "Windows Server 2022", null, "192.168.1.60:51820", "NAT", ConnectionType.Relay, 10, 3390)))
            .Content.ReadFromJsonAsync<DeviceHeartbeatResponse>();
        Assert.Contains(hb!.PendingTunnels!, p => p.SessionId == conn.ConnectionSessionId && p.TargetRdpPort == 3390);

        // An older agent that doesn't report a port keeps the last known one.
        await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            host.DeviceId, host.DeviceSecret, "1.0.0", "Windows Server 2022", null, "192.168.1.60:51820", "NAT", ConnectionType.Relay, 10));
        devices = await client.GetFromJsonAsync<List<DeviceDto>>("/api/devices");
        Assert.Equal(3390, devices!.Single(d => d.Id == host.DeviceId).RdpPort);
    }

    [Fact]
    public async Task RdpServerManager_GitHubActionsPublishesWithReleaseToken()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var info = await vendor.GetFromJsonAsync<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info");
        var next = info?.Version is { } v && Version.TryParse(v, out var cur) && cur.Major >= 2
            ? $"{cur.Major}.{cur.Minor}.{cur.Build + 1}"
            : "2.0.0";

        async Task<HttpResponseMessage> CiUpload(string? token, string version)
        {
            var ci = factory.CreateClient();
            if (token is not null) ci.DefaultRequestHeaders.Add("X-Voyager-Release-Token", token);
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(Encoding.ASCII.GetBytes($"MZ-ci-{version}")), "file", "Voyager_RemoteApp_Server_Manager.exe");
            form.Add(new StringContent(version), "version");
            form.Add(new StringContent("Built by CI"), "notes");
            return await ci.PostAsync("/api/downloads/remoteapp-server-manager", form);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await CiUpload(null, next)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CiUpload("wrong-token-wrong-token-wrong-token-1", next)).StatusCode);

        var ok = await CiUpload(VoyagerApiFactory.ReleaseToken, next);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var published = await vendor.GetFromJsonAsync<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info");
        Assert.Equal(next, published!.Version);

        // Pushing again without raising the version is a no-op the workflow treats as "already published".
        Assert.Equal(HttpStatusCode.Conflict, (await CiUpload(VoyagerApiFactory.ReleaseToken, next)).StatusCode);

        var history = await vendor.GetFromJsonAsync<List<SoftwareReleaseDto>>("/api/downloads/remoteapp-server-manager/history");
        Assert.Equal("GitHub Actions", history![0].PublishedBy);
        Assert.Equal("Built by CI", history[0].Notes);
    }

    [Fact]
    public async Task RdpServerManager_NewVersionPerBuild_History_AndCompanyAdminPushesUpdate()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var v1 = await PublishNextServerManagerAsync(vendor, "First build");

        async Task<HttpResponseMessage> Upload(string version, byte[] payload)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(payload), "file", "Voyager_RemoteApp_Server_Manager.exe");
            form.Add(new StringContent(version), "version");
            return await vendor.PostAsync("/api/downloads/remoteapp-server-manager", form);
        }

        // Every build needs a new, higher version
        var same = await Upload(v1, Encoding.ASCII.GetBytes("MZ-again"));
        Assert.Equal(HttpStatusCode.Conflict, same.StatusCode);
        Assert.Contains("not newer", await same.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload("", Encoding.ASCII.GetBytes("MZ-noversion"))).StatusCode);

        // An EXE whose built-in version differs from the typed one is refused (and nothing is published)
        var exeWithVersion = Encoding.ASCII.GetBytes("MZ")
            .Concat(Encoding.Unicode.GetBytes("ProductVersion\0")).Concat(new byte[2])
            .Concat(Encoding.Unicode.GetBytes("9.9.9\0")).ToArray();
        var parts = v1.Split('.');
        var v2 = $"{parts[0]}.{parts[1]}.{int.Parse(parts[2]) + 1}";
        var mismatch = await Upload(v2, exeWithVersion);
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Contains("9.9.9", await mismatch.Content.ReadAsStringAsync());
        Assert.Equal(v1, (await vendor.GetFromJsonAsync<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info"))!.Version);

        // Company with two activated servers on 1.5.0
        var email = $"upd_{Guid.NewGuid():N}@company.test";
        var issued = await (await vendor.PostAsJsonAsync("/api/licenses/generate", new GenerateLicenseRequest(
            "Update Co", email, LicensePlan.Business, 3, 30, 72, false, null,
            CreateCompanyAccount: true, Product: LicenseProduct.RemoteAppRdp))).Content.ReadFromJsonAsync<IssuedLicenseDto>();
        var company = factory.CreateClient();
        var login = await (await company.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, issued!.InitialAdminPassword!, null)))
            .Content.ReadFromJsonAsync<AuthResponse>();
        company.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        var server = factory.CreateClient();
        async Task<RemoteAppValidateRequest> Activate(string host, char m)
        {
            var machine = new string(m, 64);
            var a = await (await server.PostAsJsonAsync("/api/remoteapp/activate",
                new RemoteAppActivateRequest(email, issued.InitialAdminPassword!, null, machine, host, "1.5.0")))
                .Content.ReadFromJsonAsync<RemoteAppActivateResponse>();
            return new RemoteAppValidateRequest(a!.ActivationId, a.ActivationSecret, machine, "1.5.0");
        }
        var s1 = await Activate("RDS-A", 'e');
        var s2 = await Activate("RDS-B", 'f');

        // Admin sees both outdated, publishes nothing yet: no request pending
        var list = await company.GetFromJsonAsync<List<RemoteAppActivationDto>>("/api/remoteapp/activations");
        Assert.All(list!, a => { Assert.True(a.UpdateAvailable); Assert.False(a.UpdateRequested); });
        var check = await (await server.PostAsJsonAsync("/api/remoteapp/update/check", s1)).Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>();
        Assert.True(check!.UpdateAvailable);
        Assert.False(check.UpdateRequested);
        Assert.Equal("First build", check.ReleaseNotes);

        // Update one server from the portal: only that server is told to install
        var one = await company.PostAsync($"/api/remoteapp/activations/{s1.ActivationId}/request-update", null);
        one.EnsureSuccessStatusCode();
        Assert.True((await (await server.PostAsJsonAsync("/api/remoteapp/update/check", s1)).Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>())!.UpdateRequested);
        Assert.False((await (await server.PostAsJsonAsync("/api/remoteapp/update/check", s2)).Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>())!.UpdateRequested);

        // The server installs it and reports the new version: request cleared, "updated from 1.5.0" recorded
        var after = await (await server.PostAsJsonAsync("/api/remoteapp/update/check", s1 with { AppVersion = v1 }))
            .Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>();
        Assert.False(after!.UpdateAvailable);
        Assert.False(after.UpdateRequested);
        list = await company.GetFromJsonAsync<List<RemoteAppActivationDto>>("/api/remoteapp/activations");
        var a1 = list!.Single(a => a.Hostname == "RDS-A");
        Assert.Equal(v1, a1.AppVersion);
        Assert.Equal("1.5.0", a1.PreviousVersion);
        Assert.NotNull(a1.VersionChangedAt);
        Assert.False(a1.UpdateAvailable);
        Assert.Equal(HttpStatusCode.BadRequest, (await company.PostAsync($"/api/remoteapp/activations/{s1.ActivationId}/request-update", null)).StatusCode);

        // Update all: only the outdated server is counted
        var all = await (await company.PostAsync("/api/remoteapp/activations/request-update", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, all.GetProperty("requested").GetInt32());

        // History: newest first with notes; customers don't see who published
        var v3 = await PublishNextServerManagerAsync(vendor, "Fixes printing");
        var hist = await company.GetFromJsonAsync<List<SoftwareReleaseDto>>("/api/downloads/remoteapp-server-manager/history");
        Assert.Equal(v3, hist![0].Version);
        Assert.Equal("Fixes printing", hist[0].Notes);
        Assert.Contains(hist, h => h.Version == v1 && h.Notes == "First build");
        Assert.All(hist, h => Assert.Null(h.PublishedBy));
        var vendorHist = await vendor.GetFromJsonAsync<List<SoftwareReleaseDto>>("/api/downloads/remoteapp-server-manager/history");
        Assert.Equal(VoyagerApiFactory.PlatformAdminEmail, vendorHist![0].PublishedBy);
    }

    [Fact]
    public async Task LicenseServer_AgentReleaseAndDeviceUpdatePush_DeliversPendingUpdateOnHeartbeat()
    {
        var client = factory.CreateClient();
        var reg = await (await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"rel_{Guid.NewGuid():N}@corp.test", "RelPass!2026", "Release Admin", "Rel Corp"))).Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg!.AccessToken);

        var tok = await (await client.PostAsJsonAsync("/api/devices/enrollment-tokens",
            new CreateEnrollmentTokenRequest("Auto", AutoApprove: true, 5, 24))).Content.ReadFromJsonAsync<EnrollmentTokenDto>();

        var keys = WireGuardKeyPair.Generate();
        var enrolled = await (await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "REL-HOST-01", "Release Host", "Windows Server 2022", "1.0.0", "HW-REL-01", keys.PublicKeyBase64, tok!.Token)))
            .Content.ReadFromJsonAsync<DeviceEnrollResponse>();

        // Customer org admins cannot publish platform-wide releases
        var customerPub = await client.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest("9.9.9", "nope", AutoUpdateEnabled: false));
        Assert.Equal(HttpStatusCode.Forbidden, customerPub.StatusCode);

        // Versions are maintained: only a higher version than the current release can be published
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var current = await vendor.GetFromJsonAsync<AgentReleaseDto>("/api/system/agent-manifest");
        var cur = Version.Parse(current!.Version);
        var next = $"{cur.Major}.{cur.Minor}.{cur.Build + 1}";
        Assert.Equal(HttpStatusCode.BadRequest, (await vendor.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest("0.9.0", "older", AutoUpdateEnabled: false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await vendor.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest("not-a-version", "x", AutoUpdateEnabled: false))).StatusCode);
        var pubResp = await vendor.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest(next, "Relay performance & security patch", AutoUpdateEnabled: false));
        pubResp.EnsureSuccessStatusCode();
        var manifest = await pubResp.Content.ReadFromJsonAsync<AgentReleaseDto>();
        Assert.Equal(next, manifest!.Version);
        Assert.Equal(HttpStatusCode.BadRequest, (await vendor.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest(next, "same again", AutoUpdateEnabled: false))).StatusCode);
        var history = await vendor.GetFromJsonAsync<List<AgentReleaseHistoryDto>>("/api/system/agent-releases");
        Assert.True(history![0].IsCurrent);
        Assert.Equal(next, history[0].Version);
        Assert.Contains(history, h => h.Version == current.Version && !h.IsCurrent);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/system/agent-releases")).StatusCode);

        // No update without a request (auto-update off)
        async Task<DeviceHeartbeatResponse?> Beat(Guid id, string secret, string version) =>
            await (await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
                id, secret, version, "Windows Server 2022", null, null, null, ConnectionType.None, null)))
                .Content.ReadFromJsonAsync<DeviceHeartbeatResponse>();
        Assert.Null((await Beat(enrolled!.DeviceId, enrolled.DeviceSecret, "1.0.0"))!.PendingUpdate);

        // Customer admin requests the update -> next heartbeat delivers it (unmodified package so the SHA-256 matches)
        (await client.PostAsync($"/api/devices/{enrolled.DeviceId}/request-update", null)).EnsureSuccessStatusCode();
        var hb = await Beat(enrolled.DeviceId, enrolled.DeviceSecret, "1.0.0");
        Assert.NotNull(hb?.PendingUpdate);
        Assert.Equal(next, hb!.PendingUpdate!.Version);
        Assert.Contains("/api/downloads/agent-update.zip", hb.PendingUpdate.PackageUrl);
        // ... but is not re-sent on every heartbeat while the agent updates (no restart loop)
        Assert.Null((await Beat(enrolled.DeviceId, enrolled.DeviceSecret, "1.0.0"))!.PendingUpdate);
        // After updating, the device reports the new version: nothing more to do, and a new request is refused
        Assert.Null((await Beat(enrolled.DeviceId, enrolled.DeviceSecret, next))!.PendingUpdate);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync($"/api/devices/{enrolled.DeviceId}/request-update", null)).StatusCode);

        // Vendor fleet view across customers + update all outdated
        var keys2 = WireGuardKeyPair.Generate();
        var old = await (await client.PostAsJsonAsync("/api/devices/enroll", new DeviceEnrollRequest(
            "REL-HOST-02", "Old Host", "Windows Server 2019", "1.0.0", "HW-REL-02", keys2.PublicKeyBase64, tok.Token)))
            .Content.ReadFromJsonAsync<DeviceEnrollResponse>();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/system/fleet-versions")).StatusCode);
        var fleet = await vendor.GetFromJsonAsync<FleetVersionsDto>("/api/system/fleet-versions");
        Assert.Equal(next, fleet!.ReleasedVersion);
        var relCorp = fleet.Customers.Single(c => c.OrganizationName == "Rel Corp");
        Assert.Equal(2, relCorp.Devices);
        Assert.Equal(1, relCorp.Outdated);
        Assert.Equal(1, relCorp.Versions[next]);
        var queued = await (await vendor.PostAsJsonAsync("/api/system/fleet-update", new FleetUpdateRequest(relCorp.OrganizationId)))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, queued.GetProperty("queuedCount").GetInt32());
        Assert.Equal(next, (await Beat(old!.DeviceId, old.DeviceSecret, "1.0.0"))!.PendingUpdate!.Version);

        // Auto-update switch on the current release (no new version needed), then off again
        var settings = await (await vendor.PostAsJsonAsync("/api/system/agent-release/settings", new AgentReleaseSettingsRequest(true)))
            .Content.ReadFromJsonAsync<AgentReleaseDto>();
        Assert.True(settings!.AutoUpdateEnabled);
        Assert.Equal(next, settings.Version);
        (await vendor.PostAsJsonAsync("/api/system/agent-release/settings", new AgentReleaseSettingsRequest(false))).EnsureSuccessStatusCode();
    }
}
