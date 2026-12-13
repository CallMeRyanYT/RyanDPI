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
    public sealed class StandbyFailoverStateMachine
    {
        public int LatencyThresholdMs { get; set; } = 250;
        public int FailedProbesThreshold { get; set; } = 3;
        public TimeSpan FailbackCooldown { get; set; } = TimeSpan.FromMinutes(12);
        public int FailbackHysteresisMs { get; set; } = 40;

        public bool IsOnBackup { get; private set; }
        public int ActiveBackupIndex { get; private set; } = -1;
        public int ConsecutiveFailedProbes { get; private set; }
        public int ConsecutiveSlowProbes { get; private set; }
        public DateTime? SwitchedToBackupAtUtc { get; private set; }
        public string LastSwitchReason { get; private set; } = string.Empty;

        public void ResetToPrimary(string reason = "Connected to Primary")
        {
            IsOnBackup = false;
            ActiveBackupIndex = -1;
            ConsecutiveFailedProbes = 0;
            ConsecutiveSlowProbes = 0;
            SwitchedToBackupAtUtc = null;
            LastSwitchReason = reason;
        }

        public void MarkManualBackupSwitch(int backupIndex, DateTime nowUtc, string reason = "Manual force switch to Backup")
        {
            IsOnBackup = true;
            ActiveBackupIndex = backupIndex;
            ConsecutiveFailedProbes = 0;
            ConsecutiveSlowProbes = 0;
            SwitchedToBackupAtUtc = nowUtc;
            LastSwitchReason = reason;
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
                if (ConsecutiveSlowProbes >= 2)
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
