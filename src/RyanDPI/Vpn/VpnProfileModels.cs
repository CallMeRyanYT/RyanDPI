using System.Text.Json.Serialization;

namespace RyanDPI.Vpn
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VpnProtocolType
    {
        WireGuard,
        AmneziaWG,
        VlessReality,
        Hysteria2
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VpnTunnelMode
    {
        FullTunnel,
        SplitTunnel
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FailoverStrategy
    {
        SingleSessionStandby, // Safe default for 1-device free accounts (Proton Free): only active node handshakes
        SeamlessUrlTest       // Multi-device / multi-provider accounts: sing-box urltest with interrupt_exist_connections=false
    }

    public enum ServerLoadGrade
    {
        Unknown,
        LowLoadFast,      // Green: < 90ms ping, low jitter
        ModerateLoad,     // Yellow: 90-200ms ping or moderate jitter
        HighLoadOrOffline // Red: > 200ms, packet loss, or unreachable
    }

    public sealed class VpnProfileRecord
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("protocol")]
        public VpnProtocolType Protocol { get; set; } = VpnProtocolType.WireGuard;

        [JsonIgnore]
        public string ProtocolBadge => Protocol switch
        {
            VpnProtocolType.AmneziaWG => "AWG",
            VpnProtocolType.VlessReality => "VLESS+Reality",
            VpnProtocolType.Hysteria2 => "Hysteria2",
            _ => "WG"
        };

        [JsonPropertyName("countryCode")]
        public string CountryCode { get; set; } = "XX";

        [JsonPropertyName("countryName")]
        public string CountryName { get; set; } = "Unknown";

        [JsonPropertyName("serverLabel")]
        public string ServerLabel { get; set; } = string.Empty;

        [JsonPropertyName("isFavorite")]
        public bool IsFavorite { get; set; }

        [JsonPropertyName("isBackupOnly")]
        public bool IsBackupOnly { get; set; }

        [JsonPropertyName("failoverStrategy")]
        public FailoverStrategy FailoverStrategy { get; set; } = FailoverStrategy.SingleSessionStandby;

        [JsonPropertyName("backupProfileIds")]
        public List<string> BackupProfileIds { get; set; } = new();

        [JsonPropertyName("urlTestIntervalSeconds")]
        public int UrlTestIntervalSeconds { get; set; } = 60;

        [JsonPropertyName("urlTestToleranceMs")]
        public int UrlTestToleranceMs { get; set; } = 60;

        [JsonPropertyName("standbyLatencyThresholdMs")]
        public int StandbyLatencyThresholdMs { get; set; } = 1500;

        [JsonPropertyName("standbyFailedProbesThreshold")]
        public int StandbyFailedProbesThreshold { get; set; } = 3;

        [JsonPropertyName("failbackCooldownMinutes")]
        public int FailbackCooldownMinutes { get; set; } = 12;

        [JsonPropertyName("failbackHysteresisMs")]
        public int FailbackHysteresisMs { get; set; } = 40;

        [JsonIgnore]
        public string FlagEmoji => GeoIpCountryDetector.GetFlagEmoji(CountryCode);

        [JsonIgnore]
        public string GroupHeader => $"{FlagEmoji} {CountryName} ({CountryCode})";
    }

    public sealed class VpnSettingsModel
    {
        [JsonPropertyName("selectedProfileId")]
        public string SelectedProfileId { get; set; } = string.Empty;

        [JsonPropertyName("mode")]
        public VpnTunnelMode Mode { get; set; } = VpnTunnelMode.FullTunnel;

        [JsonPropertyName("killSwitchEnabled")]
        public bool KillSwitchEnabled { get; set; } = false;

        [JsonPropertyName("ipv6LeakProtection")]
        public bool Ipv6LeakProtection { get; set; } = true;

        [JsonPropertyName("allowLanClients")]
        public bool AllowLanClients { get; set; } = false;

        [JsonPropertyName("lanProxyPort")]
        public int LanProxyPort { get; set; } = 25344;

        [JsonPropertyName("lanAllowedClientIp")]
        public string LanAllowedClientIp { get; set; } = string.Empty;

        [JsonPropertyName("smartBridgeEnabled")]
        public bool SmartBridgeEnabled { get; set; } = false;

        [JsonPropertyName("smartBridgePort")]
        public int SmartBridgePort { get; set; } = 25344;

        [JsonPropertyName("smartBridgeVmProxyEndpoint")]
        public string SmartBridgeVmProxyEndpoint { get; set; } = string.Empty;

        [JsonPropertyName("smartBridgeFallbackProfileId")]
        public string SmartBridgeFallbackProfileId { get; set; } = string.Empty;

        [JsonPropertyName("mtu")]
        public int Mtu { get; set; } = 1280;

        [JsonPropertyName("amneziaObfuscationEnabled")]
        public bool AmneziaObfuscationEnabled { get; set; } = false;

        [JsonPropertyName("alwaysOn24x7")]
        public bool AlwaysOn24x7 { get; set; } = true;

        [JsonPropertyName("vpnEnabled")]
        public bool VpnEnabled { get; set; } = false;

        [JsonPropertyName("splitTunnelApps")]
        public List<string> SplitTunnelApps { get; set; } = new();

        [JsonPropertyName("profiles")]
        public List<VpnProfileRecord> Profiles { get; set; } = new();
    }

    public sealed class VpnServiceStateDto
    {
        [JsonPropertyName("running")] public bool Running { get; set; }
        [JsonPropertyName("servicePid")] public int ServicePid { get; set; }
        [JsonPropertyName("singBoxPid")] public int SingBoxPid { get; set; }
        [JsonPropertyName("apiPort")] public int ApiPort { get; set; } = 19090;
        [JsonPropertyName("apiSecret")] public string ApiSecret { get; set; } = string.Empty;
        [JsonPropertyName("profileId")] public string ProfileId { get; set; } = string.Empty;
        [JsonPropertyName("activeNodeRole")] public string ActiveNodeRole { get; set; } = "Primary";
        [JsonPropertyName("activeNodeName")] public string ActiveNodeName { get; set; } = string.Empty;
        [JsonPropertyName("activeEndpoint")] public string ActiveEndpoint { get; set; } = string.Empty;
        [JsonPropertyName("lanShareAddress")] public string LanShareAddress { get; set; } = string.Empty;
        [JsonPropertyName("mode")] public VpnTunnelMode Mode { get; set; } = VpnTunnelMode.FullTunnel;
        [JsonPropertyName("connectedSinceUtc")] public DateTime? ConnectedSinceUtc { get; set; }
        [JsonPropertyName("lastSwitchReason")] public string LastSwitchReason { get; set; } = string.Empty;
        [JsonPropertyName("lastSwitchAtUtc")] public DateTime? LastSwitchAtUtc { get; set; }
        [JsonPropertyName("recovering")] public bool Recovering { get; set; }
        [JsonPropertyName("recoveryStatus")] public string RecoveryStatus { get; set; } = string.Empty;
        [JsonPropertyName("diagnosticWarning")] public string DiagnosticWarning { get; set; } = string.Empty;
        [JsonPropertyName("updatedAtUtc")] public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class ServerHealthResult
    {
        public string ProfileId { get; init; } = string.Empty;
        public string Endpoint { get; init; } = string.Empty;
        public bool Reachable { get; init; }
        public int PingMs { get; init; }
        public int JitterMs { get; init; }
        public int PacketLossPct { get; init; }
        public ServerLoadGrade Grade { get; init; } = ServerLoadGrade.Unknown;
        public bool HandshakeTested { get; init; }
        public bool HandshakeSucceeded { get; init; }
        public bool SuspectedTspuWireGuardBlock { get; init; }
        public string DiagnosticWarning { get; init; } = string.Empty;
        public string Summary { get; init; } = "Not tested";
    }

    public sealed class LeakCheckReport
    {
        public GeoIpInfo? DirectInfo { get; init; }
        public GeoIpInfo? TunnelInfo { get; init; }
        public bool Ipv6ExposedDirect { get; init; }
        public bool LeakDetected { get; init; }
        public string WarningMessage { get; init; } = string.Empty;
    }

    public sealed class VpnTelemetrySnapshot
    {
        public bool TunRunning { get; init; }
        public bool SmartBridgeRunning { get; init; }
        public VpnTunnelMode TunMode { get; init; }
        public string ActiveNodeRole { get; init; } = "Disconnected"; // "Primary", "Backup #1", "VM Proxy", "Fail-Closed"
        public string ActiveNodeName { get; init; } = string.Empty;
        public string ActiveEndpoint { get; init; } = string.Empty;
        public string BridgeRouteLabel { get; init; } = "Stopped";
        public bool VmProxyOnline { get; init; }
        public long DownloadBytesPerSec { get; init; }
        public long UploadBytesPerSec { get; init; }
        public long TotalRxBytes { get; init; }
        public long TotalTxBytes { get; init; }
        public int ActiveConnections { get; init; }
        public DateTime? ConnectedSinceUtc { get; init; }
        public string LastSwitchReason { get; init; } = string.Empty;
        public DateTime? LastSwitchAtUtc { get; init; }
        public string LanShareAddress { get; init; } = string.Empty;
        public bool IsRecovering { get; init; }
        public string RecoveryStatus { get; init; } = string.Empty;
        public string DiagnosticWarning { get; init; } = string.Empty;
    }
}
