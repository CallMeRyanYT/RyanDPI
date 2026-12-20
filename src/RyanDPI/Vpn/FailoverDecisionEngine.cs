namespace RyanDPI.Vpn
{
    public enum FailoverAction
    {
        None,
        SwitchToBackup,
        FailbackToPrimary
    }

    public sealed class FailoverDecision
    {
        public FailoverAction Action { get; init; } = FailoverAction.None;
        public int TargetBackupIndex { get; init; } = -1;
        public string Reason { get; init; } = string.Empty;
        public bool ImmediateCutover { get; init; }
    }

    /// <summary>
    /// Deterministic state machine for Single-Session Standby Failover & Auto-Failback
    /// (safe for 1-device free accounts such as Proton Free where only ONE WireGuard session may handshake at a time).
    /// </summary>
    public enum ModeCFeature
    {
        VmLanProxyShare,
        HostSmartFirefoxBridge
    }

    public static class ModeCMutualExclusion
    {
        /// <summary>
        /// Enforces strict mutual exclusion between Mode C's VM-side LAN Proxy Share
        /// and Host-side Smart Firefox Bridge so a single machine never binds conflicting
        /// SOCKS5 listeners or mixes Host/VM roles.
        /// </summary>
        public static (bool DisabledOther, string Notice) Apply(VpnSettingsModel settings, ModeCFeature enabling)
        {
            if (enabling == ModeCFeature.VmLanProxyShare)
            {
                bool wasOtherOn = settings.SmartBridgeEnabled;
                settings.AllowLanClients = true;
                settings.SmartBridgeEnabled = false;
                return wasOtherOn
                    ? (true, "Disabled 'On Host PC: Smart Firefox Bridge' automatically — VM LAN Proxy Share and Host Smart Firefox Bridge cannot run on the same machine.")
                    : (false, string.Empty);
            }
            else
            {
                bool wasOtherOn = settings.AllowLanClients;
                settings.SmartBridgeEnabled = true;
                settings.AllowLanClients = false;
                return wasOtherOn
                    ? (true, "Disabled 'Inside VM: Allow LAN Clients' automatically — Smart Firefox Bridge is for the Host PC only.")
                    : (false, string.Empty);
            }
        }
    }

    /// <summary>
    /// Exponential backoff policy (3s -> 10s -> 30s) used to prevent rapid sing-box respawns
    /// or Windows Firewall thrashing during upstream outages or adapter wake transitions.
    /// </summary>
    public sealed class RecoveryBackoffPolicy
    {
        private static readonly TimeSpan[] Steps =
        {
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30)
        };

        private int _attemptIndex;

        public int AttemptCount => _attemptIndex;

        public TimeSpan NextDelay()
        {
            var delay = Steps[Math.Min(_attemptIndex, Steps.Length - 1)];
            if (_attemptIndex < Steps.Length) _attemptIndex++;
            return delay;
        }

        public void Reset() => _attemptIndex = 0;
    }

    /// <summary>
    /// Tracks the last-applied Windows Firewall rule signatures so identical netsh rules
    /// are NEVER deleted and re-applied repeatedly (preventing LocalServiceNoNetworkFirewall
    /// & Network List Service 100% CPU flap loops).
    /// </summary>
    public sealed class FirewallRuleSyncState
    {
        public string? AppliedSingBoxAllowSignature { get; private set; }
        public string? AppliedLanShareSignature { get; private set; }
        public string? AppliedKillSwitchSignature { get; private set; }

        public bool NeedsSingBoxAllowUpdate(string exePath)
        {
            var sig = (exePath ?? string.Empty).Trim().ToLowerInvariant();
            return !string.Equals(AppliedSingBoxAllowSignature, sig, StringComparison.Ordinal);
        }

        public void MarkSingBoxAllowApplied(string exePath) =>
            AppliedSingBoxAllowSignature = (exePath ?? string.Empty).Trim().ToLowerInvariant();

        public bool NeedsLanShareUpdate(bool enabled, int port, string? remoteScope, string? localBindIp)
        {
            var sig = BuildLanShareSignature(enabled, port, remoteScope, localBindIp);
            return !string.Equals(AppliedLanShareSignature, sig, StringComparison.Ordinal);
        }

        public void MarkLanShareApplied(bool enabled, int port, string? remoteScope, string? localBindIp) =>
            AppliedLanShareSignature = BuildLanShareSignature(enabled, port, remoteScope, localBindIp);

        public bool NeedsKillSwitchUpdate(bool enabled, string exePath, IEnumerable<(string Host, int Port)> endpoints)
        {
            var sig = BuildKillSwitchSignature(enabled, exePath, endpoints);
            return !string.Equals(AppliedKillSwitchSignature, sig, StringComparison.Ordinal);
        }

        public void MarkKillSwitchApplied(bool enabled, string exePath, IEnumerable<(string Host, int Port)> endpoints) =>
            AppliedKillSwitchSignature = BuildKillSwitchSignature(enabled, exePath, endpoints);

        public void InvalidateAll()
        {
            AppliedSingBoxAllowSignature = null;
            AppliedLanShareSignature = null;
            AppliedKillSwitchSignature = null;
        }

        public static string BuildLanShareSignature(bool enabled, int port, string? remoteScope, string? localBindIp)
        {
            if (!enabled) return "OFF";
            return $"ON|{port}|{(remoteScope ?? string.Empty).Trim().ToLowerInvariant()}|{(localBindIp ?? string.Empty).Trim().ToLowerInvariant()}";
        }

        public static string BuildKillSwitchSignature(bool enabled, string exePath, IEnumerable<(string Host, int Port)> endpoints)
        {
            if (!enabled) return "OFF";
            var sorted = endpoints
                .Select(e => $"{e.Host.Trim().ToLowerInvariant()}:{e.Port}")
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal);
            return $"ON|{(exePath ?? string.Empty).Trim().ToLowerInvariant()}|{string.Join(",", sorted)}";
        }
    }

    public sealed class StandbyFailoverStateMachine
    {
        public int LatencyThresholdMs { get; set; } = 1500;
        public int FailedProbesThreshold { get; set; } = 3;
        public int SlowProbesThreshold { get; set; } = 3;
        public TimeSpan FailbackCooldown { get; set; } = TimeSpan.FromMinutes(12);
        public int FailbackHysteresisMs { get; set; } = 40;
        public TimeSpan RobloxBlockCooldown { get; set; } = TimeSpan.FromMinutes(15);
        public int RobloxFailedProbesThreshold { get; set; } = 2;

        private readonly Dictionary<string, DateTime> _robloxBlockedUntilUtc = new(StringComparer.OrdinalIgnoreCase);

        public bool IsOnBackup { get; private set; }
        public int ActiveBackupIndex { get; private set; } = -1;
        public int ConsecutiveFailedProbes { get; private set; }
        public int ConsecutiveSlowProbes { get; private set; }
        public int ConsecutiveRobloxFailures { get; private set; }
        public DateTime? SwitchedToBackupAtUtc { get; private set; }
        public string LastSwitchReason { get; private set; } = string.Empty;

        public void MarkNodeRobloxBlocked(string nodeId, DateTime nowUtc)
        {
            if (!string.IsNullOrWhiteSpace(nodeId))
                _robloxBlockedUntilUtc[nodeId] = nowUtc + RobloxBlockCooldown;
        }

        public void ClearNodeRobloxBlocked(string nodeId)
        {
            if (!string.IsNullOrWhiteSpace(nodeId))
                _robloxBlockedUntilUtc.Remove(nodeId);
        }

        public bool IsNodeRobloxBlocked(string nodeId, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(nodeId)) return false;
            if (_robloxBlockedUntilUtc.TryGetValue(nodeId, out var until))
            {
                if (nowUtc < until) return true;
                _robloxBlockedUntilUtc.Remove(nodeId);
            }
            return false;
        }

        public void ResetToPrimary(string reason = "Connected to Primary")
        {
            IsOnBackup = false;
            ActiveBackupIndex = -1;
            ConsecutiveFailedProbes = 0;
            ConsecutiveSlowProbes = 0;
            ConsecutiveRobloxFailures = 0;
            SwitchedToBackupAtUtc = null;
            LastSwitchReason = reason;
        }

        public void MarkManualBackupSwitch(int backupIndex, DateTime nowUtc, string reason = "Manual force switch to Backup")
        {
            IsOnBackup = true;
            ActiveBackupIndex = backupIndex;
            ConsecutiveFailedProbes = 0;
            ConsecutiveSlowProbes = 0;
            ConsecutiveRobloxFailures = 0;
            SwitchedToBackupAtUtc = nowUtc;
            LastSwitchReason = reason;
        }

        /// <summary>
        /// Evaluates a lightweight Roblox HTTPS TLS probe alongside general connectivity.
        /// Prevents silently staying on (or failing over onto) a Roblox-blocked NL exit IP
        /// while avoiding ping-pong flapping when all configured nodes are blocked.
        /// </summary>
        public FailoverDecision EvaluateRobloxTlsProbe(
            bool connectivityOk,
            bool robloxTlsOk,
            string primaryId,
            string activeNodeId,
            IReadOnlyList<string> backupIds,
            DateTime nowUtc)
        {
            if (!connectivityOk)
            {
                ConsecutiveRobloxFailures = 0;
                return new FailoverDecision { Action = FailoverAction.None };
            }

            if (robloxTlsOk)
            {
                ConsecutiveRobloxFailures = 0;
                ClearNodeRobloxBlocked(activeNodeId);
                return new FailoverDecision { Action = FailoverAction.None };
            }

            ConsecutiveRobloxFailures++;
            if (ConsecutiveRobloxFailures < RobloxFailedProbesThreshold)
            {
                return new FailoverDecision { Action = FailoverAction.None };
            }

            // Active node passed general connectivity yet repeatedly failed Roblox TLS handshake
            MarkNodeRobloxBlocked(activeNodeId, nowUtc);
            ConsecutiveRobloxFailures = 0;

            if (IsOnBackup)
            {
                // Prefer failing back to Primary if Primary is not currently marked Roblox-blocked
                if (!IsNodeRobloxBlocked(primaryId, nowUtc))
                {
                    var reason = $"Backup failed Roblox TLS probe -> returning to Primary ({primaryId})";
                    ResetToPrimary(reason);
                    return new FailoverDecision
                    {
                        Action = FailoverAction.FailbackToPrimary,
                        ImmediateCutover = true,
                        Reason = reason
                    };
                }

                // Otherwise try another backup not marked Roblox-blocked
                for (int i = 0; i < backupIds.Count; i++)
                {
                    if (i != ActiveBackupIndex && !IsNodeRobloxBlocked(backupIds[i], nowUtc))
                    {
                        ActiveBackupIndex = i;
                        SwitchedToBackupAtUtc = nowUtc;
                        LastSwitchReason = $"Active backup failed Roblox TLS -> switching to Backup #{i + 1}";
                        return new FailoverDecision
                        {
                            Action = FailoverAction.SwitchToBackup,
                            TargetBackupIndex = i,
                            ImmediateCutover = true,
                            Reason = LastSwitchReason
                        };
                    }
                }
                return new FailoverDecision { Action = FailoverAction.None, Reason = "All configured NL nodes failed Roblox TLS probe" };
            }

            // On Primary: only fail over to a Backup that is NOT marked Roblox-blocked
            for (int i = 0; i < backupIds.Count; i++)
            {
                if (!IsNodeRobloxBlocked(backupIds[i], nowUtc))
                {
                    IsOnBackup = true;
                    ActiveBackupIndex = i;
                    SwitchedToBackupAtUtc = nowUtc;
                    LastSwitchReason = $"Primary failed Roblox TLS probe -> switching to Backup #{i + 1}";
                    return new FailoverDecision
                    {
                        Action = FailoverAction.SwitchToBackup,
                        TargetBackupIndex = i,
                        ImmediateCutover = true,
                        Reason = LastSwitchReason
                    };
                }
            }

            return new FailoverDecision { Action = FailoverAction.None, Reason = "Primary failed Roblox TLS; no unblocked backup available" };
        }

        /// <summary>
        /// Overload that also avoids failing over onto a Roblox-blocked backup during a latency spike.
        /// </summary>
        public FailoverDecision EvaluateActiveProbe(
            bool reachable,
            int latencyMs,
            IReadOnlyList<string> backupIds,
            DateTime nowUtc)
        {
            if (backupIds.Count == 0)
            {
                return new FailoverDecision { Action = FailoverAction.None };
            }

            // If primary is reachable (only slow) and ALL backups are marked Roblox-blocked, stay on Primary!
            if (reachable && !IsOnBackup && latencyMs > LatencyThresholdMs &&
                backupIds.All(id => IsNodeRobloxBlocked(id, nowUtc)))
            {
                ConsecutiveFailedProbes = 0;
                ConsecutiveSlowProbes = 0;
                return new FailoverDecision
                {
                    Action = FailoverAction.None,
                    Reason = "Skipping latency failover because backup node(s) failed Roblox TLS"
                };
            }

            return EvaluateActiveProbe(reachable, latencyMs, backupIds.Count, nowUtc);
        }

        /// <summary>
        /// Evaluates a health probe on the currently active tunnel.
        /// When on Primary: triggers switch to Backup #0 after FailedProbesThreshold consecutive dead probes,
        /// or 2 consecutive probes exceeding LatencyThresholdMs.
        /// When on Backup: if current backup fails, rotates to next backup (or returns to Primary if none left).
        /// </summary>
        public FailoverDecision EvaluateActiveProbe(
            bool reachable,
            int latencyMs,
            int totalBackupsAvailable,
            DateTime nowUtc)
        {
            if (totalBackupsAvailable <= 0)
            {
                return new FailoverDecision { Action = FailoverAction.None };
            }

            if (!reachable)
            {
                ConsecutiveFailedProbes++;
                ConsecutiveSlowProbes = 0;

                if (ConsecutiveFailedProbes >= FailedProbesThreshold)
                {
                    if (!IsOnBackup)
                    {
                        IsOnBackup = true;
                        ActiveBackupIndex = 0;
                        ConsecutiveFailedProbes = 0;
                        SwitchedToBackupAtUtc = nowUtc;
                        LastSwitchReason = $"Primary unreachable ({FailedProbesThreshold} failed probes)";
                        return new FailoverDecision
                        {
                            Action = FailoverAction.SwitchToBackup,
                            TargetBackupIndex = 0,
                            ImmediateCutover = true,
                            Reason = LastSwitchReason
                        };
                    }
                    else if (ActiveBackupIndex + 1 < totalBackupsAvailable)
                    {
                        ActiveBackupIndex++;
                        ConsecutiveFailedProbes = 0;
                        SwitchedToBackupAtUtc = nowUtc;
                        LastSwitchReason = $"Backup #{ActiveBackupIndex} unreachable; rotating to Backup #{ActiveBackupIndex + 1}";
                        return new FailoverDecision
                        {
                            Action = FailoverAction.SwitchToBackup,
                            TargetBackupIndex = ActiveBackupIndex,
                            ImmediateCutover = true,
                            Reason = LastSwitchReason
                        };
                    }
                    else
                    {
                        ResetToPrimary("All backups unreachable; retrying Primary");
                        return new FailoverDecision
                        {
                            Action = FailoverAction.FailbackToPrimary,
                            ImmediateCutover = true,
                            Reason = LastSwitchReason
                        };
                    }
                }
                return new FailoverDecision { Action = FailoverAction.None };
            }

            // Reachable! Reset failure counter and check latency spike
            ConsecutiveFailedProbes = 0;

            if (!IsOnBackup && latencyMs > LatencyThresholdMs)
            {
                ConsecutiveSlowProbes++;
                if (ConsecutiveSlowProbes >= SlowProbesThreshold)
                {
                    IsOnBackup = true;
                    ActiveBackupIndex = 0;
                    ConsecutiveSlowProbes = 0;
                    SwitchedToBackupAtUtc = nowUtc;
                    LastSwitchReason = $"Primary latency spike ({latencyMs}ms > {LatencyThresholdMs}ms)";
                    return new FailoverDecision
                    {
                        Action = FailoverAction.SwitchToBackup,
                        TargetBackupIndex = 0,
                        ImmediateCutover = false, // Primary is slow, not dead: preserve existing connections cleanly
                        Reason = LastSwitchReason
                    };
                }
            }
            else
            {
                ConsecutiveSlowProbes = 0;
            }

            return new FailoverDecision { Action = FailoverAction.None };
        }

        public bool IsFailbackProbeDue(DateTime nowUtc)
        {
            if (!IsOnBackup || SwitchedToBackupAtUtc == null) return false;
            return (nowUtc - SwitchedToBackupAtUtc.Value) >= FailbackCooldown;
        }

        /// <summary>
        /// Evaluates a post-cooldown Primary probe against the active Backup's current latency.
        /// Fails back ONLY if Primary is reachable AND faster by at least FailbackHysteresisMs
        /// (preventing flapping back and forth!).
        /// </summary>
        public FailoverDecision EvaluatePrimaryFailbackProbe(
            bool primaryReachable,
            int primaryLatencyMs,
            int activeBackupLatencyMs,
            DateTime nowUtc)
        {
            if (!IsOnBackup || !IsFailbackProbeDue(nowUtc))
            {
                return new FailoverDecision { Action = FailoverAction.None };
            }

            if (primaryReachable &&
                primaryLatencyMs <= LatencyThresholdMs &&
                (activeBackupLatencyMs <= 0 || primaryLatencyMs <= activeBackupLatencyMs - FailbackHysteresisMs))
            {
                var reason = $"Auto-failback: Primary recovered ({primaryLatencyMs}ms vs Backup {activeBackupLatencyMs}ms, margin >= {FailbackHysteresisMs}ms)";
                ResetToPrimary(reason);
                return new FailoverDecision
                {
                    Action = FailoverAction.FailbackToPrimary,
                    ImmediateCutover = false,
                    Reason = reason
                };
            }

            // Delay next failback probe by one more cooldown interval if Primary is still not meaningfully better
            SwitchedToBackupAtUtc = nowUtc;
            return new FailoverDecision { Action = FailoverAction.None };
        }
    }

    public enum SmartBridgeRouteState
    {
        Stopped,
        VmProxy,
        LocalWireGuard,
        FailClosedReject
    }

    /// <summary>
    /// Deterministic state machine for Host Smart Firefox Bridge (127.0.0.1:25344):
    /// - VM Proxy ONLINE -> Route directly to VM LAN SOCKS5; Local WG STOPPED (protects 1-device limit)
    /// - VM Proxy OFFLINE -> Automatically bring up Local WG fallback (if configured)
    /// - VM Proxy BACK ONLINE -> Wait debounce (default 5s) before tearing down Local WG & switching back
    /// - BOTH UNAVAILABLE -> Fail-Closed (NEVER falls back to direct / real ISP IP!)
    /// </summary>
    public sealed class SmartBridgeStateMachine
    {
        public TimeSpan VmRecoveryDebounce { get; set; } = TimeSpan.FromSeconds(5);

        public SmartBridgeRouteState CurrentRoute { get; private set; } = SmartBridgeRouteState.Stopped;
        public DateTime? VmFirstSeenBackOnlineUtc { get; private set; }
        public int ConsecutiveVmFailures { get; private set; }

        public SmartBridgeRouteState Evaluate(
            bool vmProxyConfigured,
            bool vmProxyReachable,
            bool localFallbackConfigured,
            bool localFallbackHealthy,
            DateTime nowUtc)
        {
            if (vmProxyConfigured && vmProxyReachable)
            {
                ConsecutiveVmFailures = 0;

                if (CurrentRoute == SmartBridgeRouteState.LocalWireGuard)
                {
                    // Debounce before tearing down active local WireGuard and switching back to VM
                    VmFirstSeenBackOnlineUtc ??= nowUtc;
                    if ((nowUtc - VmFirstSeenBackOnlineUtc.Value) < VmRecoveryDebounce)
                    {
                        return CurrentRoute;
                    }
                }

                VmFirstSeenBackOnlineUtc = null;
                CurrentRoute = SmartBridgeRouteState.VmProxy;
                return CurrentRoute;
            }

            // VM proxy is either not configured or unreachable
            VmFirstSeenBackOnlineUtc = null;
            if (vmProxyConfigured)
            {
                ConsecutiveVmFailures++;
                // Require 2 missed probes if currently riding VM proxy to ignore single transient packet drop
                if (CurrentRoute == SmartBridgeRouteState.VmProxy && ConsecutiveVmFailures < 2)
                {
                    return CurrentRoute;
                }
            }

            if (localFallbackConfigured && localFallbackHealthy)
            {
                CurrentRoute = SmartBridgeRouteState.LocalWireGuard;
                return CurrentRoute;
            }

            // STRICT FAIL-CLOSED: NEVER fall back to direct!
            CurrentRoute = SmartBridgeRouteState.FailClosedReject;
            return CurrentRoute;
        }

        public void Reset()
        {
            CurrentRoute = SmartBridgeRouteState.Stopped;
            VmFirstSeenBackOnlineUtc = null;
            ConsecutiveVmFailures = 0;
        }
    }
}
