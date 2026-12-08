using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Voyager.Shared.Crypto;

namespace Voyager.Agent;

public sealed class PersistedAgentState
{
    public string ControlApiUrl { get; set; } = "https://vaccess.voyager.co.in";
    public Guid? DeviceId { get; set; }
    public Guid? OrganizationId { get; set; }
    public string PrivateOverlayIp { get; set; } = string.Empty;
    public string HardwareFingerprint { get; set; } = string.Empty;
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public string EncryptedPrivateKeyBase64 { get; set; } = string.Empty;
    public string EncryptedDeviceSecret { get; set; } = string.Empty;
    /// <summary>Key this PC uses as a VPN laptop (separate from the device key used when it is an office gateway).</summary>
    public string VpnPublicKeyBase64 { get; set; } = string.Empty;
    public string EncryptedVpnPrivateKeyBase64 { get; set; } = string.Empty;
}

public sealed class AgentStateStore
{
    private readonly string _stateDir;
    private readonly string _stateFilePath;
    private readonly object _gate = new();

    public PersistedAgentState State { get; private set; } = new();
    public string StateDirectory => _stateDir;

    public AgentStateStore(IConfiguration config)
    {
        var configuredDir = config["Agent:StateDirectory"];
        _stateDir = !string.IsNullOrWhiteSpace(configuredDir)
            ? configuredDir
            : ResolveWritableDirectory();

        Directory.CreateDirectory(_stateDir);
        _stateFilePath = Path.Combine(_stateDir, "agent-state.json");
        LoadOrInitialize();
    }

    private static string ResolveWritableDirectory()
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "VoyagerRemoteAccess");
        try
        {
            Directory.CreateDirectory(programData);
            var probe = Path.Combine(programData, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return programData;
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoyagerRemoteAccess");
        }
    }

    private void LoadOrInitialize()
    {
        lock (_gate)
        {
            if (File.Exists(_stateFilePath))
            {
                var json = File.ReadAllText(_stateFilePath);
                State = JsonSerializer.Deserialize<PersistedAgentState>(json) ?? new PersistedAgentState();
            }

            bool dirty = false;
            if (string.IsNullOrWhiteSpace(State.HardwareFingerprint))
            {
                State.HardwareFingerprint = ComputeHardwareFingerprint();
                dirty = true;
            }

            if (string.IsNullOrWhiteSpace(State.PublicKeyBase64) || string.IsNullOrWhiteSpace(State.EncryptedPrivateKeyBase64))
            {
                var kp = WireGuardKeyPair.Generate();
                State.PublicKeyBase64 = kp.PublicKeyBase64;
                State.EncryptedPrivateKeyBase64 = ProtectString(kp.PrivateKeyBase64);
                dirty = true;
            }

            if (dirty) SaveInternal();
        }
    }

    public string GetPrivateKey() => UnprotectString(State.EncryptedPrivateKeyBase64);
    public string GetDeviceSecret() => UnprotectString(State.EncryptedDeviceSecret);

    /// <summary>This PC's VPN key pair, created on first use.</summary>
    public (string PublicKey, string PrivateKey) GetOrCreateVpnKeyPair()
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(State.VpnPublicKeyBase64) || string.IsNullOrWhiteSpace(State.EncryptedVpnPrivateKeyBase64))
            {
                var kp = WireGuardKeyPair.Generate();
                State.VpnPublicKeyBase64 = kp.PublicKeyBase64;
                State.EncryptedVpnPrivateKeyBase64 = ProtectString(kp.PrivateKeyBase64);
                SaveInternal();
            }
            return (State.VpnPublicKeyBase64, UnprotectString(State.EncryptedVpnPrivateKeyBase64));
        }
    }

    public void UpdateEnrollment(Guid deviceId, Guid orgId, string deviceSecret, string overlayIp, string controlApiUrl)
    {
        lock (_gate)
        {
            State.DeviceId = deviceId;
            State.OrganizationId = orgId;
            State.EncryptedDeviceSecret = ProtectString(deviceSecret);
            State.PrivateOverlayIp = overlayIp;
            State.ControlApiUrl = controlApiUrl.TrimEnd('/');
            SaveInternal();
        }
    }

    public void UpdateOverlayIp(string overlayIp)
    {
        lock (_gate)
        {
            if (State.PrivateOverlayIp != overlayIp)
            {
                State.PrivateOverlayIp = overlayIp;
                SaveInternal();
            }
        }
    }

    public void ClearEnrollment()
    {
        lock (_gate)
        {
            State.DeviceId = null;
            State.OrganizationId = null;
            State.EncryptedDeviceSecret = string.Empty;
            State.PrivateOverlayIp = string.Empty;
            SaveInternal();
        }
    }

    private void SaveInternal()
    {
        var json = JsonSerializer.Serialize(State, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_stateFilePath, json);
    }

    private static string ProtectString(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(plain);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
                return "DPAPI:" + Convert.ToBase64String(protectedBytes);
            }
            catch
            {
                // Fallback if running in non-profile context
            }
        }
        return "B64:" + Convert.ToBase64String(bytes);
    }

    private static string UnprotectString(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (stored.StartsWith("DPAPI:", StringComparison.Ordinal) && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var bytes = Convert.FromBase64String(stored["DPAPI:".Length..]);
            var plain = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        if (stored.StartsWith("B64:", StringComparison.Ordinal))
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(stored["B64:".Length..]));
        }
        return stored;
    }

    private static string ComputeHardwareFingerprint()
    {
        string machineGuid = string.Empty;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? string.Empty;
            }
            catch { }
        }

        var raw = $"{Environment.MachineName}|{machineGuid}|{RuntimeInformation.OSArchitecture}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..32];
    }
}
