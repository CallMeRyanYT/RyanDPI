using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using RyanDPI.Models;
using RyanDPI.Services;
using RyanDPI.Vpn;

namespace RyanDPI
{
    public partial class MainWindow : Window
    {
        private readonly RyanDpiEngineService _engine = new();
        private readonly RyanVpnController _vpnController = new();
        private readonly ConflictKillerService _conflictKiller = new();
        private readonly AutoUpdateService _updater = new();
        private readonly CancellationTokenSource _windowCts = new();
        private RyanDpiSettings _settings;
        private RyanDpiStatus? _currentStatus;
        private bool _isBusy;
        private bool _isUpdatingLanguage;
        private bool _lastNoticeIsSuccess = true;
        private List<SelfTestCheckResult> _lastSelfTestRaw = new();

        private readonly ObservableCollection<string> _excludedApps = new();
        private readonly ObservableCollection<string> _killerWhitelist = new();
        private readonly ObservableCollection<SelfTestDisplayItem> _selfTestItems = new();
        private IntPtr _hIconBig = IntPtr.Zero;
        private IntPtr _hIconSmall = IntPtr.Zero;

        private const int WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const int SM_CXICON = 11;
        private const int SM_CXSMICON = 49;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CreateIconFromResourceEx(
            byte[] pbIconBits, uint cbIconBits, bool fIcon, uint dwVersion,
            int cxDesired, int cyDesired, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        public MainWindow()
        {
            InitializeComponent();

            _settings = RyanDpiSettings.Load();
            LocalizationService.SetLanguage(_settings.Language);
            App.ApplyTheme(_settings.IsDarkTheme);
            UpdateThemeIcon();

            ListExcludes.ItemsSource = _excludedApps;
            ListKillerWhitelist.ItemsSource = _killerWhitelist;
            ListSelfTestResults.ItemsSource = _selfTestItems;

            _engine.ConflictKiller = _conflictKiller;
            _conflictKiller.GuardStatusChanged += OnKillerGuardStatusChanged;

            LoadSettingsIntoUI();
            ApplyLanguage();

            // First-startup Country / Region Picker (shown once for new users; always re-openable via top Region pill)
            if (!_settings.RegionConfigured && string.IsNullOrWhiteSpace(App.UpdatedToVersion))
            {
                OverlayRegionPicker.Visibility = Visibility.Visible;
            }

            TxtLogs.Text = LogService.GetRecentLogsText();
            LogService.LineLogged += OnLogLineReceived;

            // Bind RyanVPN controller + clean shutdown, mutual-exclusion guard & Killer Mode hooks
            App.CleanupVpnOnExit = () => _vpnController.EmergencyStopAllSync();
            PageVpn.BindController(
                _vpnController,
                getDpiSettings: () => _settings,
                stopHostRyanDpiAsync: StopRyanDpiForMutualExclusionAsync,
                beforeVpnConnectSweepAsync: async () =>
                {
                    if (_settings.KillerModeEnabled)
                    {
                        await _conflictKiller.SweepConflictsAsync(_settings, BuildKillerSelfContext());
                        EnsureKillerGuardSynced();
                    }
                },
                afterVpnDisconnectRestoreAsync: async () =>
                {
                    await RefreshStatusAsync();
                    await _conflictKiller.AutoRestoreIfConfiguredAsync(_settings, IsAnyRyanPrivacyEngineActive());
                    EnsureKillerGuardSynced();
                },
                toggleKillerModeAsync: SetKillerModeEnabledAsync,
                showKillerBreakdown: ShowKillerBreakdownDialog,
                restoreKillerToolsAsync: RestoreKillerToolsAsync);

            UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));

            StateChanged += (_, _) =>
            {
                _vpnController.UiVisible = WindowState != WindowState.Minimized;
            };
        }

        private async Task StopRyanDpiForMutualExclusionAsync()
        {
            var st = await _engine.GetStatusAsync();
            if (st.IsFullyActive || st.IsPartiallyRunning)
            {
                LogService.Info("[Mutual Exclusion] Stopping Host RyanDPI before starting TUN RyanVPN on the same OS...");
                await _engine.StopAsync();
                await RefreshStatusAsync();
                ShowNotice("Stopped Host RyanDPI cleanly before starting TUN RyanVPN (mutual exclusion guard).", isSuccess: true);
            }
        }

        private async Task StopTunVpnForMutualExclusionAsync()
        {
            if (_vpnController.IsTunRunning)
            {
                LogService.Info("[Mutual Exclusion] Stopping TUN RyanVPN before starting Host RyanDPI (Smart Firefox Bridge remains active if running)...");
                await _vpnController.StopTunAsync();
                PageVpn.RefreshUiFromStore();
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Crash recovery: if RyanDPI is stopped while an un-restored DNS/DoH snapshot exists, restore user DNS cleanly!
            await _engine.RecoverStaleDnsSnapshotIfEngineStoppedAsync();
            await RefreshStatusAsync();
            await _conflictKiller.RecoverCrashSnapshotIfIdleAsync(_settings, IsAnyRyanPrivacyEngineActive());
            EnsureKillerGuardSynced();
            UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));

            if (App.AutoConnectVpnOnStartup)
            {
                OverlayRegionPicker.Visibility = Visibility.Collapsed;
                NavVpn.IsChecked = true;
                var selId = _vpnController.Store.Settings.SelectedProfileId;
                if (!string.IsNullOrWhiteSpace(selId))
                {
                    LogService.Info($"[Startup] Auto-connecting RyanVPN profile '{selId}'...");
                    var (ok, msg) = await _vpnController.StartTunAsync(selId, StopRyanDpiForMutualExclusionAsync);
                    LogService.Info($"[Startup] Auto-connect RyanVPN ok={ok}: {msg}");
                    PageVpn.RefreshUiFromStore();
                }
                return;
            }

            if (App.AutoStartBridgeOnStartup)
            {
                OverlayRegionPicker.Visibility = Visibility.Collapsed;
                NavVpn.IsChecked = true;
                LogService.Info("[Startup] Auto-starting Mode C Smart Firefox Bridge...");
                var (ok, msg) = await _vpnController.StartSmartFirefoxBridgeAsync(_settings);
                LogService.Info($"[Startup] Smart Firefox Bridge ok={ok}: {msg}");
                PageVpn.RefreshUiFromStore();
                return;
            }

            if (!string.IsNullOrWhiteSpace(App.UpdatedToVersion))
            {
                await HandlePostUpdateStartupAsync(App.UpdatedToVersion);
                await EnsureAlwaysOnVpnRestoredAsync();
                return;
            }

            await EnsureAlwaysOnVpnRestoredAsync();

            if (_settings.AutoUpdateOnStartup && !App.SkipAutoUpdateCheck)
            {
                await CheckAndApplyUpdateAsync(isManualCheck: false);
            }
        }

        private async Task EnsureAlwaysOnVpnRestoredAsync()
        {
            var vs = _vpnController.Store.Settings;
            if (vs.VpnEnabled && vs.AlwaysOn24x7 && !_vpnController.IsTunRunning && !string.IsNullOrWhiteSpace(vs.SelectedProfileId))
            {
                LogService.Info($"[RyanVPN-24x7] Restoring enabled 24/7 RyanVPN service for profile '{vs.SelectedProfileId}'...");
                var (ok, msg) = await _vpnController.StartTunAsync(vs.SelectedProfileId, StopRyanDpiForMutualExclusionAsync);
                LogService.Info($"[RyanVPN-24x7] Restore ok={ok}: {msg}");
                PageVpn.RefreshUiFromStore();
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyNativeWindowIcons();
        }

        private void ApplyNativeWindowIcons()
        {
            // Explicitly push BIG (taskbar / Alt-Tab) and SMALL (window) HICONs via WM_SETICON
            // directly from the embedded ryanprivacy.ico so Windows 11 Taskbar never shows a stale cached icon.
            try
            {
                var sri = Application.GetResourceStream(new Uri("pack://application:,,,/RyanPrivacy;component/Resources/ryanprivacy.ico", UriKind.Absolute));
                if (sri == null) return;

                byte[] icoBytes;
                using (var ms = new MemoryStream())
                {
                    sri.Stream.CopyTo(ms);
                    icoBytes = ms.ToArray();
                }

                if (icoBytes.Length < 22) return;

                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                int bigTarget = Math.Max(48, GetSystemMetrics(SM_CXICON));
                int smallTarget = Math.Max(16, GetSystemMetrics(SM_CXSMICON));

                _hIconBig = CreateBestIconFromIco(icoBytes, bigTarget);
                _hIconSmall = CreateBestIconFromIco(icoBytes, smallTarget);

                if (_hIconBig != IntPtr.Zero)
                {
                    SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, _hIconBig);
                }
                if (_hIconSmall != IntPtr.Zero)
                {
                    SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, _hIconSmall);
                }
            }
            catch
            {
                // Fall back cleanly to XAML Window.Icon
            }
        }

        private static IntPtr CreateBestIconFromIco(byte[] icoBytes, int targetSize)
        {
            int count = BitConverter.ToUInt16(icoBytes, 4);
            int bestIndex = -1;
            int bestScore = int.MaxValue;

            for (int i = 0; i < count; i++)
            {
                int entryOff = 6 + i * 16;
                if (entryOff + 16 > icoBytes.Length) break;

                int w = icoBytes[entryOff] == 0 ? 256 : icoBytes[entryOff];
                // Prefer exact match or smallest frame >= targetSize
                int score = w >= targetSize ? (w - targetSize) : (1000 + (targetSize - w));
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                }
            }

            if (bestIndex < 0) return IntPtr.Zero;

            int off = 6 + bestIndex * 16;
            int dataLen = BitConverter.ToInt32(icoBytes, off + 8);
            int dataOff = BitConverter.ToInt32(icoBytes, off + 12);
            if (dataLen <= 0 || dataOff < 0 || dataOff + dataLen > icoBytes.Length) return IntPtr.Zero;

            var frameBytes = new byte[dataLen];
            Buffer.BlockCopy(icoBytes, dataOff, frameBytes, 0, dataLen);

            return CreateIconFromResourceEx(frameBytes, (uint)dataLen, true, 0x00030000, targetSize, targetSize, 0);
        }

        protected override void OnClosed(EventArgs e)
        {
            try
            {
                _conflictKiller.GuardStatusChanged -= OnKillerGuardStatusChanged;
                _conflictKiller.StopActiveGuard();
                _vpnController.EmergencyStopAllSync();

                // Auto-restore stopped tools on graceful exit ONLY if no RyanDPI/RyanVPN background service remains running!
                bool anyBgServiceActive =
                    ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName) == ComponentState.Running ||
                    _vpnController.IsVpnServiceRunning;
                if (!anyBgServiceActive &&
                    _settings.KillerModeBehavior == KillerModeBehavior.PauseAndAutoRestore &&
                    _conflictKiller.HasPendingSnapshot)
                {
                    _conflictKiller.RestoreSnapshotAsync(_settings).GetAwaiter().GetResult();
                }

                _conflictKiller.Dispose();
                _windowCts.Cancel();
                _windowCts.Dispose();
            }
            catch
            {
                // Ignore cancellation disposal errors
            }
            if (_hIconBig != IntPtr.Zero) { DestroyIcon(_hIconBig); _hIconBig = IntPtr.Zero; }
            if (_hIconSmall != IntPtr.Zero) { DestroyIcon(_hIconSmall); _hIconSmall = IntPtr.Zero; }
            LogService.LineLogged -= OnLogLineReceived;
            base.OnClosed(e);
        }

        private void OnLogLineReceived(string line)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (TxtLogs.LineCount > 500)
                {
                    TxtLogs.Text = LogService.GetRecentLogsText();
                }
                else
                {
                    if (!string.IsNullOrEmpty(TxtLogs.Text))
                    {
                        TxtLogs.AppendText(Environment.NewLine);
                    }
                    TxtLogs.AppendText(line);
                }
                TxtLogs.ScrollToEnd();
            });
        }

        #region Window, Language & Navigation Controls

        private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        private void BtnLanguageToggle_Click(object sender, RoutedEventArgs e)
        {
            PopulateLanguagePickerButtons();
            OverlayLanguagePicker.Visibility = Visibility.Visible;
        }

        private void BtnCloseLanguagePicker_Click(object sender, RoutedEventArgs e)
        {
            OverlayLanguagePicker.Visibility = Visibility.Collapsed;
        }

        private void PopulateLanguagePickerButtons()
        {
            GridLanguageOptions.Children.Clear();
            var current = LocalizationService.NormalizeLanguage(_settings.Language);
            var accentBrush = (Brush)TryFindResource("AccentCyanBrush") ?? Brushes.Crimson;
            var primaryText = (Brush)TryFindResource("TextPrimaryBrush") ?? Brushes.White;
            var secondaryText = (Brush)TryFindResource("TextSecondaryBrush") ?? Brushes.LightGray;
            var secondaryBtnStyle = TryFindResource("SecondaryButtonStyle") as Style;

            foreach (var opt in LocalizationService.AllLanguages)
            {
                var isSelected = opt.Code == current;
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(new TextBlock
                {
                    Text = opt.ShortLabel,
                    FontWeight = FontWeights.Bold,
                    FontSize = 11.5,
                    Foreground = isSelected ? accentBrush : secondaryText,
                    Width = 28,
                    VerticalAlignment = VerticalAlignment.Center
                });
                panel.Children.Add(new TextBlock
                {
                    Text = opt.NativeName,
                    FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold,
                    FontSize = 12,
                    Foreground = primaryText,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var btn = new Button
                {
                    Content = panel,
                    Tag = opt.Code,
                    Style = secondaryBtnStyle,
                    Height = 40,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 0, 10, 0),
                    Margin = new Thickness(4)
                };
                if (isSelected)
                {
                    btn.BorderBrush = accentBrush;
                    btn.BorderThickness = new Thickness(1.4);
                }
                btn.Click += (_, _) => SelectLanguage(opt.Code);
                GridLanguageOptions.Children.Add(btn);
            }
        }

        public void SelectLanguage(string languageCode)
        {
            _settings.Language = LocalizationService.NormalizeLanguage(languageCode);
            _settings.Save();
            LocalizationService.SetLanguage(_settings.Language);
            OverlayLanguagePicker.Visibility = Visibility.Collapsed;
            ApplyLanguage();
        }

        private void BtnRegionPicker_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            OverlayRegionPicker.Visibility = Visibility.Visible;
        }

        private void BtnCloseRegionPicker_Click(object sender, RoutedEventArgs e)
        {
            _settings.RegionConfigured = true;
            _settings.Save();
            OverlayRegionPicker.Visibility = Visibility.Collapsed;
        }

        private async void BtnPickRegion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            if (!Enum.TryParse<RegionPreset>(tag, out var region)) return;

            _settings.ApplyRegionPreset(region);
            _settings.Save();

            OverlayRegionPicker.Visibility = Visibility.Collapsed;
            LoadSettingsIntoUI();
            ApplyLanguage();

            if (_currentStatus != null && _currentStatus.IsInstalled)
            {
                SetBusy(true, showProgressCard: false);
                try
                {
                    var res = await _engine.ApplySettingsAndRestartAsync(_settings);
                    await ShowResultOrOfferRootAclRepairAsync(res);
                }
                finally
                {
                    SetBusy(false);
                    await RefreshStatusAsync();
                }
            }
            else if (_currentStatus != null)
            {
                RenderStatus(_currentStatus);
            }
        }

        private string GetRegionShortTag(RegionPreset region) => region switch
        {
            RegionPreset.Turkey => LocalizationService.T("Region_TurkeyTag"),
            RegionPreset.Russia => LocalizationService.T("Region_RussiaTag"),
            RegionPreset.Brazil => LocalizationService.T("Region_BrazilTag"),
            _ => LocalizationService.T("Region_GlobalTag")
        };

        public void ApplyLanguage()
        {
            _isUpdatingLanguage = true;
            try
            {
                // Title bar & Navigation
                TxtBrandBadge.Text = LocalizationService.T("Badge_AllAppsSpeed");
                BtnRegionPicker.Content = GetRegionShortTag(_settings.Region);
                BtnRegionPicker.ToolTip = LocalizationService.T("RegionButton_Tooltip");
                BtnLanguageToggle.Content = LocalizationService.T("LangButton_Text");
                BtnLanguageToggle.ToolTip = LocalizationService.T("LangButton_Tooltip");
                BtnThemeToggle.ToolTip = LocalizationService.T("ThemeButton_Tooltip");
                BtnMinimize.ToolTip = LocalizationService.T("Minimize_Tooltip");
                BtnClose.ToolTip = LocalizationService.T("Close_Tooltip");
                BtnRefreshStatus.ToolTip = LocalizationService.T("Refresh_Tooltip");

                // First-startup / Country Picker overlay
                TxtRegionPickerTitle.Text = LocalizationService.T("Region_PickerTitle");
                TxtRegionPickerSubtitle.Text = LocalizationService.T("Region_PickerSubtitle");
                TxtPickGlobalTitle.Text = LocalizationService.T("Region_GlobalTitle");
                TxtPickGlobalDesc.Text = LocalizationService.T("Region_GlobalDesc");
                TxtPickTurkeyTitle.Text = LocalizationService.T("Region_TurkeyTitle");
                TxtPickTurkeyDesc.Text = LocalizationService.T("Region_TurkeyDesc");
                TxtPickRussiaTitle.Text = LocalizationService.T("Region_RussiaTitle");
                TxtPickRussiaDesc.Text = LocalizationService.T("Region_RussiaDesc");
                TxtPickBrazilTitle.Text = LocalizationService.T("Region_BrazilTitle");
                TxtPickBrazilDesc.Text = LocalizationService.T("Region_BrazilDesc");
                BtnCloseRegionPicker.Content = LocalizationService.T("Region_PickerClose");
                BtnCloseLanguagePicker.Content = LocalizationService.T("Close_Tooltip");

                NavHome.Content = "RyanDPI";
                NavVpn.Content = "RyanVPN";
                NavSettings.Content = LocalizationService.T("Nav_Settings");
                NavTools.Content = LocalizationService.T("Nav_Tools");

                // Health Strip headers
                TxtPillEngineTitle.Text = LocalizationService.T("Pill_EngineTitle");
                TxtPillRouterTitle.Text = LocalizationService.T("Pill_RouterTitle");
                TxtPillDnsTitle.Text = LocalizationService.T("Pill_DnsTitle");

                // Home controls
                BtnRestartEngine.Content = LocalizationService.T("Btn_Reinstall");
                BtnQuickUninstall.Content = LocalizationService.T("Btn_Uninstall");
                BtnRebootNow.Content = LocalizationService.T("Btn_RestartPc");

                // Self-Test card
                TxtSelfTestTitle.Text = LocalizationService.T("SelfTest_Title");
                TxtSelfTestSubtitle.Text = LocalizationService.T("SelfTest_Subtitle");
                if (!_isBusy)
                {
                    BtnRunSelfTest.Content = LocalizationService.T("SelfTest_Run");
                }
                TxtSelfTestPlaceholder.Text = LocalizationService.T("SelfTest_Placeholder");

                // Settings page — Region & Brazil Split Tunnel
                TxtRegionSectionTitle.Text = LocalizationService.T("Settings_RegionTitle");
                ItemRegionGlobal.Content = LocalizationService.T("Region_GlobalTitle");
                ItemRegionTurkey.Content = LocalizationService.T("Region_TurkeyTitle");
                ItemRegionRussia.Content = LocalizationService.T("Region_RussiaTitle");
                ItemRegionBrazil.Content = LocalizationService.T("Region_BrazilTitle");
                RefreshComboSelectionDisplay(CmbRegion);

                TxtBrazilSectionTitle.Text = LocalizationService.T("Settings_BrazilCardTitle");
                TxtBrazilNotice.Text = LocalizationService.T("Settings_BrazilNotice");
                ItemBrazilWarp.Content = LocalizationService.T("Brazil_TunnelWarp");
                ItemBrazilCustom.Content = LocalizationService.T("Brazil_TunnelCustom");
                RefreshComboSelectionDisplay(CmbBrazilTunnel);
                TxtCustomSocksEndpointLabel.Text = LocalizationService.T("Brazil_CustomEndpointLabel");
                TxtCustomSocksUserLabel.Text = LocalizationService.T("Brazil_CustomUserLabel");
                TxtCustomSocksPassLabel.Text = LocalizationService.T("Brazil_CustomPassLabel");
                TxtBrazilUdpTitle.Text = LocalizationService.T("Brazil_UdpTitle");
                TxtBrazilUdpDesc.Text = LocalizationService.T("Brazil_UdpDesc");
                TxtBrazilBrowsersTitle.Text = LocalizationService.T("Brazil_BrowsersTitle");
                TxtBrazilBrowsersDesc.Text = LocalizationService.T("Brazil_BrowsersDesc");

                // Settings page — DPI Profile
                TxtProfileSectionTitle.Text = LocalizationService.T("Settings_ProfileTitle");
                ItemProfileAuto.Content = LocalizationService.T("Profile_AutoUniversal");
                ItemProfileTurkey.Content = LocalizationService.T("Profile_TurkeyBtk");
                ItemProfileRussia.Content = LocalizationService.T("Profile_RussiaTspu");
                ItemProfileClassic.Content = LocalizationService.T("Profile_Classic");
                ItemProfileStrict.Content = LocalizationService.T("Profile_StrictIsp");
                ItemProfileCustom.Content = LocalizationService.T("Profile_Custom");
                RefreshComboSelectionDisplay(CmbProfile);
                TxtCustomArgsLabel.Text = LocalizationService.T("Settings_CustomArgsLabel");

                TxtDnsSectionTitle.Text = LocalizationService.T("Settings_DnsTitle");
                ItemDnsEncrypted.Content = LocalizationService.T("Dns_Encrypted");
                ItemDnsNativeDoH.Content = LocalizationService.T("Dns_NativeDoH");
                ItemDnsKeepSystem.Content = LocalizationService.T("Dns_KeepSystem");
                RefreshComboSelectionDisplay(CmbDnsMode);

                TxtNetworkSectionTitle.Text = LocalizationService.T("Settings_NetworkTitle");
                TxtBypassLanTitle.Text = LocalizationService.T("Settings_BypassLanTitle");
                TxtBypassLanDesc.Text = LocalizationService.T("Settings_BypassLanDesc");
                TxtTunnelUdpTitle.Text = LocalizationService.T("Settings_TunnelUdpTitle");
                TxtTunnelUdpDesc.Text = LocalizationService.T("Settings_TunnelUdpDesc");
                TxtAutoUpdateTitle.Text = LocalizationService.T("Settings_AutoUpdateTitle");
                TxtAutoUpdateDesc.Text = LocalizationService.T("Settings_AutoUpdateDesc");

                TxtExcludesSectionTitle.Text = LocalizationService.T("Settings_ExcludesTitle");
                TxtExcludesDesc.Text = LocalizationService.T("Settings_ExcludesDesc");
                TxtExcludeInput.ToolTip = LocalizationService.T("Settings_ExcludeTooltip");
                BtnAddExclude.Content = LocalizationService.T("Btn_Add");
                BtnBrowseExclude.Content = LocalizationService.T("Btn_Browse");
                TxtNoExcludes.Text = LocalizationService.T("Settings_NoExcludes");
                if (!_isBusy)
                {
                    BtnSaveApplySettings.Content = LocalizationService.T("Btn_SaveApply");
                }

                // Tools & Logs page
                TxtToolsSectionTitle.Text = LocalizationService.T("Tools_Title");
                BtnResetDns.Content = LocalizationService.T("Btn_ResetDns");
                BtnOpenLogs.Content = LocalizationService.T("Btn_OpenLogs");
                BtnToolsUninstall.Content = LocalizationService.T("Btn_UninstallFull");
                TxtLogsSectionTitle.Text = LocalizationService.T("Logs_Title");
                BtnCopyLogs.Content = LocalizationService.T("Btn_Copy");
                BtnClearLogs.Content = LocalizationService.T("Btn_Clear");
                TxtAboutVersion.Text = $"RyanPrivacy v{AutoUpdateService.GetCurrentVersionString()} — RyanDPI + RyanVPN";
                TxtAboutSubtitle.Text = "Global Zero-Lag DPI Bypass (RyanDPI) + Multi-Profile WireGuard VPN & Smart Firefox Bridge (RyanVPN).";
                if (!_isBusy)
                {
                    BtnCheckUpdates.Content = LocalizationService.T("Btn_CheckUpdates");
                }

                UpdateRegionSectionVisibility();
                UpdateProfileDescription();
                UpdateDnsDescription();

                if (_currentStatus != null)
                {
                    RenderStatus(_currentStatus);
                }
                else
                {
                    TxtStatusHeadline.Text = LocalizationService.T("Status_CheckingHeadline");
                    TxtStatusSubtitle.Text = LocalizationService.T("Status_CheckingSubtitle");
                    TxtEngineState.Text = LocalizationService.T("State_Checking");
                    TxtRouterState.Text = LocalizationService.T("State_Checking");
                    TxtDnsState.Text = LocalizationService.T("State_Checking");
                    BtnCleanLegacy.Content = LocalizationService.T("Btn_CleanLegacy");
                }

                if (_lastSelfTestRaw.Count > 0)
                {
                    RenderSelfTestResults(_lastSelfTestRaw);
                }
            }
            finally
            {
                _isUpdatingLanguage = false;
            }
        }

        private static void RefreshComboSelectionDisplay(ComboBox combo)
        {
            var idx = combo.SelectedIndex;
            if (idx >= 0)
            {
                combo.SelectedIndex = -1;
                combo.SelectedIndex = idx;
            }
        }

        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            _settings.IsDarkTheme = !_settings.IsDarkTheme;
            _settings.Save();
            App.ApplyTheme(_settings.IsDarkTheme);
            UpdateThemeIcon();

            // Re-apply semantic brushes from the newly loaded dictionary
            if (_currentStatus != null)
            {
                RenderStatus(_currentStatus);
            }
            if (PanelNotice.Visibility == Visibility.Visible)
            {
                ApplyNoticeColors(_lastNoticeIsSuccess);
            }
            if (_lastSelfTestRaw.Count > 0)
            {
                RenderSelfTestResults(_lastSelfTestRaw);
            }
        }

        private void UpdateThemeIcon()
        {
            IconSun.Visibility = _settings.IsDarkTheme ? Visibility.Visible : Visibility.Collapsed;
            IconMoon.Visibility = _settings.IsDarkTheme ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (PageHome == null || PageVpn == null || PageSettings == null || PageTools == null) return;

            PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageVpn.Visibility = NavVpn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageTools.Visibility = NavTools.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        #endregion

        #region Status & Busy State

        private async Task RefreshStatusAsync()
        {
            try
            {
                var status = await _engine.GetStatusAsync();
                _currentStatus = status;
                RenderStatus(status);
                await RefreshExternalDpiBannerAsync();
            }
            catch (Exception ex)
            {
                LogService.Error($"Status check failed: {ex.Message}");
            }
        }

        private async Task RefreshExternalDpiBannerAsync()
        {
            try
            {
                var report = await Task.Run(() => ExternalDpiConflictService.DetectConflicts());
                if (report.HasConflicts)
                {
                    TxtExternalDpiWarning.Text = report.BannerMessage;
                    BtnPauseExternalDpi.Visibility = Visibility.Visible;
                    BtnResumeExternalDpi.Visibility = report.HasPausedExternalState ? Visibility.Visible : Visibility.Collapsed;
                    BannerExternalDpiConflict.Visibility = Visibility.Visible;
                }
                else if (report.HasPausedExternalState)
                {
                    TxtExternalDpiWarning.Text = "External DPI (zapret/GoodbyeDPI) is temporarily paused — click Resume External DPI anytime to re-enable it.";
                    BtnPauseExternalDpi.Visibility = Visibility.Collapsed;
                    BtnResumeExternalDpi.Visibility = Visibility.Visible;
                    BannerExternalDpiConflict.Visibility = Visibility.Visible;
                }
                else
                {
                    BannerExternalDpiConflict.Visibility = Visibility.Collapsed;
                }
            }
            catch { }
        }

        private void RenderStatus(RyanDpiStatus status)
        {
            var successBrush = (Brush)FindResource("SuccessBrush");
            var successBg = (Brush)FindResource("SuccessBgBrush");
            var warnBrush = (Brush)FindResource("WarningBrush");
            var warnBg = (Brush)FindResource("WarningBgBrush");
            var accentBrush = (Brush)FindResource("AccentCyanBrush");
            var mutedBrush = (Brush)FindResource("TextMutedBrush");
            var cardAltBrush = (Brush)FindResource("BgCardAltBrush");

            // Hero Shield-DPI emblem & headline
            if (status.IsFullyActive)
            {
                StatusOrbOuter.Background = successBg;
                StatusOrbOuter.BorderBrush = successBrush;
                StatusShieldPath.Stroke = successBrush;
                StatusShieldInnerPath.Stroke = new SolidColorBrush(Color.FromArgb(130, 0, 230, 118));
                StatusShieldText.Foreground = successBrush;
                StatusShieldGlow.Color = (Color)FindResource("SuccessColor");

                TxtStatusHeadline.Text = LocalizationService.T("Status_ActiveHeadline");
                TxtStatusSubtitle.Text = _settings.Region == RegionPreset.Brazil
                    ? LocalizationService.T("Status_ActiveSubtitleBrazil")
                    : LocalizationService.T("Status_ActiveSubtitle");

                BtnPrimaryAction.Content = LocalizationService.T("Status_ActiveCta");
                BtnPrimaryAction.Style = (Style)FindResource("SuccessButtonStyle");
                TxtActionCaption.Text = LocalizationService.T("Status_ActiveCaption");
                PanelInstalledActions.Visibility = Visibility.Visible;
            }
            else if (status.IsInstalled)
            {
                StatusOrbOuter.Background = warnBg;
                StatusOrbOuter.BorderBrush = warnBrush;
                StatusShieldPath.Stroke = warnBrush;
                StatusShieldInnerPath.Stroke = new SolidColorBrush(Color.FromArgb(130, 255, 176, 32));
                StatusShieldText.Foreground = warnBrush;
                StatusShieldGlow.Color = (Color)FindResource("WarningColor");

                TxtStatusHeadline.Text = status.IsPartiallyRunning
                    ? LocalizationService.T("Status_PartialHeadline")
                    : LocalizationService.T("Status_PausedHeadline");
                TxtStatusSubtitle.Text = status.IsPartiallyRunning
                    ? LocalizationService.T("Status_PartialSubtitle")
                    : LocalizationService.T("Status_PausedSubtitle");

                BtnPrimaryAction.Content = LocalizationService.T("Status_PausedCta");
                BtnPrimaryAction.Style = (Style)FindResource("PrimaryButtonStyle");
                TxtActionCaption.Text = LocalizationService.T("Status_PausedCaption");
                PanelInstalledActions.Visibility = Visibility.Visible;
            }
            else
            {
                StatusOrbOuter.Background = _settings.IsDarkTheme
                    ? new SolidColorBrush(Color.FromRgb(5, 5, 7))
                    : cardAltBrush;
                StatusOrbOuter.BorderBrush = accentBrush;
                StatusShieldPath.Stroke = accentBrush;
                var standbyCol = (Color)FindResource("AccentCyanColor");
                StatusShieldInnerPath.Stroke = new SolidColorBrush(Color.FromArgb(136, standbyCol.R, standbyCol.G, standbyCol.B));
                StatusShieldText.Foreground = accentBrush;
                StatusShieldGlow.Color = standbyCol;

                TxtStatusHeadline.Text = LocalizationService.T("Status_ReadyHeadline");
                TxtStatusSubtitle.Text = status.HasLegacyServices
                    ? LocalizationService.Tf("Status_ReadyLegacySubtitle", string.Join(", ", status.DetectedLegacyServices))
                    : (_settings.Region == RegionPreset.Brazil
                        ? LocalizationService.T("Status_ReadySubtitleBrazil")
                        : LocalizationService.T("Status_ReadySubtitle"));

                BtnPrimaryAction.Content = LocalizationService.T("Status_ReadyCta");
                BtnPrimaryAction.Style = (Style)FindResource("PrimaryButtonStyle");
                TxtActionCaption.Text = LocalizationService.T("Status_ReadyCaption");
                PanelInstalledActions.Visibility = Visibility.Collapsed;
            }

            // Show 1-Click Russia (TSPU) Auto-Strategy Scanner whenever Russia region is active
            if (PanelRuAutoScanner != null)
            {
                PanelRuAutoScanner.Visibility = _settings.Region == RegionPreset.Russia
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            // 3 Health Pills
            SetPill(DotEngine, TxtEngineState, status.EngineState,
                status.IsKernelWinWsMode ? "WinWS Kernel" : LocalizationService.T("State_Running"),
                LocalizationService.T("State_Stopped"),
                LocalizationService.T("State_NotSet"));

            if (status.IsKernelWinWsMode)
            {
                SetPill(DotRouter, TxtRouterState, status.EngineState,
                    "Direct Kernel",
                    LocalizationService.T("State_Paused"),
                    LocalizationService.T("State_NotSet"));
            }
            else
            {
                SetPill(DotRouter, TxtRouterState, status.RouterState,
                    _settings.Region == RegionPreset.Brazil
                        ? LocalizationService.T("State_DiscordOnly")
                        : LocalizationService.T("State_AllApps"),
                    LocalizationService.T("State_Paused"),
                    LocalizationService.T("State_NotSet"));
            }

            bool keepingUserDoh = status.KeepingUserSecureDns;
            if (BadgeKeepingSecureDns != null)
            {
                BadgeKeepingSecureDns.Visibility = keepingUserDoh ? Visibility.Visible : Visibility.Collapsed;
            }

            if (keepingUserDoh)
            {
                DotDns.Fill = successBrush;
                TxtDnsState.Text = "User DoH Kept";
            }
            else if (status.DnsProxyState == ComponentState.Running)
            {
                DotDns.Fill = successBrush;
                TxtDnsState.Text = LocalizationService.T("State_Encrypted");
            }
            else if (_settings.DnsMode == DnsProtectionMode.WindowsNativeDoH && status.IsInstalled)
            {
                DotDns.Fill = successBrush;
                TxtDnsState.Text = LocalizationService.T("State_NativeDoH");
            }
            else if (status.DnsProxyState == ComponentState.Stopped)
            {
                DotDns.Fill = warnBrush;
                TxtDnsState.Text = LocalizationService.T("State_Stopped");
            }
            else
            {
                DotDns.Fill = mutedBrush;
                TxtDnsState.Text = _settings.DnsMode == DnsProtectionMode.KeepSystemDns
                    ? LocalizationService.T("State_Custom")
                    : LocalizationService.T("State_Default");
            }

            // Update Tools legacy button label if legacy services exist
            BtnCleanLegacy.Content = status.HasLegacyServices
                ? LocalizationService.Tf("Btn_CleanLegacyCount", status.DetectedLegacyServices.Count)
                : LocalizationService.T("Btn_CleanLegacy");
        }

        private void SetPill(System.Windows.Shapes.Ellipse dot, TextBlock label, ComponentState state,
            string runningText, string stoppedText, string notInstalledText)
        {
            switch (state)
            {
                case ComponentState.Running:
                    dot.Fill = (Brush)FindResource("SuccessBrush");
                    label.Text = runningText;
                    break;
                case ComponentState.Stopped:
                    dot.Fill = (Brush)FindResource("WarningBrush");
                    label.Text = stoppedText;
                    break;
                default:
                    dot.Fill = (Brush)FindResource("TextMutedBrush");
                    label.Text = notInstalledText;
                    break;
            }
        }

        private void SetBusy(bool busy, bool showProgressCard = false)
        {
            _isBusy = busy;
            BtnPrimaryAction.IsEnabled = !busy;
            BtnRestartEngine.IsEnabled = !busy;
            BtnQuickUninstall.IsEnabled = !busy;
            BtnRunSelfTest.IsEnabled = !busy;
            BtnRefreshStatus.IsEnabled = !busy;
            BtnSaveApplySettings.IsEnabled = !busy;
            BtnResetDns.IsEnabled = !busy;
            if (BtnRestoreOriginalDns != null) BtnRestoreOriginalDns.IsEnabled = !busy;
            if (BtnAutoFindRuStrategy != null) BtnAutoFindRuStrategy.IsEnabled = !busy;
            if (BtnPauseExternalDpi != null) BtnPauseExternalDpi.IsEnabled = !busy;
            if (BtnResumeExternalDpi != null) BtnResumeExternalDpi.IsEnabled = !busy;
            BtnCleanLegacy.IsEnabled = !busy;
            BtnToolsUninstall.IsEnabled = !busy;
            BtnCheckUpdates.IsEnabled = !busy;

            PanelProgress.Visibility = (busy && showProgressCard) ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task ShowResultOrOfferRootAclRepairAsync(OperationResult res)
        {
            if (!res.Success && !string.IsNullOrWhiteSpace(res.RootAclPolicyFailureReason))
            {
                var confirm = MessageBox.Show(
                    LocalizationService.Tf("Confirm_RootAclBody", res.RootAclPolicyFailureReason),
                    LocalizationService.T("Confirm_RootAclTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm == MessageBoxResult.Yes)
                {
                    var repaired = await _engine.RepairSystemRootAclAndStartAsync(_settings);
                    ShowNotice(repaired.Message, repaired.Success, repaired.RequiresReboot);
                    if (repaired.Success)
                    {
                        OfferDiscordRestartIfNeededForBrazil();
                    }
                    return;
                }
            }

            ShowNotice(res.Message, res.Success, res.RequiresReboot);
            if (res.Success)
            {
                OfferDiscordRestartIfNeededForBrazil();
            }
        }

        private void OfferDiscordRestartIfNeededForBrazil()
        {
            if (_settings.Region != RegionPreset.Brazil) return;
            if (!RyanDpiEngineService.IsDiscordRunning()) return;

            var confirm = MessageBox.Show(
                LocalizationService.T("Confirm_RestartDiscordBody"),
                LocalizationService.T("Confirm_RestartDiscordTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                RyanDpiEngineService.RestartDiscordCleanly();
            }
        }

        private void ShowNotice(string message, bool isSuccess, bool showRebootButton = false)
        {
            _lastNoticeIsSuccess = isSuccess;
            ApplyNoticeColors(isSuccess);
            TxtNoticeMessage.Text = message;
            BtnRebootNow.Visibility = showRebootButton ? Visibility.Visible : Visibility.Collapsed;
            PanelNotice.Visibility = Visibility.Visible;
        }

        private void ApplyNoticeColors(bool isSuccess)
        {
            PanelNotice.Background = (Brush)FindResource(isSuccess ? "SuccessBgBrush" : "DangerBgBrush");
            PanelNotice.BorderBrush = (Brush)FindResource(isSuccess ? "SuccessBrush" : "DangerBrush");
            TxtNoticeMessage.Foreground = (Brush)FindResource("TextPrimaryBrush");
        }

        private void BtnDismissNotice_Click(object sender, RoutedEventArgs e)
        {
            PanelNotice.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region Home Page Actions

        private async void BtnRefreshStatus_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            await RefreshStatusAsync();
        }

        private async void BtnPrimaryAction_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            if (_currentStatus == null || !_currentStatus.IsInstalled)
            {
                await RunInstallAsync();
            }
            else if (_currentStatus.IsFullyActive)
            {
                SetBusy(true, showProgressCard: false);
                PanelNotice.Visibility = Visibility.Collapsed;
                try
                {
                    var res = await _engine.StopAsync();
                    await RefreshStatusAsync();
                    await _conflictKiller.AutoRestoreIfConfiguredAsync(_settings, IsAnyRyanPrivacyEngineActive());
                    EnsureKillerGuardSynced();
                    ShowNotice(res.Message, res.Success);
                }
                finally
                {
                    SetBusy(false);
                    await RefreshStatusAsync();
                }
            }
            else
            {
                SetBusy(true, showProgressCard: false);
                PanelNotice.Visibility = Visibility.Collapsed;
                try
                {
                    await StopTunVpnForMutualExclusionAsync();
                    var res = await _engine.StartAsync(_settings);
                    await ShowResultOrOfferRootAclRepairAsync(res);
                }
                finally
                {
                    SetBusy(false);
                    await RefreshStatusAsync();
                }
            }
        }

        private async void BtnReinstall_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            await RunInstallAsync();
        }

        private async Task RunInstallAsync()
        {
            SetBusy(true, showProgressCard: true);
            PanelNotice.Visibility = Visibility.Collapsed;
            ProgressInstall.Value = 5;
            TxtProgressTitle.Text = LocalizationService.T("Progress_InstallingTitle");
            TxtProgressStep.Text = LocalizationService.T("Progress_Starting");
            TxtProgressDetail.Text = LocalizationService.T("Progress_Initializing");

            var progress = new Progress<InstallProgressUpdate>(u =>
            {
                TxtProgressTitle.Text = u.Title;
                TxtProgressStep.Text = LocalizationService.Tf("Progress_StepFmt", u.StepIndex, u.TotalSteps);
                TxtProgressDetail.Text = u.Detail;
                ProgressInstall.Value = u.Percent;
            });

            try
            {
                await StopTunVpnForMutualExclusionAsync();
                var result = await _engine.InstallAndEnableAsync(_settings, progress);
                await ShowResultOrOfferRootAclRepairAsync(result);
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private async void BtnUninstall_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            var confirm = MessageBox.Show(
                LocalizationService.T("Confirm_UninstallBody"),
                LocalizationService.T("Confirm_UninstallTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, showProgressCard: true);
            PanelNotice.Visibility = Visibility.Collapsed;
            TxtProgressTitle.Text = LocalizationService.T("Progress_UninstallingTitle");
            TxtProgressStep.Text = LocalizationService.T("Progress_CleaningUp");
            TxtProgressDetail.Text = LocalizationService.T("Progress_UninstallingDetail");
            ProgressInstall.Value = 50;

            try
            {
                var res = await _engine.UninstallAllAsync(resetDns: true);
                ProgressInstall.Value = 100;
                ShowNotice(res.Message, res.Success);
                NavHome.IsChecked = true;
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private void BtnRebootNow_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                LocalizationService.T("Confirm_RebootBody"),
                LocalizationService.T("Confirm_RebootTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                CommandRunner.Run("shutdown.exe", "/r /t 0", 5000);
            }
        }

        private async void BtnPauseExternalDpi_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            SetBusy(true, showProgressCard: false);
            try
            {
                var (ok, msg) = await ExternalDpiConflictService.PauseExternalDpiTemporarilyAsync();
                ShowNotice(msg, ok);
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private async void BtnResumeExternalDpi_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            SetBusy(true, showProgressCard: false);
            try
            {
                var (ok, msg) = await ExternalDpiConflictService.ResumePausedExternalDpiAsync();
                ShowNotice(msg, ok);
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private async void BtnAutoFindRuStrategy_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            NavHome.IsChecked = true;
            SetBusy(true, showProgressCard: false);
            if (BtnAutoFindRuStrategy != null) BtnAutoFindRuStrategy.Content = "Scanning RU Strategies...";
            TxtSelfTestPlaceholder.Visibility = Visibility.Collapsed;
            _selfTestItems.Clear();

            var progress = new Progress<string>(msg =>
            {
                if (TxtRuScanStatus != null) TxtRuScanStatus.Text = msg;
            });

            try
            {
                LogService.Info("=== Starting 1-Click Auto-Find Working Strategy (RU / TSPU) Scanner ===");
                var report = await RussiaTspuStrategyService.RunAutoStrategyScannerAsync(_settings, progress, _windowCts.Token, _conflictKiller);

                if (report.BlockedByExternalDpi)
                {
                    ShowNotice(report.ExternalDpiWarning + " Pause external DPI first so scanner results are accurate.", isSuccess: false);
                    await RefreshExternalDpiBannerAsync();
                    return;
                }

                var mapped = report.Results.Select(r => new SelfTestCheckResult
                {
                    Name = $"{r.Strategy.Name} ({r.Strategy.IspHint})",
                    Passed = r.FullyPassed,
                    StateOverride = r.FullyPassed
                        ? SelfTestState.Passed
                        : (r.PassedCount >= 2 ? SelfTestState.Warning : SelfTestState.Failed),
                    StatusLabel = r.FullyPassed ? null : $"{r.PassedCount}/4",
                    LatencyMs = r.AverageLatencyMs,
                    Summary = r.SummaryLine
                }).ToList();

                _lastSelfTestRaw = mapped;
                RenderSelfTestResults(mapped);

                if (report.BestWinner != null)
                {
                    LoadSettingsIntoUI();
                    ApplyLanguage();
                    if (TxtRuScanStatus != null)
                        TxtRuScanStatus.Text = $"Winner: {report.BestWinner.Strategy.Name} ({report.BestWinner.SummaryLine})";

                    var status = await _engine.GetStatusAsync();
                    if (status.IsInstalled)
                    {
                        var applyRes = await _engine.ApplySettingsAndRestartAsync(_settings);
                        ShowNotice($"Selected & applied fastest RU strategy: {report.BestWinner.Strategy.Name} ({report.BestWinner.AverageLatencyMs} ms avg). {applyRes.Message}", applyRes.Success);
                    }
                    else
                    {
                        ShowNotice($"Selected fastest RU strategy: {report.BestWinner.Strategy.Name} ({report.BestWinner.AverageLatencyMs} ms avg). Click 'Install & Enable RyanDPI' to activate it!", isSuccess: true);
                    }
                }
                else
                {
                    if (TxtRuScanStatus != null)
                        TxtRuScanStatus.Text = "No strategy passed >=3/4 targets. Try RyanVPN with AmneziaWG or VLESS+Reality.";
                    ShowNotice("No RU DPI strategy passed >=3/4 endpoints on this ISP. Consider using RyanVPN with an AmneziaWG or VLESS+Reality profile.", isSuccess: false);
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"RU strategy scanner error: {ex.Message}");
                ShowNotice($"RU strategy scanner error: {ex.Message}", isSuccess: false);
            }
            finally
            {
                if (BtnAutoFindRuStrategy != null) BtnAutoFindRuStrategy.Content = "Auto-Find Working Strategy (RU / TSPU)";
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private async void BtnRunDiscordDiag_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            SetBusy(true, showProgressCard: false);
            BtnRunDiscordDiag.Content = "Testing Discord...";
            TxtSelfTestPlaceholder.Visibility = Visibility.Collapsed;
            _selfTestItems.Clear();

            try
            {
                LogService.Info("Running Discord & Discord Phoenix Screen Share / UDP MTU Diagnostic...");
                var diag = await DiscordCompatibilityService.RunDiscordScreenShareDiagnosticAsync(_settings, _windowCts.Token, _conflictKiller);
                var mapped = diag.Select(d => new SelfTestCheckResult
                {
                    Name = d.Name,
                    Passed = d.Passed,
                    StateOverride = d.Passed
                        ? SelfTestState.Passed
                        : (d.IsWarning ? SelfTestState.Warning : SelfTestState.Failed),
                    StatusLabel = d.StatusLabel,
                    LatencyMs = d.LatencyMs,
                    Summary = d.Detail
                }).ToList();
                _lastSelfTestRaw = mapped;
                RenderSelfTestResults(mapped);
            }
            catch (Exception ex)
            {
                LogService.Error($"Discord diagnostic error: {ex.Message}");
            }
            finally
            {
                BtnRunDiscordDiag.Content = "Test Discord & Phoenix";
                SetBusy(false);
            }
        }

        private async void ChkHarmonyQuick_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            _settings.VmVpnHarmonyMode = ChkVmHarmonyHome.IsChecked == true;
            ChkVmHarmony.IsChecked = _settings.VmVpnHarmonyMode;
            _settings.Save();
            if (_currentStatus?.IsInstalled == true)
            {
                await _engine.ApplySettingsAndRestartAsync(_settings);
                await RefreshStatusAsync();
            }
        }

        private async void BtnRunSelfTest_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            SetBusy(true, showProgressCard: false);
            BtnRunSelfTest.Content = LocalizationService.T("SelfTest_Testing");
            TxtSelfTestPlaceholder.Visibility = Visibility.Collapsed;
            _selfTestItems.Clear();

            try
            {
                var results = await _engine.RunSelfTestAsync(_settings);
                _lastSelfTestRaw = results;
                RenderSelfTestResults(results);
            }
            catch (Exception ex)
            {
                LogService.Error($"Self-test error: {ex.Message}");
            }
            finally
            {
                BtnRunSelfTest.Content = LocalizationService.T("SelfTest_Run");
                SetBusy(false);
            }
        }

        private void RenderSelfTestResults(List<SelfTestCheckResult> results)
        {
            _selfTestItems.Clear();
            var okBrush = (Brush)FindResource("SuccessBrush");
            var warnBrush = (Brush)FindResource("WarningBrush");
            var failBrush = (Brush)FindResource("DangerBrush");

            foreach (var r in results)
            {
                var state = r.EffectiveState;
                var brush = state switch
                {
                    SelfTestState.Passed => okBrush,
                    SelfTestState.Warning => warnBrush,
                    _ => failBrush
                };
                var label = state switch
                {
                    SelfTestState.Passed => r.LatencyMs <= 0 ? "<1 ms" : $"{r.LatencyMs} ms",
                    SelfTestState.Warning => !string.IsNullOrWhiteSpace(r.StatusLabel) ? r.StatusLabel! : "No Instance",
                    _ => !string.IsNullOrWhiteSpace(r.StatusLabel) ? r.StatusLabel! : LocalizationService.T("SelfTest_Failed")
                };

                _selfTestItems.Add(new SelfTestDisplayItem
                {
                    Name = r.Name,
                    Summary = r.Summary,
                    LatencyText = label,
                    StatusBrush = brush
                });
            }
        }

        #endregion

        #region Settings Page

        private void LoadSettingsIntoUI()
        {
            _isUpdatingLanguage = true;
            try
            {
                SelectComboByTag(CmbRegion, _settings.Region.ToString());
                SelectComboByTag(CmbBrazilTunnel, _settings.BrazilTunnel.ToString());
                TxtCustomSocksEndpoint.Text = _settings.CustomSocksEndpoint;
                TxtCustomSocksUser.Text = _settings.CustomSocksUsername;
                TxtCustomSocksPass.Text = _settings.CustomSocksPassword;
                ChkBrazilIncludeUdp.IsChecked = _settings.BrazilIncludeUdp;
                ChkBrazilIncludeBrowsers.IsChecked = _settings.BrazilIncludeBrowsers;

                SelectComboByTag(CmbProfile, _settings.Profile.ToString());
                SelectComboByTag(CmbRussiaEngine, _settings.RussiaEngine.ToString());
                if (CmbRussiaStrategy != null)
                {
                    CmbRussiaStrategy.Items.Clear();
                    foreach (var p in RussiaTspuStrategyService.GetRussiaStrategyMatrix())
                    {
                        CmbRussiaStrategy.Items.Add(new ComboBoxItem
                        {
                            Content = $"{p.Name} — {p.IspHint}",
                            Tag = p.Id
                        });
                    }
                    SelectComboByTag(CmbRussiaStrategy, _settings.ActiveRussiaStrategyId);
                }
                SelectComboByTag(CmbDnsMode, _settings.DnsMode.ToString());
                if (ChkPreserveSecureDns != null) ChkPreserveSecureDns.IsChecked = _settings.PreserveExistingSecureDns;
                TxtCustomArgs.Text = _settings.CustomStrategyArgs;
                ChkBypassLan.IsChecked = _settings.BypassLan;
                ChkTunnelUdp.IsChecked = _settings.TunnelUdp;
                ChkVmHarmony.IsChecked = _settings.VmVpnHarmonyMode;
                ChkVmHarmonyHome.IsChecked = _settings.VmVpnHarmonyMode;
                ChkAutoUpdate.IsChecked = _settings.AutoUpdateOnStartup;

                // Killer Mode UI sync
                if (ChkKillerModeSettings != null) ChkKillerModeSettings.IsChecked = _settings.KillerModeEnabled;
                if (ChkKillerModeHome != null) ChkKillerModeHome.IsChecked = _settings.KillerModeEnabled;
                if (CmbKillerBehavior != null) SelectComboByTag(CmbKillerBehavior, _settings.KillerModeBehavior.ToString());
                if (ChkKillerDpi != null) ChkKillerDpi.IsChecked = _settings.KillerModeKillDpi;
                if (ChkKillerVpn != null) ChkKillerVpn.IsChecked = _settings.KillerModeKillVpnProxy;
                if (ChkKillerMesh != null) ChkKillerMesh.IsChecked = _settings.KillerModeIncludeMeshVpns;
                if (ChkKillerWinInet != null) ChkKillerWinInet.IsChecked = _settings.KillerModeCleanStaleSystemProxy;
                _killerWhitelist.Clear();
                foreach (var w in _settings.KillerModeWhitelist) _killerWhitelist.Add(w);
                UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));

                _excludedApps.Clear();
                foreach (var app in _settings.ExcludedApps)
                {
                    _excludedApps.Add(app);
                }
                UpdateExcludesPlaceholder();
                UpdateRegionSectionVisibility();
                UpdateProfileDescription();
                UpdateDnsDescription();
            }
            finally
            {
                _isUpdatingLanguage = false;
            }
        }

        private void CmbRegion_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            var tag = (CmbRegion.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (Enum.TryParse<RegionPreset>(tag, out var region))
            {
                // Auto-select sensible defaults when user switches region in Settings
                _isUpdatingLanguage = true;
                try
                {
                    if (region == RegionPreset.Turkey)
                    {
                        SelectComboByTag(CmbProfile, nameof(BypassProfile.TurkeyBtk));
                        SelectComboByTag(CmbDnsMode, nameof(DnsProtectionMode.EncryptedDnsProxy));
                        ChkTunnelUdp.IsChecked = false;
                    }
                    else if (region == RegionPreset.Russia)
                    {
                        SelectComboByTag(CmbProfile, nameof(BypassProfile.RussiaTspu));
                        SelectComboByTag(CmbDnsMode, nameof(DnsProtectionMode.EncryptedDnsProxy));
                        ChkTunnelUdp.IsChecked = true;
                    }
                    else if (region == RegionPreset.Brazil)
                    {
                        SelectComboByTag(CmbDnsMode, nameof(DnsProtectionMode.KeepSystemDns));
                    }
                    else
                    {
                        SelectComboByTag(CmbProfile, nameof(BypassProfile.AutoUniversal));
                        SelectComboByTag(CmbDnsMode, nameof(DnsProtectionMode.EncryptedDnsProxy));
                        ChkTunnelUdp.IsChecked = false;
                    }
                }
                finally
                {
                    _isUpdatingLanguage = false;
                }
            }
            UpdateRegionSectionVisibility();
            UpdateProfileDescription();
            UpdateDnsDescription();
        }

        private void CmbBrazilTunnel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            UpdateRegionSectionVisibility();
        }

        private void UpdateRegionSectionVisibility()
        {
            if (CardBrazilSplitTunnel == null || CardDpiProfile == null || TxtRegionDescription == null) return;
            var regionTag = (CmbRegion.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            bool isBrazil = regionTag == nameof(RegionPreset.Brazil);
            bool isRussia = regionTag == nameof(RegionPreset.Russia);

            CardBrazilSplitTunnel.Visibility = isBrazil ? Visibility.Visible : Visibility.Collapsed;
            CardDpiProfile.Visibility = isBrazil ? Visibility.Collapsed : Visibility.Visible;
            if (PanelRussiaEngine != null)
            {
                PanelRussiaEngine.Visibility = isRussia ? Visibility.Visible : Visibility.Collapsed;
            }

            var brTunnelTag = (CmbBrazilTunnel.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            PanelCustomSocks.Visibility = (isBrazil && brTunnelTag == nameof(BrazilTunnelMode.CustomSocks5))
                ? Visibility.Visible
                : Visibility.Collapsed;

            TxtRegionDescription.Text = regionTag switch
            {
                nameof(RegionPreset.Turkey) => LocalizationService.T("Region_TurkeyDesc"),
                nameof(RegionPreset.Russia) => LocalizationService.T("Region_RussiaDesc"),
                nameof(RegionPreset.Brazil) => LocalizationService.T("Region_BrazilDesc"),
                _ => LocalizationService.T("Region_GlobalDesc")
            };
        }

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private void CmbProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            UpdateProfileDescription();
        }

        private void UpdateProfileDescription()
        {
            if (TxtProfileDescription == null || PanelCustomArgs == null) return;
            var tag = (CmbProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString();

            PanelCustomArgs.Visibility = tag == nameof(BypassProfile.Custom) ? Visibility.Visible : Visibility.Collapsed;
            TxtProfileDescription.Text = tag switch
            {
                nameof(BypassProfile.TurkeyBtk) => LocalizationService.T("Profile_Desc_Turkey"),
                nameof(BypassProfile.RussiaTspu) => LocalizationService.T("Profile_Desc_Russia"),
                nameof(BypassProfile.ClassicByeDpi) => LocalizationService.T("Profile_Desc_Classic"),
                nameof(BypassProfile.StrictIsp) => LocalizationService.T("Profile_Desc_Strict"),
                nameof(BypassProfile.Custom) => LocalizationService.T("Profile_Desc_Custom"),
                _ => LocalizationService.T("Profile_Desc_Auto")
            };
        }

        private void CmbDnsMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            UpdateDnsDescription();
        }

        private void UpdateDnsDescription()
        {
            if (TxtDnsDescription == null) return;
            var tag = (CmbDnsMode.SelectedItem as ComboBoxItem)?.Tag?.ToString();

            TxtDnsDescription.Text = tag switch
            {
                nameof(DnsProtectionMode.WindowsNativeDoH) => LocalizationService.T("Dns_Desc_NativeDoH"),
                nameof(DnsProtectionMode.KeepSystemDns) => LocalizationService.T("Dns_Desc_KeepSystem"),
                _ => LocalizationService.T("Dns_Desc_Encrypted")
            };
        }

        private void TxtExcludeInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                BtnAddExclude_Click(sender, e);
                e.Handled = true;
            }
        }

        private void BtnAddExclude_Click(object sender, RoutedEventArgs e)
        {
            var entry = TxtExcludeInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(entry)) return;

            if (!_excludedApps.Any(x => x.Equals(entry, StringComparison.OrdinalIgnoreCase)))
            {
                _excludedApps.Add(entry);
            }
            TxtExcludeInput.Clear();
            UpdateExcludesPlaceholder();
        }

        private void BtnBrowseExclude_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = LocalizationService.T("BrowseExclude_Title"),
                Filter = LocalizationService.T("BrowseExclude_Filter")
            };

            if (dlg.ShowDialog() == true)
            {
                var fileName = Path.GetFileName(dlg.FileName);
                if (!string.IsNullOrWhiteSpace(fileName) &&
                    !_excludedApps.Any(x => x.Equals(fileName, StringComparison.OrdinalIgnoreCase)))
                {
                    _excludedApps.Add(fileName);
                    UpdateExcludesPlaceholder();
                }
            }
        }

        private void BtnRemoveExclude_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string item)
            {
                _excludedApps.Remove(item);
                UpdateExcludesPlaceholder();
            }
        }

        private void UpdateExcludesPlaceholder()
        {
            if (TxtNoExcludes != null)
            {
                TxtNoExcludes.Visibility = _excludedApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async void BtnSaveApplySettings_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            var regionTag = (CmbRegion.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? nameof(RegionPreset.GlobalUniversal);
            var brTunnelTag = (CmbBrazilTunnel.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? nameof(BrazilTunnelMode.BuiltInWarpMasque);
            var profileTag = (CmbProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? nameof(BypassProfile.AutoUniversal);
            var dnsTag = (CmbDnsMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? nameof(DnsProtectionMode.EncryptedDnsProxy);

            var parsedRegion = Enum.TryParse<RegionPreset>(regionTag, out var r) ? r : RegionPreset.GlobalUniversal;
            var parsedBrTunnel = Enum.TryParse<BrazilTunnelMode>(brTunnelTag, out var bt) ? bt : BrazilTunnelMode.BuiltInWarpMasque;
            var customEndpoint = TxtCustomSocksEndpoint.Text.Trim();

            if (parsedRegion == RegionPreset.Brazil &&
                parsedBrTunnel == BrazilTunnelMode.CustomSocks5 &&
                !RyanDpiEngineService.TryParseEndpoint(customEndpoint, out _, out _))
            {
                ShowNotice(LocalizationService.T("Msg_CustomSocksInvalid"), isSuccess: false);
                return;
            }

            _settings.Region = parsedRegion;
            _settings.RegionConfigured = true;
            _settings.BrazilTunnel = parsedBrTunnel;
            _settings.CustomSocksEndpoint = customEndpoint;
            _settings.CustomSocksUsername = TxtCustomSocksUser.Text.Trim();
            _settings.CustomSocksPassword = TxtCustomSocksPass.Text;
            _settings.BrazilIncludeUdp = ChkBrazilIncludeUdp.IsChecked == true;
            _settings.BrazilIncludeBrowsers = ChkBrazilIncludeBrowsers.IsChecked == true;

            _settings.Profile = Enum.TryParse<BypassProfile>(profileTag, out var parsedProfile)
                ? parsedProfile
                : BypassProfile.AutoUniversal;
            if (CmbRussiaEngine?.SelectedItem is ComboBoxItem ruEngItem &&
                Enum.TryParse<RussiaDpiEngine>(ruEngItem.Tag?.ToString(), out var parsedRuEng))
            {
                _settings.RussiaEngine = parsedRuEng;
            }
            if (CmbRussiaStrategy?.SelectedItem is ComboBoxItem ruStratItem && ruStratItem.Tag is string ruStratId)
            {
                _settings.ActiveRussiaStrategyId = ruStratId;
            }
            _settings.DnsMode = Enum.TryParse<DnsProtectionMode>(dnsTag, out var parsedDns)
                ? parsedDns
                : DnsProtectionMode.EncryptedDnsProxy;
            if (ChkPreserveSecureDns != null)
            {
                _settings.PreserveExistingSecureDns = ChkPreserveSecureDns.IsChecked == true;
            }
            _settings.CustomStrategyArgs = TxtCustomArgs.Text.Trim();
            _settings.BypassLan = ChkBypassLan.IsChecked == true;
            _settings.TunnelUdp = ChkTunnelUdp.IsChecked == true;
            _settings.VmVpnHarmonyMode = ChkVmHarmony.IsChecked == true;
            ChkVmHarmonyHome.IsChecked = _settings.VmVpnHarmonyMode;
            _settings.AutoUpdateOnStartup = ChkAutoUpdate.IsChecked == true;
            _settings.ExcludedApps = _excludedApps.ToList();

            // Persist Killer Mode settings
            if (ChkKillerModeSettings != null) _settings.KillerModeEnabled = ChkKillerModeSettings.IsChecked == true;
            if (CmbKillerBehavior?.SelectedItem is ComboBoxItem kbItem &&
                Enum.TryParse<KillerModeBehavior>(kbItem.Tag?.ToString(), out var parsedKb))
            {
                _settings.KillerModeBehavior = parsedKb;
            }
            if (ChkKillerDpi != null) _settings.KillerModeKillDpi = ChkKillerDpi.IsChecked == true;
            if (ChkKillerVpn != null) _settings.KillerModeKillVpnProxy = ChkKillerVpn.IsChecked == true;
            if (ChkKillerMesh != null) _settings.KillerModeIncludeMeshVpns = ChkKillerMesh.IsChecked == true;
            if (ChkKillerWinInet != null) _settings.KillerModeCleanStaleSystemProxy = ChkKillerWinInet.IsChecked == true;
            _settings.KillerModeWhitelist = _killerWhitelist.ToList();
            EnsureKillerGuardSynced();
            UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));

            BtnRegionPicker.Content = GetRegionShortTag(_settings.Region);

            SetBusy(true, showProgressCard: false);
            BtnSaveApplySettings.Content = LocalizationService.T("Btn_Applying");
            try
            {
                var res = await _engine.ApplySettingsAndRestartAsync(_settings);
                await ShowResultOrOfferRootAclRepairAsync(res);
                NavHome.IsChecked = true;
            }
            finally
            {
                BtnSaveApplySettings.Content = LocalizationService.T("Btn_SaveApply");
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        #endregion

        #region Tools & Logs Page

        private async void BtnRestoreOriginalDns_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            SetBusy(true, showProgressCard: false);
            try
            {
                var (ok, verifiedReport) = await _engine.Dns.RestoreOriginalDnsSnapshotAsync(removeDnsCryptService: false);
                ShowNotice(verifiedReport, ok);
                NavHome.IsChecked = true;
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        // ==================== KILLER MODE UI & GUARD HANDLERS ====================

        private KillerSelfContext BuildKillerSelfContext() =>
            ConflictKillerService.BuildLiveSelfContext(
                extraProtectedPids: _vpnController.GetTrackedChildPids(),
                extraProtectedPorts: _vpnController.GetProtectedProxyPorts());

        private bool IsAnyRyanPrivacyEngineActive() =>
            (_currentStatus?.IsFullyActive == true) ||
            (_currentStatus?.IsPartiallyRunning == true) ||
            _vpnController.IsTunRunning ||
            _vpnController.IsSmartBridgeRunning;

        private void EnsureKillerGuardSynced()
        {
            if (_settings.KillerModeEnabled)
            {
                _conflictKiller.StartActiveGuard(
                    settingsProvider: () => _settings,
                    selfContextProvider: BuildKillerSelfContext,
                    isRyanPrivacyActiveProvider: IsAnyRyanPrivacyEngineActive);
            }
            else
            {
                _conflictKiller.StopActiveGuard();
            }
            UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));
        }

        private void OnKillerGuardStatusChanged(KillerGuardStatusSnapshot snap)
        {
            Dispatcher.BeginInvoke(() => UpdateKillerModeUi(snap));
        }

        private void UpdateKillerModeUi(KillerGuardStatusSnapshot snap)
        {
            var prev = _isUpdatingLanguage;
            _isUpdatingLanguage = true;
            try
            {
                if (ChkKillerModeHome != null) ChkKillerModeHome.IsChecked = snap.IsEnabled;
                if (ChkKillerModeSettings != null) ChkKillerModeSettings.IsChecked = snap.IsEnabled;
                if (BtnKillerBadgeHome != null) BtnKillerBadgeHome.Content = snap.BadgeText;
                if (BtnKillerRestoreHome != null)
                    BtnKillerRestoreHome.Visibility = snap.HasSnapshotToRestore ? Visibility.Visible : Visibility.Collapsed;
                PageVpn?.UpdateKillerModeBadge(snap);
            }
            finally
            {
                _isUpdatingLanguage = prev;
            }
        }

        private async Task SetKillerModeEnabledAsync(bool enabled)
        {
            _settings.KillerModeEnabled = enabled;
            _settings.Save();
            EnsureKillerGuardSynced();

            if (enabled && IsAnyRyanPrivacyEngineActive())
            {
                var sweep = await _conflictKiller.SweepConflictsAsync(_settings, BuildKillerSelfContext());
                if (sweep.NeutralizedCount > 0)
                {
                    ShowNotice(sweep.Summary, isSuccess: true);
                }
                await RefreshExternalDpiBannerAsync();
            }
            else if (!enabled)
            {
                await RefreshExternalDpiBannerAsync();
            }
            UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));
        }

        private async void ChkKillerModeQuick_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            await SetKillerModeEnabledAsync(ChkKillerModeHome.IsChecked == true);
        }

        private async void ChkKillerModeSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingLanguage) return;
            await SetKillerModeEnabledAsync(ChkKillerModeSettings.IsChecked == true);
        }

        private void TxtKillerWhitelistInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                BtnAddKillerWhitelist_Click(sender, e);
                e.Handled = true;
            }
        }

        private void BtnAddKillerWhitelist_Click(object sender, RoutedEventArgs e)
        {
            var entry = TxtKillerWhitelistInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(entry)) return;
            if (!_killerWhitelist.Any(x => x.Equals(entry, StringComparison.OrdinalIgnoreCase)))
            {
                _killerWhitelist.Add(entry);
                _settings.KillerModeWhitelist = _killerWhitelist.ToList();
                _settings.Save();
            }
            TxtKillerWhitelistInput.Clear();
        }

        private void BtnRemoveKillerWhitelist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string item)
            {
                _killerWhitelist.Remove(item);
                _settings.KillerModeWhitelist = _killerWhitelist.ToList();
                _settings.Save();
            }
        }

        private async void BtnKillerScanNow_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            // Sync category checkboxes before running immediate sweep
            if (CmbKillerBehavior?.SelectedItem is ComboBoxItem kbItem &&
                Enum.TryParse<KillerModeBehavior>(kbItem.Tag?.ToString(), out var parsedKb))
                _settings.KillerModeBehavior = parsedKb;
            if (ChkKillerDpi != null) _settings.KillerModeKillDpi = ChkKillerDpi.IsChecked == true;
            if (ChkKillerVpn != null) _settings.KillerModeKillVpnProxy = ChkKillerVpn.IsChecked == true;
            if (ChkKillerMesh != null) _settings.KillerModeIncludeMeshVpns = ChkKillerMesh.IsChecked == true;
            if (ChkKillerWinInet != null) _settings.KillerModeCleanStaleSystemProxy = ChkKillerWinInet.IsChecked == true;
            _settings.KillerModeWhitelist = _killerWhitelist.ToList();
            _settings.Save();

            SetBusy(true, showProgressCard: false);
            try
            {
                var sweep = await _conflictKiller.SweepConflictsAsync(
                    _settings,
                    BuildKillerSelfContext(),
                    forceEvenIfMasterDisabled: true);
                ShowNotice(sweep.Summary, isSuccess: true);
                NavHome.IsChecked = true;
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
                UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));
            }
        }

        private async void BtnKillerRestore_Click(object sender, RoutedEventArgs e)
        {
            await RestoreKillerToolsAsync();
        }

        private async Task RestoreKillerToolsAsync()
        {
            if (_isBusy) return;
            SetBusy(true, showProgressCard: false);
            try
            {
                var (ok, msg) = await _conflictKiller.RestoreSnapshotAsync(_settings);
                ShowNotice(msg, ok);
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
                UpdateKillerModeUi(_conflictKiller.GetStatusSnapshot(_settings));
            }
        }

        private void BtnKillerBreakdown_Click(object sender, RoutedEventArgs e) => ShowKillerBreakdownDialog();

        private void ShowKillerBreakdownDialog()
        {
            var snap = _conflictKiller.GetStatusSnapshot(_settings);
            var saved = _conflictKiller.LoadSavedSnapshot();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Status: {snap.BadgeText}");
            sb.AppendLine($"Behavior: {(_settings.KillerModeBehavior == KillerModeBehavior.PauseAndAutoRestore ? "Pause & Auto-Restore" : "Hard Kill (Keep Dead)")}");
            sb.AppendLine($"Categories: DPI={_settings.KillerModeKillDpi}, VPN/Proxy={_settings.KillerModeKillVpnProxy}, MeshVPN={_settings.KillerModeIncludeMeshVpns}, WinINET={_settings.KillerModeCleanStaleSystemProxy}");
            sb.AppendLine();

            if (snap.NeutralizedItems.Count > 0)
            {
                sb.AppendLine("Neutralized in this session:");
                foreach (var item in snap.NeutralizedItems)
                {
                    sb.AppendLine($"• [{item.Kind}] {item.Name} ({item.Category}) — {item.Detail}");
                }
            }
            else
            {
                sb.AppendLine("Neutralized in this session: None (0 active conflicts).");
            }

            if (saved != null && saved.HasAnyRestorableItem)
            {
                sb.AppendLine();
                sb.AppendLine($"Saved Restore Snapshot ({saved.CapturedAtUtc.ToLocalTime():HH:mm:ss}):");
                sb.AppendLine($"• Tasks: {saved.Tasks.Count} | Services: {saved.Services.Count} | Processes: {saved.Processes.Count} | WinINET Proxy Cleared: {saved.WinInetProxy?.Cleared == true}");
            }

            MessageBox.Show(sb.ToString().Trim(), "Killer Mode — Conflict Breakdown", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void BtnResetDns_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            var confirm = MessageBox.Show(
                LocalizationService.T("Confirm_ResetDnsBody"),
                LocalizationService.T("Confirm_ResetDnsTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, showProgressCard: false);
            try
            {
                var ok = await _engine.Dns.ResetDnsToAutomaticAsync(removeDnsCryptService: true);
                ShowNotice(
                    ok ? LocalizationService.T("Msg_DnsResetOk") : LocalizationService.T("Msg_DnsResetWarn"),
                    ok);
                NavHome.IsChecked = true;
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private async void BtnCleanLegacy_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            var confirm = MessageBox.Show(
                LocalizationService.T("Confirm_CleanLegacyBody"),
                LocalizationService.T("Confirm_CleanLegacyTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, showProgressCard: false);
            try
            {
                var res = await _engine.CleanupLegacyServicesAsync(includeCurrentRyanDpi: false, includeExternalThirdParty: true);
                ShowNotice(res.Message, res.Success);
                NavHome.IsChecked = true;
            }
            finally
            {
                SetBusy(false);
                await RefreshStatusAsync();
            }
        }

        private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(LogService.LogsDirectory);
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogService.Error($"Could not open logs folder: {ex.Message}");
            }
        }

        private void BtnCopyLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(TxtLogs.Text);
                LogService.Info("Logs copied to clipboard.");
            }
            catch
            {
                // Ignore clipboard lock
            }
        }

        private void BtnClearLogs_Click(object sender, RoutedEventArgs e)
        {
            LogService.ClearBuffer();
            TxtLogs.Clear();
        }

        private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            await CheckAndApplyUpdateAsync(isManualCheck: true);
        }

        #endregion

        #region Auto-Updater

        private async Task HandlePostUpdateStartupAsync(string updatedVersion)
        {
            var versionLabel = updatedVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? updatedVersion
                : $"v{updatedVersion}";

            LogService.Info($"RyanDPI launched after automatic update to {versionLabel}.");

            if (_currentStatus != null && (_currentStatus.IsInstalled ||
                _currentStatus.DetectedLegacyServices.Contains("RyanDPI", StringComparer.OrdinalIgnoreCase)))
            {
                SetBusy(true, showProgressCard: true);
                TxtProgressTitle.Text = LocalizationService.Tf("Update_FinishingTitle", versionLabel);
                TxtProgressStep.Text = LocalizationService.T("Update_SyncingStep");
                TxtProgressDetail.Text = LocalizationService.T("Update_SyncingDetail");
                ProgressInstall.Value = 65;

                try
                {
                    var refreshRes = await _engine.RefreshEngineAfterUpdateAsync(_settings);
                    ProgressInstall.Value = 100;
                    if (!refreshRes.Success && !string.IsNullOrWhiteSpace(refreshRes.RootAclPolicyFailureReason))
                    {
                        await ShowResultOrOfferRootAclRepairAsync(refreshRes);
                    }
                    else
                    {
                        ShowNotice(
                            refreshRes.Success
                                ? LocalizationService.Tf("Update_UpdatedRefreshed", versionLabel)
                                : LocalizationService.Tf("Update_UpdatedWarn", versionLabel, refreshRes.Message),
                            refreshRes.Success,
                            refreshRes.RequiresReboot);
                    }
                }
                finally
                {
                    SetBusy(false);
                    await RefreshStatusAsync();
                }
            }
            else
            {
                ShowNotice(LocalizationService.Tf("Update_UpdatedSimple", versionLabel), isSuccess: true);
            }
        }

        private async Task CheckAndApplyUpdateAsync(bool isManualCheck)
        {
            var ct = _windowCts.Token;
            if (ct.IsCancellationRequested) return;

            if (isManualCheck)
            {
                SetBusy(true, showProgressCard: false);
                BtnCheckUpdates.Content = LocalizationService.T("Btn_Checking");
            }

            UpdateCheckResult check;
            try
            {
                LogService.Info("Checking GitHub Releases for RyanPrivacy updates...");
                check = await _updater.CheckForUpdateAsync(
                    dismissedVersion: isManualCheck ? null : _settings.DismissedUpdateVersion,
                    ct: ct);
            }
            catch
            {
                if (isManualCheck)
                {
                    BtnCheckUpdates.Content = LocalizationService.T("Btn_CheckUpdates");
                    SetBusy(false);
                }
                return;
            }

            if (ct.IsCancellationRequested) return;

            if (!check.Success)
            {
                LogService.Warn($"Update check skipped: {check.ErrorMessage}");
                if (isManualCheck)
                {
                    BtnCheckUpdates.Content = LocalizationService.T("Btn_CheckUpdates");
                    SetBusy(false);
                    ShowNotice(LocalizationService.Tf("Update_CheckFailed", check.ErrorMessage ?? ""), isSuccess: false);
                    NavHome.IsChecked = true;
                }
                return;
            }

            if (!check.UpdateAvailable)
            {
                LogService.Info($"RyanDPI v{check.CurrentVersion} is up to date.");
                if (isManualCheck)
                {
                    BtnCheckUpdates.Content = LocalizationService.T("Btn_CheckUpdates");
                    SetBusy(false);
                    ShowNotice(LocalizationService.Tf("Update_UpToDate", check.CurrentVersion), isSuccess: true);
                    NavHome.IsChecked = true;
                }
                return;
            }

            // If user already started an install/uninstall during silent startup check, don't interrupt it
            if (!isManualCheck && _isBusy)
            {
                LogService.Info($"Update v{check.LatestVersion} available, deferring while another task is running.");
                return;
            }

            LogService.Info($"New RyanDPI update detected: v{check.CurrentVersion} -> v{check.LatestVersion} ({check.AssetName}, mode={check.InstallMode}).");

            NavHome.IsChecked = true;
            PanelNotice.Visibility = Visibility.Collapsed;
            SetBusy(true, showProgressCard: true);
            BtnCheckUpdates.Content = LocalizationService.T("Btn_Updating");
            TxtProgressTitle.Text = LocalizationService.Tf("Update_UpdatingTitle", check.LatestVersion!);
            TxtProgressStep.Text = LocalizationService.T("Update_StartingStep");
            TxtProgressDetail.Text = LocalizationService.Tf("Update_StartingDetail", check.LatestVersion!);
            ProgressInstall.Value = 5;

            var progress = new Progress<UpdateProgress>(u =>
            {
                TxtProgressTitle.Text = u.Title;
                TxtProgressStep.Text = u.StepLabel;
                TxtProgressDetail.Text = u.Detail;
                ProgressInstall.Value = u.Percent;
            });

            try
            {
                var (ok, filePath, err) = await _updater.DownloadAndVerifyUpdateAsync(check, progress, ct);
                if (!ok || string.IsNullOrWhiteSpace(filePath))
                {
                    LogService.Error($"Auto-update download failed: {err}");
                    ShowNotice(LocalizationService.Tf("Update_Failed", check.LatestVersion!, err ?? ""), isSuccess: false);
                    return;
                }

                var launched = _updater.LaunchUpdaterAndPrepareExit(check, filePath);
                if (!launched)
                {
                    ShowNotice(LocalizationService.Tf("Update_LaunchFailed", check.LatestVersion!), isSuccess: false);
                    return;
                }

                // Exit immediately so the detached updater applies the update and relaunches the new version
                Application.Current.Shutdown();
            }
            catch (OperationCanceledException)
            {
                // Window closed during download
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                {
                    BtnCheckUpdates.Content = LocalizationService.T("Btn_CheckUpdates");
                    SetBusy(false);
                }
            }
        }

        #endregion

        private sealed class SelfTestDisplayItem
        {
            public string Name { get; init; } = string.Empty;
            public string Summary { get; init; } = string.Empty;
            public string LatencyText { get; init; } = string.Empty;
            public Brush StatusBrush { get; init; } = Brushes.Gray;
        }
    }
}
