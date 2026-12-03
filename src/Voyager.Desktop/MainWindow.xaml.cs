using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Voyager.Desktop.Services;
using Voyager.Shared.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;

namespace Voyager.Desktop;

public sealed class DeviceViewItem
{
    public required Guid Id { get; init; }
    public required string Hostname { get; init; }
    public required string DisplayName { get; init; }
    public required DeviceStatus Status { get; init; }
    public required string StatusLabel { get; init; }
    public required Brush StatusBrush { get; init; }
    public required string Subtitle { get; init; }
    public required string TagsDisplay { get; init; }
    public required string PrivateOverlayIp { get; init; }
    public required string PathAndSeen { get; init; }
    public required bool CanConnect { get; init; }
}

public partial class MainWindow : Window
{
    private readonly ControlApiClient _api = new();
    private readonly AgentPipeClient _pipe = new();
    private readonly LocalRelayBridge _standaloneBridge = new();
    private readonly DesktopSettings _desktopSettings;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private readonly System.Windows.Threading.DispatcherTimer _refreshTimer;

    private List<DeviceDto> _cachedDevices = [];
    private AgentStatusSnapshot? _agentStatus;
    private string? _availableDesktopUpdateUrl;
    private AgentReleaseDto? _availableUpdate;
    private bool _allowClose;
    private bool _suppressOrgSelection;
    /// <summary>Set at build time from VoyagerClientVersion (Directory.Build.props).</summary>
    private static readonly string CurrentClientVersion = Voyager.Shared.VoyagerVersion.Current;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Voyager Remote Access v{CurrentClientVersion}";

        _desktopSettings = LocalRelayBridge.LoadSettings();
        ApiUrlBox.Text = _desktopSettings.ControlApiUrl;

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "Voyager Remote Access",
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        RebuildTrayMenu();

        _refreshTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(20)
        };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (_api.IsSignedIn) await RefreshAllAsync();
        };

        LoadAutoStartCheckbox();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            ShowTrayBalloon("Voyager Remote Access", "Running in the system tray. Double-click the icon to reopen.");
            return;
        }
        _refreshTimer.Stop();
        _standaloneBridge.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnClosing(e);
    }

    public void ForceCloseFromTray()
    {
        _allowClose = true;
        Close();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => Hide();

    private void DismissBanner_Click(object sender, RoutedEventArgs e) => BannerBorder.Visibility = Visibility.Collapsed;

    private void ShowBanner(string message, bool isError = false)
    {
        BannerText.Text = message;
        BannerBorder.BorderBrush = isError ? Brushes.IndianRed : Brushes.Goldenrod;
        BannerBorder.Visibility = Visibility.Visible;
    }

    private void ShowTrayBalloon(string title, string text)
    {
        if (TrayNotifyCheck.IsChecked == true)
        {
            _trayIcon.ShowBalloonTip(2500, title, text, System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e)
    {
        LoginErrorText.Visibility = Visibility.Collapsed;
        SignInButton.IsEnabled = false;

        try
        {
            _api.ConfigureBaseUrl(ApiUrlBox.Text);
            _desktopSettings.ControlApiUrl = _api.BaseUrl;
            LocalRelayBridge.SaveSettings(_desktopSettings);

            var (ok, requiresMfa, error) = await _api.LoginAsync(
                EmailBox.Text.Trim(),
                PasswordBox.Password,
                MfaContainer.Visibility == Visibility.Visible ? TotpBox.Text.Trim() : null);

            if (requiresMfa)
            {
                MfaContainer.Visibility = Visibility.Visible;
                LoginErrorText.Text = "Multi-factor authentication is enabled. Enter your 6-digit TOTP code.";
                LoginErrorText.Visibility = Visibility.Visible;
                return;
            }

            if (!ok)
            {
                LoginErrorText.Text = error ?? "Authentication failed.";
                LoginErrorText.Visibility = Visibility.Visible;
                return;
            }

            LoginPanel.Visibility = Visibility.Collapsed;
            DashboardPanel.Visibility = Visibility.Visible;

            _suppressOrgSelection = true;
            OrgSelector.ItemsSource = _api.Organizations;
            OrgSelector.SelectedItem = _api.Organizations.FirstOrDefault(o => o.OrganizationId == _api.ActiveOrganizationId);
            _suppressOrgSelection = false;

            UserEmailText.Text = _api.CurrentUser?.Email ?? "";
            OrgBadgeText.Text = (OrgSelector.SelectedItem as OrganizationMembershipDto)?.OrganizationName ?? "";

            await RefreshAllAsync();
            _refreshTimer.Start();
        }
        finally
        {
            SignInButton.IsEnabled = true;
        }
    }

    private async void OrgSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOrgSelection) return;
        if (OrgSelector.SelectedItem is not OrganizationMembershipDto org) return;
        if (org.OrganizationId == _api.ActiveOrganizationId) return;

        if (await _api.SwitchOrganizationAsync(org.OrganizationId))
        {
            OrgBadgeText.Text = org.OrganizationName;
            await RefreshAllAsync();
        }
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async Task RefreshAllAsync()
    {
        try
        {
            _cachedDevices = await _api.GetDevicesAsync();
            var license = await _api.GetCurrentLicenseAsync();
            if (license is not null)
            {
                LicenseQuotaText.Text = $"{license.Plan} ({license.Status}) · {license.ActiveDevices}/{license.DeviceLimit} devices";
            }

            ApplyDeviceFilter();
            await RefreshDiagnosticsAsync();
            await CheckForClientUpdateAsync();
            RebuildTrayMenu();
        }
        catch (Exception ex)
        {
            ShowBanner($"Unable to refresh devices from Control Plane: {ex.Message}", true);
        }
    }

    private async Task CheckForClientUpdateAsync()
    {
        var manifest = await _api.GetAgentManifestAsync();
        if (manifest is null) return;

        if (Voyager.Shared.VoyagerVersion.IsNewer(manifest.Version, CurrentClientVersion) &&
            !string.IsNullOrWhiteSpace(manifest.DesktopDownloadUrl))
        {
            _availableUpdate = manifest;
            _availableDesktopUpdateUrl = manifest.DesktopDownloadUrl;
            UpdateClientButton.Content = $"Update v{CurrentClientVersion} → v{manifest.Version}";
            UpdateClientButton.ToolTip = manifest.ReleaseNotes;
            UpdateClientButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateClientButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void UpdateClientButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null || string.IsNullOrWhiteSpace(_availableDesktopUpdateUrl)) return;
        var notes = string.IsNullOrWhiteSpace(_availableUpdate.ReleaseNotes) ? "" : $"\n\n{_availableUpdate.ReleaseNotes}";
        if (MessageBox.Show($"Update Voyager from v{CurrentClientVersion} to v{_availableUpdate.Version}?{notes}\n\n" +
                            "The app closes, updates and starts again. Active connections are closed.",
                "Voyager update", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        UpdateClientButton.IsEnabled = false;
        try
        {
            var (result, message) = await ClientSelfUpdater.PrepareAsync(_availableUpdate,
                new Progress<string>(t => UpdateClientButton.Content = t));
            if (result == ClientSelfUpdater.Result.Scheduled)
            {
                ShowBanner(message, false);
                ForceCloseFromTray();
                System.Windows.Application.Current.Shutdown();
                return;
            }

            MessageBox.Show($"{message}\n\nThe new version opens in your browser - run it to update.", "Voyager update");
            Process.Start(new ProcessStartInfo { FileName = _availableDesktopUpdateUrl, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Update failed: {ex.Message}", "Voyager update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            UpdateClientButton.IsEnabled = true;
            UpdateClientButton.Content = $"Update v{CurrentClientVersion} → v{_availableUpdate?.Version}";
        }
    }

    private void DeviceFilter_Changed(object sender, EventArgs e) => ApplyDeviceFilter();

    private void ApplyDeviceFilter()
    {
        if (!IsLoaded || DeviceSearchBox is null || StatusFilterCombo is null || DevicesListView is null)
            return;

        var search = DeviceSearchBox.Text?.Trim() ?? "";
        var statusFilter = (StatusFilterCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All Statuses";

        var items = new List<DeviceViewItem>();
        foreach (var d in _cachedDevices)
        {
            if (statusFilter != "All Statuses" && !d.Status.ToString().Equals(statusFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(search))
            {
                bool match = d.Hostname.Contains(search, StringComparison.OrdinalIgnoreCase)
                          || d.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
                          || d.PrivateOverlayIp.Contains(search, StringComparison.OrdinalIgnoreCase)
                          || d.Tags.Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
            }

            var (brush, canConnect) = d.Status switch
            {
                DeviceStatus.Online => (Brushes.MediumSpringGreen, true),
                DeviceStatus.Approved => (Brushes.DeepSkyBlue, true),
                DeviceStatus.Pending => (Brushes.Goldenrod, false),
                DeviceStatus.Revoked => (Brushes.IndianRed, false),
                _ => (Brushes.SlateGray, false)
            };

            var seenStr = d.LastSeen.HasValue ? d.LastSeen.Value.ToLocalTime().ToString("g") : "Never";
            var pathStr = d.ConnectionType == ConnectionType.None ? "Idle" : d.ConnectionType.ToString();

            items.Add(new DeviceViewItem
            {
                Id = d.Id,
                Hostname = d.Hostname,
                DisplayName = $"{d.DisplayName} ({d.Hostname})",
                Status = d.Status,
                StatusLabel = d.Status.ToString().ToUpperInvariant(),
                StatusBrush = brush,
                Subtitle = $"{d.OsVersion} · Agent v{d.AgentVersion}",
                TagsDisplay = d.Tags.Count > 0 ? string.Join("  ", d.Tags.Select(t => $"#{t}")) : "No tags",
                PrivateOverlayIp = d.PrivateOverlayIp,
                PathAndSeen = $"{pathStr} · {seenStr}",
                CanConnect = canConnect
            });
        }

        DevicesListView.ItemsSource = items;
    }

    private async void ConnectRdp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Guid targetId)
        {
            await ConnectToDeviceAsync(targetId);
        }
    }

    private async Task ConnectToDeviceAsync(Guid targetId)
    {
        var (pipeOk, agentSnap, _) = await _pipe.GetStatusAsync();
        var sourceId = agentSnap?.DeviceId ?? _desktopSettings.ClientDeviceId;
        var resp = await _api.RequestConnectAsync(sourceId, targetId);

        if (!resp.Authorized || resp.PeerConfig is null || resp.TargetDevice is null)
        {
            ShowBanner($"Connection blocked: {resp.DenialReason ?? "Not authorized."}", true);
            return;
        }

        string rdpTarget = resp.TargetDevice.PrivateOverlayIp;
        string pathLabel = resp.RecommendedPath.ToString();

        if (pipeOk && agentSnap is not null)
        {
            var (tunOk, tunInfo, tunErr) = await _pipe.ConnectTunnelAsync(new AgentConnectCommand(
                resp.TargetDevice.Id,
                resp.TargetDevice.Hostname,
                resp.TargetDevice.PrivateOverlayIp,
                resp.PeerConfig.WireGuardPublicKey,
                resp.PeerConfig.PublicEndpoint,
                resp.RelayEndpoint,
                resp.RelayWebSocketEndpoint,
                resp.RelayToken,
                resp.TargetRdpPort));

            if (!tunOk || tunInfo is null)
            {
                ShowBanner($"Tunnel setup failed: {tunErr}", true);
                return;
            }

            rdpTarget = tunInfo.LocalForwardEndpoint;
            pathLabel = tunInfo.ConnectionType.ToString();
        }
        else if (!string.IsNullOrWhiteSpace(resp.RelayWebSocketEndpoint) && !string.IsNullOrWhiteSpace(resp.RelayToken))
        {
            rdpTarget = _standaloneBridge.StartLoopbackBridge(
                resp.TargetDevice.Id,
                sourceId,
                resp.RelayWebSocketEndpoint,
                resp.RelayToken);
            pathLabel = "Cloud Relay (Standalone Client)";
        }
        else
        {
            ShowBanner("No relay endpoint or local Voyager Agent available to establish the tunnel.", true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                Arguments = $"/v:{rdpTarget}",
                UseShellExecute = true
            });

            ShowBanner($"Launched Windows Remote Desktop (mstsc) to {resp.TargetDevice.DisplayName} via {pathLabel} ({rdpTarget}).");
            ShowTrayBalloon("RDP Session Started", $"Connected to {resp.TargetDevice.Hostname} ({pathLabel})");
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            ShowBanner($"Failed to launch mstsc.exe: {ex.Message}", true);
        }
    }

    private async void RefreshDiagnostics_Click(object sender, RoutedEventArgs e) => await RefreshDiagnosticsAsync();

    private async Task RefreshDiagnosticsAsync()
    {
        var (ok, snap, err) = await _pipe.GetStatusAsync();
        _agentStatus = snap;

        if (!ok || snap is null)
        {
            AgentHeaderDot.Background = Brushes.IndianRed;
            DiagSummaryText.Text = $"Agent Service: OFFLINE ({err})\nRun Voyager.Agent.exe or install the VoyagerRemoteAgent Windows Service.";
            DiagLogsBox.Text = "";
            return;
        }

        AgentHeaderDot.Background = snap.Status == DeviceStatus.Revoked ? Brushes.IndianRed : Brushes.MediumSpringGreen;
        DiagSummaryText.Text =
            $"Agent Service   : Running (v{snap.AgentVersion})\n" +
            $"Device ID       : {snap.DeviceId?.ToString() ?? "Not enrolled"}\n" +
            $"Device Status   : {snap.Status}\n" +
            $"Overlay IP      : {(string.IsNullOrEmpty(snap.PrivateOverlayIp) ? "Unassigned" : snap.PrivateOverlayIp)}\n" +
            $"Transport Mode  : {snap.TransportMode} (WireGuardNT Installed: {snap.WireGuardInstalled})\n" +
            $"Active Path     : {snap.ActiveConnectionType}\n" +
            $"Last Heartbeat  : {snap.LastHeartbeatUtc?.ToLocalTime().ToString("G") ?? "Never"}\n" +
            $"Active Tunnels  : {snap.ActiveTunnels.Count}";

        DiagLogsBox.Text = string.Join(Environment.NewLine, snap.RecentLogs);
    }

    private async void DisconnectTunnels_Click(object sender, RoutedEventArgs e)
    {
        await _pipe.DisconnectAllAsync();
        await RefreshDiagnosticsAsync();
        ShowBanner("All active local tunnels disconnected.");
    }

    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var json = await _api.ExportDiagnosticsJsonAsync();
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"voyager-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.json",
                Filter = "JSON files (*.json)|*.json"
            };
            if (dialog.ShowDialog() == true)
            {
                await File.WriteAllTextAsync(dialog.FileName, json);
                ShowBanner($"Exported redacted support diagnostics to {dialog.FileName}");
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Diagnostics export failed: {ex.Message}", true);
        }
    }

    private async void EnrollLocalDevice_Click(object sender, RoutedEventArgs e)
    {
        var (tokOk, tokenOrErr) = await _api.CreateEnrollmentTokenAndEnrollUrlAsync();
        if (!tokOk)
        {
            ShowBanner($"Could not create enrollment token: {tokenOrErr}", true);
            return;
        }

        var (ok, msg) = await _pipe.EnrollAsync(new AgentEnrollCommand(
            _api.BaseUrl,
            tokenOrErr,
            Environment.MachineName,
            ["desktop-client", "windows"]));

        ShowBanner(msg, !ok);
        await RefreshAllAsync();
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        _refreshTimer.Stop();
        await _api.LogoutAsync();
        DashboardPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        MfaContainer.Visibility = Visibility.Collapsed;
        TotpBox.Text = "";
        RebuildTrayMenu();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e)
        => ((App)System.Windows.Application.Current).ExitApplication();

    private void RebuildTrayMenu()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Voyager Dashboard", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        var online = _cachedDevices.Where(d => d.Status == DeviceStatus.Online).Take(5).ToList();
        if (online.Count == 0)
        {
            var empty = new System.Windows.Forms.ToolStripMenuItem("No online devices") { Enabled = false };
            menu.Items.Add(empty);
        }
        else
        {
            foreach (var dev in online)
            {
                var capturedId = dev.Id;
                menu.Items.Add($"RDP -> {dev.DisplayName} ({dev.PrivateOverlayIp})", null,
                    (_, _) => Dispatcher.Invoke(async () => await ConnectToDeviceAsync(capturedId)));
            }
        }

        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Disconnect Tunnels", null, (_, _) => Dispatcher.Invoke(async () => await _pipe.DisconnectAllAsync()));
        menu.Items.Add("Exit Voyager", null, (_, _) => Dispatcher.Invoke(() =>
            ((App)System.Windows.Application.Current).ExitApplication()));

        _trayIcon.ContextMenuStrip = menu;
    }

    private void LoadAutoStartCheckbox()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false);
            AutoStartCheck.IsChecked = key?.GetValue("VoyagerRemoteDesktop") is not null;
        }
        catch { }
    }

    private void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            if (key is null) return;

            if (AutoStartCheck.IsChecked == true)
            {
                var exe = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    key.SetValue("VoyagerRemoteDesktop", $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue("VoyagerRemoteDesktop", false);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not update startup setting: {ex.Message}");
        }
    }
}
