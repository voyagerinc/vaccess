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

    [Fact]
    public async Task RemoteAppServerManager_LicenseProvisionActivateValidateAndRevoke()
    {
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var caps = await vendor.GetFromJsonAsync<LicenseCapabilitiesDto>("/api/licenses/capabilities");
        Assert.True(caps!.IsPlatformAdmin);

        // Vendor publishes the EXE build
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("MZ-fake-exe-payload")), "file", "Voyager_RemoteApp_Server_Manager.exe");
            form.Add(new StringContent("1.1.0"), "version");
            (await vendor.PostAsync("/api/downloads/remoteapp-server-manager", form)).EnsureSuccessStatusCode();
        }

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
        Assert.Equal("1.1.0", info.Version);
        var dl = await company.GetAsync("/api/downloads/remoteapp-server-manager");
        dl.EnsureSuccessStatusCode();
        Assert.Equal("MZ-fake-exe-payload", await dl.Content.ReadAsStringAsync());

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
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("MZ-update-1.2.0")), "file", "Voyager_RemoteApp_Server_Manager.exe");
            form.Add(new StringContent("1.2.0"), "version");
            (await vendor.PostAsync("/api/downloads/remoteapp-server-manager", form)).EnsureSuccessStatusCode();
        }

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
        Assert.Equal("1.2.0", upd.LatestVersion);
        var current = await (await server.PostAsJsonAsync("/api/remoteapp/update/check", creds with { AppVersion = "1.2.0" }))
            .Content.ReadFromJsonAsync<RemoteAppUpdateInfoDto>();
        Assert.False(current!.UpdateAvailable);
        var dl = await server.PostAsJsonAsync("/api/remoteapp/update/download", creds);
        dl.EnsureSuccessStatusCode();
        var bytes = await dl.Content.ReadAsByteArrayAsync();
        Assert.Equal("MZ-update-1.2.0", Encoding.ASCII.GetString(bytes));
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

        // ... but not users of another company, nor accounts shared with another company
        var (otherEmail, otherPassword) = await NewCompany("Other Reset Co");
        var other = await SignIn(otherEmail, otherPassword);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(
            $"/api/organizations/current/members/{member.UserId}/reset-password", new AdminPasswordResetRequest())).StatusCode);
        (await other.PostAsJsonAsync("/api/organizations/current/members",
            new InviteMemberRequest(userEmail, "Client PC", OrganizationRole.StandardUser))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(
            $"/api/organizations/current/members/{member.UserId}/reset-password", new AdminPasswordResetRequest())).StatusCode);

        // 3) Vendor (sysadmin): only platform admins; search by company; email link or set password
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/admin/users?q=reset")).StatusCode);
        var found = await vendor.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users?q=Other Reset Co");
        var target = found!.Single(u => u.Id == member.UserId);
        Assert.Equal(2, target.Organizations.Count);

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

        // Publish v1.0.1 release from License/Control Server (vendor platform admin)
        var vendor = factory.CreateClient();
        await SignInAsPlatformAdminAsync(vendor);
        var pubResp = await vendor.PostAsJsonAsync("/api/system/agent-release",
            new PublishAgentReleaseRequest("1.0.1", "Relay performance & security patch", AutoUpdateEnabled: false));
        pubResp.EnsureSuccessStatusCode();
        var manifest = await pubResp.Content.ReadFromJsonAsync<AgentReleaseDto>();
        Assert.Equal("1.0.1", manifest!.Version);

        // Request update for this device
        var reqResp = await client.PostAsync($"/api/devices/{enrolled!.DeviceId}/request-update", null);
        reqResp.EnsureSuccessStatusCode();

        // Next heartbeat delivers PendingUpdate
        var hb = await (await client.PostAsJsonAsync("/api/devices/heartbeat", new DeviceHeartbeatRequest(
            enrolled.DeviceId, enrolled.DeviceSecret, "1.0.0", "Windows Server 2022",
            null, null, null, ConnectionType.None, null)))
            .Content.ReadFromJsonAsync<DeviceHeartbeatResponse>();
        Assert.NotNull(hb?.PendingUpdate);
        Assert.Equal("1.0.1", hb!.PendingUpdate!.Version);
        Assert.Contains("/api/downloads/server-setup.zip", hb.PendingUpdate.PackageUrl);
    }
}
