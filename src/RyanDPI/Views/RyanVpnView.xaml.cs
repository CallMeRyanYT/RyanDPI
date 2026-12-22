using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using RyanDPI.Models;
using RyanDPI.Services;
using RyanDPI.Vpn;

namespace RyanDPI.Views
{
    public sealed class ProfileListDisplayItem
    {
        public string Id { get; init; } = string.Empty;
        public string TitleLine { get; init; } = string.Empty;
        public string SubtitleLine { get; init; } = string.Empty;
        public string HealthLine { get; init; } = string.Empty;
        public Visibility HealthVisibility { get; init; } = Visibility.Collapsed;
        public string FavLabel { get; init; } = "☆";
        public Brush HealthBrush { get; init; } = Brushes.Gray;
        public Brush CardBg { get; init; } = Brushes.Transparent;
        public Brush CardBorder { get; init; } = Brushes.DimGray;
    }

    public sealed class BackupDisplayItem
    {
        public string Id { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
    }

    public partial class RyanVpnView : UserControl
    {
        private RyanVpnController? _vpn;
        private Func<RyanDpiSettings>? _getDpiSettings;
        private Func<Task>? _stopHostRyanDpiAsync;
        private Func<Task>? _beforeVpnConnectSweepAsync;
        private Func<Task>? _afterVpnDisconnectRestoreAsync;
        private Func<bool, Task>? _toggleKillerModeAsync;
        private Action? _showKillerBreakdown;
        private Func<Task>? _restoreKillerToolsAsync;
        private bool _isLoadingUi;

        private readonly ObservableCollection<ProfileListDisplayItem> _profileItems = new();
        private readonly ObservableCollection<BackupDisplayItem> _backupItems = new();
        private readonly ObservableCollection<string> _splitApps = new();
        private readonly Dictionary<string, ServerHealthResult> _healthByProfileId = new(StringComparer.OrdinalIgnoreCase);

        private readonly Queue<long> _rxHistory = new();
        private readonly Queue<long> _txHistory = new();
        private const int MaxGraphSamples = 36;

        public RyanVpnView()
        {
            InitializeComponent();
            ListProfiles.ItemsSource = _profileItems;
            ListAttachedBackups.ItemsSource = _backupItems;
            ListSplitApps.ItemsSource = _splitApps;
        }

        public void BindController(
            RyanVpnController controller,
            Func<RyanDpiSettings> getDpiSettings,
            Func<Task> stopHostRyanDpiAsync,
            Func<Task>? beforeVpnConnectSweepAsync = null,
            Func<Task>? afterVpnDisconnectRestoreAsync = null,
            Func<bool, Task>? toggleKillerModeAsync = null,
            Action? showKillerBreakdown = null,
            Func<Task>? restoreKillerToolsAsync = null)
        {
            _vpn = controller;
            _getDpiSettings = getDpiSettings;
            _stopHostRyanDpiAsync = stopHostRyanDpiAsync;
            _beforeVpnConnectSweepAsync = beforeVpnConnectSweepAsync;
            _afterVpnDisconnectRestoreAsync = afterVpnDisconnectRestoreAsync;
            _toggleKillerModeAsync = toggleKillerModeAsync;
            _showKillerBreakdown = showKillerBreakdown;
            _restoreKillerToolsAsync = restoreKillerToolsAsync;

            _vpn.TelemetryUpdated += OnTelemetryUpdated;
            _vpn.Store.LoadAndDiscover();
            RefreshUiFromStore();

            // Enrich GeoIP country metadata asynchronously in the background (cached)
            _ = Task.Run(async () =>
            {
                await _vpn.Store.EnrichCountryMetadataAsync();
                _ = Dispatcher.BeginInvoke(RefreshUiFromStore);
            });
        }

        public void UpdateKillerModeBadge(KillerGuardStatusSnapshot snap)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isLoadingUi = true;
                try
                {
                    if (ChkKillerModeVpn != null) ChkKillerModeVpn.IsChecked = snap.IsEnabled;
                    if (BtnKillerBadgeVpn != null) BtnKillerBadgeVpn.Content = snap.BadgeText;
                    if (BtnKillerRestoreVpn != null)
                        BtnKillerRestoreVpn.Visibility = snap.HasSnapshotToRestore ? Visibility.Visible : Visibility.Collapsed;
                }
                finally
                {
                    _isLoadingUi = false;
                }
            });
        }

        private async void ChkKillerModeVpn_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _toggleKillerModeAsync == null) return;
            await _toggleKillerModeAsync(ChkKillerModeVpn.IsChecked == true);
        }

        private void BtnKillerBadgeVpn_Click(object sender, RoutedEventArgs e) => _showKillerBreakdown?.Invoke();

        private async void BtnKillerRestoreVpn_Click(object sender, RoutedEventArgs e)
        {
            if (_restoreKillerToolsAsync != null) await _restoreKillerToolsAsync();
        }

        public void RefreshUiFromStore()
        {
            if (_vpn == null) return;
            _isLoadingUi = true;
            try
            {
                var s = _vpn.Store.Settings;
                CardOnboarding.Visibility = s.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                TxtProfilesDirHint.Text = $"Local profiles folder (never committed to Git): {_vpn.Store.ProfilesDirectory}";

                foreach (ComboBoxItem item in CmbVpnMode.Items)
                {
                    if ((item.Tag?.ToString() ?? "") == s.Mode.ToString())
                    {
                        CmbVpnMode.SelectedItem = item;
                        break;
                    }
                }

                ChkAllowLanClients.IsChecked = s.AllowLanClients;
                PanelLanShareInfo.Visibility = s.AllowLanClients ? Visibility.Visible : Visibility.Collapsed;
                TxtVmLanShareEndpoint.Text = $"VM LAN Proxy (no-auth SOCKS5): {RyanVpnController.DetectPrimaryLanIpv4()}:{s.LanProxyPort}";
                TxtLanAllowedHostIp.Text = s.LanAllowedClientIp;

                TxtSmartBridgeVmEndpoint.Text = s.SmartBridgeVmProxyEndpoint;
                ChkAlwaysOn24x7.IsChecked = s.AlwaysOn24x7;
                ChkKillSwitch.IsChecked = s.KillSwitchEnabled;
                ChkIpv6Leak.IsChecked = s.Ipv6LeakProtection;
                TxtVpnMtu.Text = s.Mtu.ToString();

                _splitApps.Clear();
                foreach (var a in s.SplitTunnelApps) _splitApps.Add(a);

                RebuildProfileList();
                RebuildFallbackAndBackupCombos();
                UpdateConnectionButtons();
            }
            finally
            {
                _isLoadingUi = false;
            }
        }

        private void RebuildProfileList()
        {
            if (_vpn == null) return;
            var s = _vpn.Store.Settings;
            _profileItems.Clear();

            var cardAlt = (Brush)(TryFindResource("BgCardAltBrush") ?? Brushes.Black);
            var borderSubtle = (Brush)(TryFindResource("BorderSubtleBrush") ?? Brushes.DimGray);
            var accentBrush = (Brush)(TryFindResource("AccentCyanBrush") ?? Brushes.White);

            // Country-grouped & favorite-sorted ordering
            var ordered = s.Profiles
                .OrderByDescending(p => p.IsFavorite)
                .ThenBy(p => p.CountryName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var p in ordered)
            {
                bool isSelected = p.Id.Equals(s.SelectedProfileId, StringComparison.OrdinalIgnoreCase);
                string endpointText = "";
                string dualStackBadge = "";
                if (_vpn.Store.TryLoadUnifiedProfile(p, out var parsed, out _) && parsed != null)
                {
                    endpointText = parsed.EndpointDisplay;
                    if (parsed.HasDualStack) dualStackBadge = " • IPv4+IPv6";
                }

                Brush healthBrush = new SolidColorBrush(Color.FromRgb(113, 113, 122));
                string healthLine = "";
                if (_healthByProfileId.TryGetValue(p.Id, out var h))
                {
                    healthBrush = h.Grade switch
                    {
                        ServerLoadGrade.LowLoadFast => new SolidColorBrush(Color.FromRgb(0, 230, 118)),
                        ServerLoadGrade.ModerateLoad => new SolidColorBrush(Color.FromRgb(250, 204, 21)),
                        _ => new SolidColorBrush(Color.FromRgb(239, 68, 68))
                    };
                    healthLine = $"Test result: {h.Summary}";
                }

                string backupTag = p.BackupProfileIds.Count > 0 ? $" • {p.BackupProfileIds.Count} backup(s)" : "";
                _profileItems.Add(new ProfileListDisplayItem
                {
                    Id = p.Id,
                    TitleLine = $"{p.FlagEmoji} [{p.ProtocolBadge}] {p.DisplayName}{(isSelected ? "  [SELECTED]" : "")}",
                    SubtitleLine = $"{p.CountryName} ({p.CountryCode}) • {p.FileName} • {endpointText}{dualStackBadge}{backupTag}",
                    HealthLine = healthLine,
                    HealthVisibility = string.IsNullOrEmpty(healthLine) ? Visibility.Collapsed : Visibility.Visible,
                    FavLabel = p.IsFavorite ? "★" : "☆",
                    HealthBrush = healthBrush,
                    CardBg = cardAlt,
                    CardBorder = isSelected ? accentBrush : borderSubtle
                });
            }
        }

        private void RebuildFallbackAndBackupCombos()
        {
            if (_vpn == null) return;
            var s = _vpn.Store.Settings;

            CmbSmartBridgeFallback.Items.Clear();
            CmbAttachBackup.Items.Clear();
            _backupItems.Clear();

            var selected = _vpn.Store.FindById(s.SelectedProfileId);
            TxtSelectedFailoverTarget.Text = selected != null
                ? $"Selected Primary: {selected.FlagEmoji} {selected.DisplayName} ({selected.FileName})"
                : "Selected Primary: None (import a .conf profile above)";

            if (selected != null)
            {
                foreach (ComboBoxItem item in CmbFailoverStrategy.Items)
                {
                    if ((item.Tag?.ToString() ?? "") == selected.FailoverStrategy.ToString())
                    {
                        CmbFailoverStrategy.SelectedItem = item;
                        break;
                    }
                }

                int idx = 1;
                foreach (var bakId in selected.BackupProfileIds)
                {
                    var bak = _vpn.Store.FindById(bakId);
                    if (bak != null)
                    {
                        _backupItems.Add(new BackupDisplayItem
                        {
                            Id = bak.Id,
                            Label = $"Backup #{idx++}: {bak.FlagEmoji} {bak.DisplayName} ({bak.FileName})"
                        });
                    }
                }
            }

            foreach (var p in s.Profiles)
            {
                var fbItem = new ComboBoxItem { Content = $"{p.FlagEmoji} {p.DisplayName}", Tag = p.Id };
                CmbSmartBridgeFallback.Items.Add(fbItem);
                if (p.Id.Equals(s.SmartBridgeFallbackProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSmartBridgeFallback.SelectedItem = fbItem;
                }

                if (selected != null &&
                    !p.Id.Equals(selected.Id, StringComparison.OrdinalIgnoreCase) &&
                    !selected.BackupProfileIds.Contains(p.Id, StringComparer.OrdinalIgnoreCase))
                {
                    CmbAttachBackup.Items.Add(new ComboBoxItem { Content = $"{p.FlagEmoji} {p.DisplayName} ({p.FileName})", Tag = p.Id });
                }
            }

            if (CmbAttachBackup.Items.Count > 0) CmbAttachBackup.SelectedIndex = 0;
        }

        private void UpdateConnectionButtons()
        {
            if (_vpn == null) return;
            bool tunActive = _vpn.IsTunRunning;
            bool anyActive = tunActive || _vpn.IsSmartBridgeRunning;
            BtnVpnConnect.Content = tunActive ? "Disconnect RyanVPN" : "Connect RyanVPN";
            BtnToggleSmartBridge.Content = _vpn.IsSmartBridgeRunning ? "Stop Firefox Bridge" : "Start Firefox Bridge";

            // Unified Monochrome Black & White shield (turns Emerald when connected, matching RyanDPI!)
            var emerald = Color.FromRgb(0, 230, 118); // #00E676
            var accentCol = TryFindResource("AccentCyanColor") is Color ac ? ac : Colors.White;
            var activeCol = anyActive ? emerald : accentCol;
            var activeBrush = new SolidColorBrush(activeCol);

            VpnShieldOuter.Background = anyActive
                ? (TryFindResource("SuccessBgBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(8, 36, 23)))
                : new SolidColorBrush(Color.FromRgb(5, 5, 7));
            VpnShieldOuter.BorderBrush = activeBrush;
            VpnShieldPath.Stroke = activeBrush;
            VpnShieldInnerPath.Stroke = new SolidColorBrush(Color.FromArgb(136, activeCol.R, activeCol.G, activeCol.B));
            TxtVpnShieldLabel.Foreground = activeBrush;
            VpnShieldGlow.Color = activeCol;
            VpnShieldGlow.Opacity = anyActive ? 0.48 : 0.34;
            TxtActiveNodeBadge.Foreground = anyActive
                ? activeBrush
                : (TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Silver);
        }

        private void OnTelemetryUpdated(VpnTelemetrySnapshot snap)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (snap.IsRecovering)
                {
                    TxtVpnHeadline.Text = string.IsNullOrWhiteSpace(snap.RecoveryStatus)
                        ? "Recovering network..."
                        : snap.RecoveryStatus;
                    TxtActiveNodeBadge.Text = "RECOVERING";
                }
                else
                {
                    TxtVpnHeadline.Text = snap.TunRunning
                        ? $"Connected — {snap.ActiveNodeName}"
                        : (snap.SmartBridgeRunning ? $"Smart Firefox Bridge — {snap.ActiveNodeName}" : "RyanVPN Disconnected");
                    TxtActiveNodeBadge.Text = snap.ActiveNodeRole.ToUpperInvariant();
                }

                TxtActiveEndpoint.Text = string.IsNullOrWhiteSpace(snap.ActiveEndpoint)
                    ? "Endpoint: —"
                    : $"Endpoint: {snap.ActiveEndpoint}" + (string.IsNullOrEmpty(snap.LanShareAddress) ? "" : $" | LAN Share: {snap.LanShareAddress}");

                if (!string.IsNullOrWhiteSpace(snap.LastSwitchReason))
                {
                    var ts = snap.LastSwitchAtUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "";
                    TxtLastSwitch.Text = $"Last switch ({ts}): {snap.LastSwitchReason}";
                }

                TxtSpeedDown.Text = FormatRate(snap.DownloadBytesPerSec);
                TxtSpeedUp.Text = FormatRate(snap.UploadBytesPerSec);
                TxtSessionData.Text = $"{FormatBytes(snap.TotalRxBytes + snap.TotalTxBytes)} (↓{FormatBytes(snap.TotalRxBytes)} ↑{FormatBytes(snap.TotalTxBytes)})";

                var uptime = snap.ConnectedSinceUtc.HasValue
                    ? (DateTime.UtcNow - snap.ConnectedSinceUtc.Value)
                    : TimeSpan.Zero;
                TxtUptimeConns.Text = $"{(int)uptime.TotalMinutes:D2}:{uptime.Seconds:D2} • {snap.ActiveConnections}";

                string vmTag = snap.VmProxyOnline ? "VM ONLINE" : "VM OFFLINE";
                TxtSmartBridgeStatus.Text = snap.SmartBridgeRunning
                    ? $"Bridge ON (127.0.0.1:{_vpn?.Store.Settings.SmartBridgePort ?? 25344}) • {snap.BridgeRouteLabel} • {vmTag}"
                    : "Bridge Status: Stopped (Fail-closed when active)";

                if (!string.IsNullOrWhiteSpace(snap.DiagnosticWarning))
                {
                    TxtVpnDiagnosticWarning.Text = snap.DiagnosticWarning;
                    BannerVpnDiagnosticWarning.Visibility = Visibility.Visible;
                }
                else
                {
                    BannerVpnDiagnosticWarning.Visibility = Visibility.Collapsed;
                }

                UpdateThroughputGraph(snap.DownloadBytesPerSec, snap.UploadBytesPerSec);
                UpdateConnectionButtons();
            });
        }

        private void UpdateThroughputGraph(long rxRate, long txRate)
        {
            _rxHistory.Enqueue(rxRate);
            _txHistory.Enqueue(txRate);
            while (_rxHistory.Count > MaxGraphSamples) _rxHistory.Dequeue();
            while (_txHistory.Count > MaxGraphSamples) _txHistory.Dequeue();

            double w = CanvasThroughput.ActualWidth > 10 ? CanvasThroughput.ActualWidth : 480;
            double h = CanvasThroughput.ActualHeight > 10 ? CanvasThroughput.ActualHeight : 40;

            long peak = Math.Max(64 * 1024L, Math.Max(_rxHistory.DefaultIfEmpty(0).Max(), _txHistory.DefaultIfEmpty(0).Max()));
            LineDownloadGraph.Points = BuildGraphPoints(_rxHistory, peak, w, h);
            LineUploadGraph.Points = BuildGraphPoints(_txHistory, peak, w, h);
        }

        private static PointCollection BuildGraphPoints(IEnumerable<long> samples, long peak, double w, double h)
        {
            var pts = new PointCollection();
            var list = samples.ToList();
            if (list.Count == 0) return pts;
            double stepX = w / Math.Max(1, MaxGraphSamples - 1);
            int offset = MaxGraphSamples - list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                double x = (offset + i) * stepX;
                double ratio = Math.Clamp((double)list[i] / peak, 0.0, 1.0);
                double y = h - (ratio * (h - 4)) - 2;
                pts.Add(new Point(x, y));
            }
            return pts;
        }

        // ==================== USER ACTIONS ====================

        private async void BtnVpnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            BtnVpnConnect.IsEnabled = false;
            try
            {
                SaveOptionsFromUi();
                if (_vpn.IsTunRunning)
                {
                    await _vpn.StopTunAsync();
                    if (_afterVpnDisconnectRestoreAsync != null)
                        await _afterVpnDisconnectRestoreAsync();
                }
                else
                {
                    if (_beforeVpnConnectSweepAsync != null)
                        await _beforeVpnConnectSweepAsync();
                    var id = _vpn.Store.Settings.SelectedProfileId;
                    var (ok, msg) = await _vpn.StartTunAsync(id, _stopHostRyanDpiAsync);
                    if (!ok)
                    {
                        MessageBox.Show(msg, "RyanVPN", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                RefreshUiFromStore();
            }
            finally
            {
                BtnVpnConnect.IsEnabled = true;
            }
        }

        private async void BtnToggleSmartBridge_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null || _getDpiSettings == null) return;
            BtnToggleSmartBridge.IsEnabled = false;
            try
            {
                SaveOptionsFromUi();
                if (_vpn.IsSmartBridgeRunning)
                {
                    await _vpn.StopSmartFirefoxBridgeAsync();
                    HideModeCNotice();
                }
                else
                {
                    // Mode C Mutual Exclusion: starting Smart Firefox Bridge disables Inside VM Allow LAN Clients!
                    bool hadLanShare = _vpn.Store.Settings.AllowLanClients || ChkAllowLanClients.IsChecked == true;
                    if (hadLanShare)
                    {
                        var (_, notice) = ModeCMutualExclusion.Apply(_vpn.Store.Settings, ModeCFeature.HostSmartFirefoxBridge);
                        _vpn.Store.Save();
                        _isLoadingUi = true;
                        ChkAllowLanClients.IsChecked = false;
                        PanelLanShareInfo.Visibility = Visibility.Collapsed;
                        _isLoadingUi = false;
                        ShowModeCNotice(notice);
                    }
                    else
                    {
                        HideModeCNotice();
                    }

                    var (ok, msg) = await _vpn.StartSmartFirefoxBridgeAsync(_getDpiSettings());
                    if (!ok)
                    {
                        MessageBox.Show(msg, "Smart Firefox Bridge", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                RefreshUiFromStore();
            }
            finally
            {
                BtnToggleSmartBridge.IsEnabled = true;
            }
        }

        private void ShowModeCNotice(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            TxtModeCNotice.Text = message;
            BannerModeCNotice.Visibility = Visibility.Visible;
        }

        private void HideModeCNotice()
        {
            TxtModeCNotice.Text = string.Empty;
            BannerModeCNotice.Visibility = Visibility.Collapsed;
        }

        private async void BtnForceBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var (ok, msg) = await _vpn.ManualForceSwitchNodeAsync(returnToPrimary: false);
            if (!ok) MessageBox.Show(msg, "Failover", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void BtnReturnPrimary_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var (ok, msg) = await _vpn.ManualForceSwitchNodeAsync(returnToPrimary: true);
            if (!ok) MessageBox.Show(msg, "Failover", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnImportFiles_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "Import VPN Config (.conf / AmneziaWG / VLESS / Hysteria2 / JSON)",
                Filter = "VPN Configs (*.conf;*.json;*.uri;*.txt)|*.conf;*.json;*.uri;*.txt|All Files (*.*)|*.*",
                Multiselect = true
            };
            if (dlg.ShowDialog() != true) return;

            int ok = 0;
            var errors = new List<string>();
            foreach (var f in dlg.FileNames)
            {
                var (s, _, msg) = _vpn.Store.ImportConfFile(f);
                if (s) ok++; else errors.Add(msg);
            }
            RefreshUiFromStore();
            _ = _vpn.Store.EnrichCountryMetadataAsync().ContinueWith(_ => Dispatcher.BeginInvoke(RefreshUiFromStore));

            if (errors.Count > 0)
            {
                MessageBox.Show($"Imported {ok} file(s).\nErrors:\n" + string.Join("\n", errors),
                    "Import WireGuard Configs", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var dlg = new OpenFolderDialog
            {
                Title = "Select Folder Containing WireGuard .conf Files"
            };
            if (dlg.ShowDialog() != true) return;
            var (ok, fail) = _vpn.Store.ImportFolder(dlg.FolderName);
            RefreshUiFromStore();
            _ = _vpn.Store.EnrichCountryMetadataAsync().ContinueWith(_ => Dispatcher.BeginInvoke(RefreshUiFromStore));
            MessageBox.Show($"Imported {ok} WireGuard profile(s)" + (fail > 0 ? $" ({fail} skipped/invalid)." : "."),
                "Import Folder", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnPasteConfig_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var raw = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
            var win = new Window
            {
                Title = "Paste WireGuard / AmneziaWG / vless:// / hysteria2:// / JSON",
                Width = 520,
                Height = 380,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Background = (Brush)(TryFindResource("BgCanvasBrush") ?? Brushes.Black)
            };
            var grid = new Grid { Margin = new Thickness(14) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var defaultName = raw.TrimStart().StartsWith("vless://", StringComparison.OrdinalIgnoreCase)
                ? "vless_reality.uri"
                : (raw.TrimStart().StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
                   raw.TrimStart().StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
                    ? "hysteria2.uri"
                    : raw.TrimStart().StartsWith("{") ? "singbox_outbound.json" : "pasted_profile.conf";
            var nameBox = new TextBox { Text = defaultName, Height = 32, Margin = new Thickness(0, 0, 0, 8), Style = (Style)TryFindResource("ModernTextBoxStyle") };
            var bodyBox = new TextBox
            {
                Text = raw,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                VerticalContentAlignment = VerticalAlignment.Top,
                Style = (Style)TryFindResource("ModernTextBoxStyle")
            };
            var saveBtn = new Button { Content = "Import Config", Height = 36, Margin = new Thickness(0, 10, 0, 0), Style = (Style)TryFindResource("PrimaryButtonStyle") };
            saveBtn.Click += (_, _) =>
            {
                var (ok, _, msg) = _vpn.Store.ImportRawConfig(bodyBox.Text, nameBox.Text);
                if (!ok)
                {
                    MessageBox.Show(msg, "Invalid Config", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                win.DialogResult = true;
                win.Close();
            };

            Grid.SetRow(nameBox, 0);
            Grid.SetRow(bodyBox, 1);
            Grid.SetRow(saveBtn, 2);
            grid.Children.Add(nameBox);
            grid.Children.Add(bodyBox);
            grid.Children.Add(saveBtn);
            win.Content = grid;

            if (win.ShowDialog() == true)
            {
                RefreshUiFromStore();
                _ = _vpn.Store.EnrichCountryMetadataAsync().ContinueWith(_ => Dispatcher.BeginInvoke(RefreshUiFromStore));
            }
        }

        private void Root_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Root_Drop(object sender, DragEventArgs e)
        {
            if (_vpn == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            int ok = 0;
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                {
                    var (c, _) = _vpn.Store.ImportFolder(p);
                    ok += c;
                }
                else if (p.EndsWith(".conf", StringComparison.OrdinalIgnoreCase) ||
                         p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                         p.EndsWith(".uri", StringComparison.OrdinalIgnoreCase) ||
                         p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    var (s, _, _) = _vpn.Store.ImportConfFile(p);
                    if (s) ok++;
                }
            }
            if (ok > 0)
            {
                RefreshUiFromStore();
                _ = _vpn.Store.EnrichCountryMetadataAsync().ContinueWith(_ => Dispatcher.BeginInvoke(RefreshUiFromStore));
                LogService.Info($"Imported {ok} WireGuard profile(s) via Drag & Drop.");
            }
        }

        private void ProfileItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_vpn == null || sender is not FrameworkElement fe || fe.Tag is not string id) return;
            _vpn.Store.Settings.SelectedProfileId = id;
            _vpn.Store.Save();
            RefreshUiFromStore();
        }

        private void BtnToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_vpn == null || sender is not Button b || b.Tag is not string id) return;
            var p = _vpn.Store.FindById(id);
            if (p == null) return;
            p.IsFavorite = !p.IsFavorite;
            _vpn.Store.Save();
            RefreshUiFromStore();
        }

        private void BtnRenameProfile_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_vpn == null || sender is not Button b || b.Tag is not string id) return;
            var p = _vpn.Store.FindById(id);
            if (p == null) return;

            var win = new Window
            {
                Title = "Rename Profile",
                Width = 360,
                Height = 145,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Background = (Brush)(TryFindResource("BgCanvasBrush") ?? Brushes.Black)
            };
            var sp = new StackPanel { Margin = new Thickness(14) };
            var tb = new TextBox { Text = p.DisplayName, Height = 34, Style = (Style)TryFindResource("ModernTextBoxStyle") };
            var okBtn = new Button { Content = "Save Name", Height = 34, Margin = new Thickness(0, 10, 0, 0), Style = (Style)TryFindResource("PrimaryButtonStyle") };
            okBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(tb.Text))
                {
                    p.DisplayName = tb.Text.Trim();
                    _vpn.Store.Save();
                }
                win.Close();
            };
            sp.Children.Add(tb);
            sp.Children.Add(okBtn);
            win.Content = sp;
            win.ShowDialog();
            RefreshUiFromStore();
        }

        private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_vpn == null || sender is not Button b || b.Tag is not string id) return;
            var p = _vpn.Store.FindById(id);
            if (p == null) return;
            if (MessageBox.Show($"Delete WireGuard profile '{p.DisplayName}' ({p.FileName})?", "Delete Profile",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _vpn.Store.DeleteProfile(id);
            RefreshUiFromStore();
        }

        private void BtnAttachBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            if (CmbAttachBackup.SelectedItem is ComboBoxItem item && item.Tag is string bakId)
            {
                _vpn.Store.AttachBackup(_vpn.Store.Settings.SelectedProfileId, bakId);
                RefreshUiFromStore();
            }
        }

        private void BtnDetachBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null || sender is not Button b || b.Tag is not string bakId) return;
            _vpn.Store.DetachBackup(_vpn.Store.Settings.SelectedProfileId, bakId);
            RefreshUiFromStore();
        }

        private void CmbFailoverStrategy_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingUi || _vpn == null) return;
            var sel = _vpn.Store.FindById(_vpn.Store.Settings.SelectedProfileId);
            if (sel == null || CmbFailoverStrategy.SelectedItem is not ComboBoxItem item) return;
            if (Enum.TryParse<FailoverStrategy>(item.Tag?.ToString(), out var strat))
            {
                sel.FailoverStrategy = strat;
                _vpn.Store.Save();
            }
        }

        private void CmbVpnMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingUi || _vpn == null) return;
            SaveOptionsFromUi();
        }

        private async void VpnOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _vpn == null) return;

            // Mode C Mutual Exclusion: turning ON 'Inside VM: Allow LAN Clients' stops & disables Smart Firefox Bridge!
            if (ReferenceEquals(sender, ChkAllowLanClients) && ChkAllowLanClients.IsChecked == true)
            {
                bool hadBridge = _vpn.IsSmartBridgeRunning || _vpn.Store.Settings.SmartBridgeEnabled;
                var (_, notice) = ModeCMutualExclusion.Apply(_vpn.Store.Settings, ModeCFeature.VmLanProxyShare);
                if (_vpn.IsSmartBridgeRunning)
                {
                    await _vpn.StopSmartFirefoxBridgeAsync();
                }
                if (hadBridge)
                {
                    ShowModeCNotice(string.IsNullOrWhiteSpace(notice)
                        ? "Stopped 'On Host PC: Smart Firefox Bridge' automatically — VM LAN Proxy Share and Smart Firefox Bridge cannot run on the same machine."
                        : notice);
                }
                else
                {
                    HideModeCNotice();
                }
            }
            else if (ReferenceEquals(sender, ChkAllowLanClients) && ChkAllowLanClients.IsChecked == false)
            {
                HideModeCNotice();
            }

            SaveOptionsFromUi();
            PanelLanShareInfo.Visibility = ChkAllowLanClients.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            UpdateConnectionButtons();
        }

        private void TxtLanAllowedHostIp_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _vpn == null) return;
            SaveOptionsFromUi();
        }

        private void TxtVpnMtu_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || _vpn == null) return;
            SaveOptionsFromUi();
        }

        private void SaveOptionsFromUi()
        {
            if (_vpn == null) return;
            var s = _vpn.Store.Settings;
            if (CmbVpnMode.SelectedItem is ComboBoxItem mItem &&
                Enum.TryParse<VpnTunnelMode>(mItem.Tag?.ToString(), out var mode))
            {
                s.Mode = mode;
            }
            s.AllowLanClients = ChkAllowLanClients.IsChecked == true;
            s.LanAllowedClientIp = TxtLanAllowedHostIp.Text?.Trim() ?? string.Empty;
            s.SmartBridgeVmProxyEndpoint = TxtSmartBridgeVmEndpoint.Text?.Trim() ?? string.Empty;
            if (CmbSmartBridgeFallback.SelectedItem is ComboBoxItem fbItem && fbItem.Tag is string fbId)
            {
                s.SmartBridgeFallbackProfileId = fbId;
            }
            s.AlwaysOn24x7 = ChkAlwaysOn24x7.IsChecked == true;
            s.KillSwitchEnabled = ChkKillSwitch.IsChecked == true;
            s.Ipv6LeakProtection = ChkIpv6Leak.IsChecked == true;
            if (int.TryParse(TxtVpnMtu.Text, out int mtu))
            {
                s.Mtu = Math.Clamp(mtu, 1280, 1420);
                TxtVpnMtu.Text = s.Mtu.ToString();
            }
            s.SplitTunnelApps = _splitApps.ToList();
            _vpn.Store.Save();
        }

        private void BtnLoadDiscordPreset_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            _splitApps.Clear();
            foreach (var exe in DiscordCompatibilityService.BuildSingBoxDiscordProcessNames())
            {
                _splitApps.Add(exe);
            }
            foreach (ComboBoxItem item in CmbVpnMode.Items)
            {
                if ((item.Tag?.ToString() ?? "") == VpnTunnelMode.SplitTunnel.ToString())
                {
                    CmbVpnMode.SelectedItem = item;
                    break;
                }
            }
            SaveOptionsFromUi();
            LogService.Info($"Loaded Discord + Discord Phoenix Split-Tunnel preset ({_splitApps.Count} executables).");
        }

        private void BtnAddSplitApp_Click(object sender, RoutedEventArgs e)
        {
            var raw = TxtSplitAppInput.Text?.Trim();
            if (string.IsNullOrWhiteSpace(raw)) return;
            if (!_splitApps.Contains(raw, StringComparer.OrdinalIgnoreCase))
            {
                _splitApps.Add(raw);
                SaveOptionsFromUi();
            }
            TxtSplitAppInput.Clear();
        }

        private void BtnBrowseSplitApp_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select App Executable for Split Tunnel",
                Filter = "Applications (*.exe)|*.exe"
            };
            if (dlg.ShowDialog() == true)
            {
                var name = Path.GetFileName(dlg.FileName);
                if (!string.IsNullOrWhiteSpace(name) && !_splitApps.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    _splitApps.Add(name);
                    SaveOptionsFromUi();
                }
            }
        }

        private void BtnRemoveSplitApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string item)
            {
                _splitApps.Remove(item);
                SaveOptionsFromUi();
            }
        }

        private async void BtnTestAllProfiles_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            BtnTestAllProfiles.IsEnabled = false;
            try
            {
                var results = await _vpn.TestAllProfilesHealthAsync();
                foreach (var r in results) _healthByProfileId[r.ProfileId] = r;
                RebuildProfileList();
                var tspuBlocked = results.FirstOrDefault(r => r.SuspectedTspuWireGuardBlock);
                if (tspuBlocked != null)
                {
                    TxtVpnDiagnosticWarning.Text = tspuBlocked.DiagnosticWarning;
                    BannerVpnDiagnosticWarning.Visibility = Visibility.Visible;
                }
                LogService.Info($"Tested {results.Count} VPN profile(s) (honest ICMP vs handshake status).");
            }
            finally
            {
                BtnTestAllProfiles.IsEnabled = true;
            }
        }

        private async void BtnConnectFastest_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            BtnConnectFastest.IsEnabled = false;
            try
            {
                var results = await _vpn.TestAllProfilesHealthAsync();
                foreach (var r in results) _healthByProfileId[r.ProfileId] = r;
                var best = results.Where(r => r.Reachable).OrderBy(r => r.PingMs).FirstOrDefault();
                if (best == null)
                {
                    MessageBox.Show("No reachable WireGuard profiles found.", "Connect Fastest", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                _vpn.Store.Settings.SelectedProfileId = best.ProfileId;
                _vpn.Store.Save();
                RefreshUiFromStore();
                if (_beforeVpnConnectSweepAsync != null)
                    await _beforeVpnConnectSweepAsync();
                var (ok, msg) = await _vpn.StartTunAsync(best.ProfileId, _stopHostRyanDpiAsync);
                if (!ok) MessageBox.Show(msg, "Connect Fastest", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshUiFromStore();
            }
            finally
            {
                BtnConnectFastest.IsEnabled = true;
            }
        }

        private async void BtnRunLeakCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            BtnRunLeakCheck.IsEnabled = false;
            TxtLeakCheckSummary.Text = "Checking Direct Public IP, Tunnel/Bridge Exit IP, Country, City, ISP & IPv6...";
            try
            {
                var rep = await _vpn.RunLeakCheckAsync();
                BannerLeakAlert.Visibility = rep.LeakDetected ? Visibility.Visible : Visibility.Collapsed;
                TxtLeakAlertMessage.Text = rep.WarningMessage;

                var directLine = rep.DirectInfo != null
                    ? $"Direct IP:  {rep.DirectInfo.Ip} | {GeoIpCountryDetector.GetFlagEmoji(rep.DirectInfo.CountryCode)} {rep.DirectInfo.CountryName} ({rep.DirectInfo.City}) | ISP: {rep.DirectInfo.Isp}"
                    : "Direct IP:  Unavailable";
                var tunnelLine = rep.TunnelInfo != null
                    ? $"Tunnel IP:  {rep.TunnelInfo.Ip} | {GeoIpCountryDetector.GetFlagEmoji(rep.TunnelInfo.CountryCode)} {rep.TunnelInfo.CountryName} ({rep.TunnelInfo.City}) | ISP: {rep.TunnelInfo.Isp}"
                    : "Tunnel IP:  (VPN/Bridge not active or Fail-Closed)";
                var v6Line = $"IPv6 Direct Exposure: {(rep.Ipv6ExposedDirect ? "EXPOSED" : "Protected / Not exposed")}";
                var statusLine = string.IsNullOrEmpty(rep.WarningMessage) ? "Status: CLEAN (No Leak Detected)" : $"Status: {rep.WarningMessage}";
                TxtLeakCheckSummary.Text = $"{directLine}\n{tunnelLine}\n{v6Line}\n{statusLine}";
            }
            finally
            {
                BtnRunLeakCheck.IsEnabled = true;
            }
        }

        private void BtnCopyVmLanEndpoint_Click(object sender, RoutedEventArgs e)
        {
            if (_vpn == null) return;
            var ep = $"{RyanVpnController.DetectPrimaryLanIpv4()}:{_vpn.Store.Settings.LanProxyPort}";
            Clipboard.SetText(ep);
            LogService.Info($"Copied VM LAN Proxy endpoint ({ep}) to clipboard.");
        }

        private void BtnCopyFirefoxGuide_Click(object sender, RoutedEventArgs e)
        {
            int port = _vpn?.Store.Settings.SmartBridgePort ?? 25344;
            var guide =
                $"Firefox Manual Proxy Configuration (RyanPrivacy Smart Firefox Bridge):\n" +
                $"• SOCKS Host: 127.0.0.1\n" +
                $"• Port: {port}\n" +
                $"• Protocol: SOCKS v5 (leave Username/Password EMPTY)\n" +
                $"• Check: 'Proxy DNS when using SOCKS v5'\n" +
                $"• Firefox 152+ location: Search 'proxy' in Settings, or Privacy & Security -> Connection and software security -> Advanced settings.";
            Clipboard.SetText(guide);
            LogService.Info("Copied Firefox Smart Bridge instructions to clipboard.");
        }

        private static string FormatRate(long bytesPerSec)
        {
            if (bytesPerSec < 1024) return $"{bytesPerSec} B/s";
            if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:F1} KB/s";
            return $"{(bytesPerSec * 8.0) / (1024.0 * 1024.0):F2} Mbps";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }
    }
}
