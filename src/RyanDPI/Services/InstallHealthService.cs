using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using RyanDPI.Models;
using RyanDPI.Vpn;

namespace RyanDPI.Services
{
    public sealed class InstallHealthCheckItem
    {
        public string Name { get; init; } = string.Empty;
        public string State { get; init; } = "OK"; // "OK", "AUTO-FIXED", "WARNING", "FAILED"
        public string Detail { get; init; } = string.Empty;
        public bool IsHealthy => State == "OK" || State == "AUTO-FIXED";
    }

    public sealed class InstallHealthReport
    {
        public List<InstallHealthCheckItem> Checks { get; init; } = new();
        public int AutoFixedCount => Checks.Count(c => c.State == "AUTO-FIXED");
        public bool AllHealthy => Checks.All(c => c.IsHealthy);
        public string Summary => AllHealthy
            ? (AutoFixedCount > 0
                ? $"All install & service checks passed ({AutoFixedCount} issue(s) auto-repaired)."
                : "All install, permission & service alignment checks passed.")
            : $"{Checks.Count(c => !c.IsHealthy)} install integrity issue(s) detected.";
    }

    /// <summary>
    /// Pure native .NET install integrity, self-detection, and auto-repair engine.
    ///   - Zero icacls.exe, zero takeown.exe, zero sc.exe, zero PowerShell spawns!
    ///   - Matches ProxiFyre 2.6.1's exact EngineServiceInstallLocationPolicy rules (including leaf CREATOR OWNER S-1-3-0 check
    ///     and ancestor-only rights so stock Windows C:\ S-1-5-11 AppendData is NEVER falsely flagged).
    ///   - Auto-protects ONLY {app}\res\proxifyre via native DirectorySecurity/FileSecurity.
    ///   - Auto-migrates any RyanPrivacy-owned service still pointing to a legacy C:\Program Files\RyanDPI\ path.
    ///   - Auto-cleans stale legacy GUI launchers in C:\Program Files\RyanDPI\.
    /// </summary>
    public static class InstallHealthService
    {
        private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        private const string LocalSystemSid = "S-1-5-18";
        private const string BuiltinAdminsSid = "S-1-5-32-544";

        private static readonly HashSet<string> TrustedSids = new(StringComparer.OrdinalIgnoreCase)
        {
            LocalSystemSid,
            BuiltinAdminsSid,
            TrustedInstallerSid
        };

        // Matches ProxiFyre 2.6.1 EngineServiceInstallLocationPolicy exact rights masks:
        private const FileSystemRights PayloadDangerousRights =
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Write |
            FileSystemRights.Delete |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;

        private const FileSystemRights AncestorDangerousRights =
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Delete |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;

        private const int GenericAllMask = 0x10000000;
        private const int GenericWriteMask = 0x40000000;

        /// <summary>
        /// Exact native C# equivalent of ProxiFyre 2.6.1's EngineServiceInstallLocationPolicy.IsProtected:
        ///   - On the leaf directory (res\proxifyre) and its files: rejects ANY non-trusted SID (including
        ///     CREATOR OWNER S-1-3-0 even when InheritOnly!) with Write/Delete/Permission-Control rights.
        ///   - On ancestor directories (res, RyanPrivacy, Program Files, C:\): checks ONLY AncestorDangerousRights
        ///     (Delete/ChangePermissions/TakeOwnership, NOT AppendData/Write) and skips InheritOnly ACEs,
        ///     so stock Windows 10/11 C:\ (S-1-5-11 AppendData) and Program Files (S-1-3-0 InheritOnly) pass cleanly!
        /// </summary>
        public static (bool Checked, bool IsProtected, string Reason) CheckProxiFyrePolicyExact(string proxiFyreExePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(proxiFyreExePath) || !File.Exists(proxiFyreExePath))
                    return (false, false, "ProxiFyre.exe is missing.");

                var leafDir = Path.GetDirectoryName(proxiFyreExePath);
                if (string.IsNullOrWhiteSpace(leafDir) || !Directory.Exists(leafDir))
                    return (false, false, "ProxiFyre directory is missing.");

                // 1. Check leaf directory (isPayload = true -> rejects S-1-3-0 InheritOnly & Write rights!)
                var leafInfo = new DirectoryInfo(leafDir);
                if (!CheckSecurityObject(leafInfo, isPayload: true, out var leafReason))
                    return (true, false, leafReason);

                // 2. Check all files inside leaf directory
                foreach (var file in leafInfo.GetFiles())
                {
                    if (!CheckSecurityObject(file, isPayload: true, out var fileReason))
                        return (true, false, fileReason);
                }

                // 3. Check ancestor directory chain up to root drive (isPayload = false)
                var parent = leafInfo.Parent;
                while (parent != null)
                {
                    if (!CheckSecurityObject(parent, isPayload: false, out var ancReason))
                        return (true, false, ancReason);
                    parent = parent.Parent;
                }

                return (true, true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, false, ex.Message);
            }
        }

        private static bool CheckSecurityObject(FileSystemInfo fsi, bool isPayload, out string reason)
        {
            reason = string.Empty;
            FileSystemSecurity sec = fsi is DirectoryInfo di
                ? di.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : ((FileInfo)fsi).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);

            var ownerSid = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (ownerSid != null && !TrustedSids.Contains(ownerSid.Value))
            {
                reason = $"'{fsi.FullName}' is owned by untrusted SID '{ownerSid.Value}'.";
                return false;
            }

            var dangerousMask = isPayload ? PayloadDangerousRights : AncestorDangerousRights;
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                bool isInheritOnly = (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0;
                // Ancestors allow InheritOnly ACEs (stock Program Files has CREATOR OWNER InheritOnly);
                // leaf payload dir rejects InheritOnly write/full ACEs (ProxiFyre rejects S-1-3-0 on its own dir!).
                if (!isPayload && isInheritOnly) continue;

                if (rule.IdentityReference is not SecurityIdentifier sid) continue;
                if (TrustedSids.Contains(sid.Value)) continue;

                int raw = (int)rule.FileSystemRights;
                bool hasGeneric = isPayload
                    ? ((raw & GenericAllMask) != 0 || (raw & GenericWriteMask) != 0)
                    : ((raw & GenericAllMask) != 0);
                if (hasGeneric || (rule.FileSystemRights & dangerousMask) != 0)
                {
                    reason = $"'{fsi.FullName}' grants write, delete, or permission-control access to '{sid.Value}'.";
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Pure native .NET NTFS ACL protection strictly on {app}\res\proxifyre and its direct files.
        /// Strips inherited CREATOR OWNER (S-1-3-0) so ProxiFyre 2.6.1 starts cleanly on EVERY Windows 10/11 PC
        /// with ZERO icacls.exe, ZERO takeown.exe, and ZERO modifications to C:\ or Program Files!
        /// </summary>
        public static (bool Success, string Detail) EnsureProxiFyreFolderProtectedNative(string proxiFyreDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(proxiFyreDir) || !Directory.Exists(proxiFyreDir))
                    return (false, $"ProxiFyre folder not found: {proxiFyreDir}");

                var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

                var di = new DirectoryInfo(proxiFyreDir);
                var ds = new DirectorySecurity();
                ds.SetOwner(adminSid);
                ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                ds.AddAccessRule(new FileSystemAccessRule(
                    systemSid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(
                    adminSid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(ds);

                foreach (var file in di.GetFiles())
                {
                    try { File.SetAttributes(file.FullName, FileAttributes.Normal); } catch { }
                    var fs = new FileSecurity();
                    fs.SetOwner(adminSid);
                    fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    fs.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    fs.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    file.SetAccessControl(fs);
                }

                // Also protect logs subfolder if present
                var logsDir = Path.Combine(proxiFyreDir, "logs");
                if (Directory.Exists(logsDir))
                {
                    new DirectoryInfo(logsDir).SetAccessControl(ds);
                }

                var exePath = Path.Combine(proxiFyreDir, "ProxiFyre.exe");
                var (checkedOk, isProtected, reason) = CheckProxiFyrePolicyExact(exePath);
                if (checkedOk && !isProtected)
                {
                    return (false, $"Folder ACL updated, but ancestor still blocks policy: {reason}");
                }

                return (true, $"Protected {proxiFyreDir} natively (Administrators + SYSTEM only; CREATOR OWNER removed).");
            }
            catch (Exception ex)
            {
                return (false, $"Native ProxiFyre ACL protection error: {ex.Message}");
            }
        }

        /// <summary>
        /// Runs the full self-detecting & auto-healing install integrity check:
        ///   1. Verifies all required bundled binaries exist in {app}\res\...
        ///   2. Verifies ProxiFyre's exact security policy & auto-fixes res\proxifyre natively if S-1-3-0 is present.
        ///   3. Detects any RyanPrivacy-owned Windows service still pointing to legacy C:\Program Files\RyanDPI\
        ///      or a missing binary, and migrates its binPath cleanly to the current install folder.
        ///   4. Cleans up stale legacy GUI binaries in C:\Program Files\RyanDPI\ if running from RyanPrivacy\.
        /// </summary>
        public static InstallHealthReport RunSelfCheckAndAutoHeal(RyanDpiSettings? settings = null, bool autoFix = true)
        {
            var checks = new List<InstallHealthCheckItem>();
            var activeSettings = settings ?? RyanDpiSettings.Load();
            var baseDir = RyanDpiEngineService.AppBaseDir.TrimEnd('\\');

            // 1. Install Location & Self-Contained .NET 8 Check
            bool hasBundledCoreClr = File.Exists(Path.Combine(baseDir, "coreclr.dll"));
            bool isLegacyPath = baseDir.Equals(RyanDpiEngineService.LegacyInstallRootDir, StringComparison.OrdinalIgnoreCase);
            checks.Add(new InstallHealthCheckItem
            {
                Name = "Install Location & Runtime",
                State = isLegacyPath ? "WARNING" : "OK",
                Detail = isLegacyPath
                    ? $"Running from legacy path ({baseDir}). Run Setup Installer to migrate to C:\\Program Files\\RyanPrivacy."
                    : $"{baseDir} • {(hasBundledCoreClr ? "Built-in .NET 8.0 (Self-Contained)" : "System .NET 8.0")}"
            });

            // 2. Bundled Engine Binaries Integrity Check
            var requiredBins = new (string Label, string Path)[]
            {
                ("ByeDPI", RyanDpiEngineService.EngineCiadpiExe),
                ("ProxiFyre", RyanDpiEngineService.EngineProxiFyreExe),
                ("DNSCrypt", RyanDpiEngineService.EngineDnsCryptExe),
                ("WinWS (RU)", RyanDpiEngineService.EngineWinWsExe),
                ("sing-box (VPN)", RyanVpnController.ResolveSingBoxExePath())
            };
            var missingBins = requiredBins.Where(b => !File.Exists(b.Path)).Select(b => b.Label).ToList();
            checks.Add(new InstallHealthCheckItem
            {
                Name = "Bundled Engine Binaries",
                State = missingBins.Count == 0 ? "OK" : "FAILED",
                Detail = missingBins.Count == 0
                    ? "All 5 bundled engines present and intact (ByeDPI, ProxiFyre, DNSCrypt, WinWS, sing-box)."
                    : $"Missing: {string.Join(", ", missingBins)} (an antivirus may have quarantined files — reinstall Setup)."
            });

            // 3. ProxiFyre Folder Security Policy (Auto-Fixes S-1-3-0 CREATOR OWNER natively!)
            if (File.Exists(RyanDpiEngineService.EngineProxiFyreExe))
            {
                var (polChecked, isProtected, reason) = CheckProxiFyrePolicyExact(RyanDpiEngineService.EngineProxiFyreExe);
                if (polChecked && isProtected)
                {
                    checks.Add(new InstallHealthCheckItem
                    {
                        Name = "ProxiFyre Security Policy",
                        State = "OK",
                        Detail = $"Verified protected ({RyanDpiEngineService.EngineProxiFyreDir})."
                    });
                }
                else if (autoFix)
                {
                    var (fixedOk, fixDetail) = EnsureProxiFyreFolderProtectedNative(RyanDpiEngineService.EngineProxiFyreDir);
                    LogService.Info($"[InstallHealth] ProxiFyre policy auto-fix ok={fixedOk}: {fixDetail}");
                    checks.Add(new InstallHealthCheckItem
                    {
                        Name = "ProxiFyre Security Policy",
                        State = fixedOk ? "AUTO-FIXED" : "FAILED",
                        Detail = fixedOk
                            ? "Auto-repaired folder permissions natively (removed inherited CREATOR OWNER S-1-3-0)."
                            : fixDetail
                    });
                }
                else
                {
                    checks.Add(new InstallHealthCheckItem
                    {
                        Name = "ProxiFyre Security Policy",
                        State = "WARNING",
                        Detail = reason
                    });
                }
            }

            // 4. Windows Service Path Alignment Check (migrates stale legacy C:\Program Files\RyanDPI\ binPaths!)
            var migratedServices = new List<string>();
            var misalignedServices = new List<string>();
            CheckAndAlignService(
                RyanDpiEngineService.RouterServiceName,
                RyanDpiEngineService.EngineProxiFyreExe,
                $"\"{RyanDpiEngineService.EngineProxiFyreExe}\"",
                "RyanDPI Router (ProxiFyre)",
                "RyanDPI system-wide transparent application router.",
                activeSettings.StartWithWindows,
                delayedAutoStart: ServiceControlHelper.ComputeProxiFyreDelayedAutoStart(activeSettings.StartWithWindows),
                dependencies: RyanDpiEngineService.RouterServiceDependencies,
                autoFix, migratedServices, misalignedServices);

            var dnsToml = Path.Combine(RyanDpiEngineService.EngineDnsCryptDir, "dnscrypt-proxy.toml");
            if (File.Exists(RyanDpiEngineService.EngineDnsCryptExe) && File.Exists(dnsToml))
            {
                CheckAndAlignService(
                    DnsService.DnsCryptServiceName,
                    RyanDpiEngineService.EngineDnsCryptExe,
                    $"\"{RyanDpiEngineService.EngineDnsCryptExe}\" -config \"{dnsToml}\"",
                    "RyanPrivacy Encrypted DNS (DNSCrypt-Proxy)",
                    "RyanPrivacy encrypted DNS resolver (DNSCrypt-Proxy)",
                    activeSettings.StartWithWindows,
                    delayedAutoStart: false,
                    dependencies: null,
                    autoFix, migratedServices, misalignedServices);
            }

            // Also check RyanDpiEngine if pointing to deleted legacy engine\ folder OR start type mismatch
            var engState = ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName);
            if (engState != ComponentState.NotInstalled)
            {
                var engBin = ServiceControlHelper.QueryServiceBinaryPath(RyanDpiEngineService.EngineServiceName);
                uint desiredEngStart = ServiceControlHelper.ComputeDesiredStartType(activeSettings.StartWithWindows);
                bool startMismatch = !activeSettings.UsesKernelWinWsEngine &&
                                     ServiceControlHelper.QueryServiceStartType(RyanDpiEngineService.EngineServiceName) != desiredEngStart;
                bool staleLegacy = engBin.Contains(@"\RyanDPI\engine\", StringComparison.OrdinalIgnoreCase);
                if (staleLegacy || startMismatch)
                {
                    if (autoFix)
                    {
                        bool wasRunning = engState == ComponentState.Running;
                        if (staleLegacy && wasRunning) ServiceControlHelper.StopService(RyanDpiEngineService.EngineServiceName, 6000);
                        var desiredBin = activeSettings.UsesKernelWinWsEngine
                            ? $"\"{RyanDpiEngineService.OwnHostExe}\" --service-winws \"{RyanDpiEngineService.EngineWinWsExe}\" \"{RyanDpiEngineService.EngineWinWsArgsFile}\""
                            : activeSettings.UsesBuiltInUsqueService
                                ? $"\"{RyanDpiEngineService.OwnHostExe}\" --service-psiphon \"{RyanDpiEngineService.EnginePsiphonExe}\" \"{RyanDpiEngineService.EnginePsiphonUsqueExe}\" \"{RyanDpiEngineService.EnginePsiphonDataDir}\" {RyanDpiSettings.UsqueSocksPort}"
                                : $"\"{RyanDpiEngineService.EngineCiadpiExe}\" {activeSettings.BuildCiadpiArguments()}";
                        var (ok, _) = ServiceControlHelper.CreateOrUpdateServiceNative(
                            RyanDpiEngineService.EngineServiceName, "RyanDPI Engine",
                            "RyanDPI local DPI bypass engine.", desiredBin, autoStart: activeSettings.StartWithWindows);
                        if (ok)
                        {
                            migratedServices.Add(RyanDpiEngineService.EngineServiceName);
                            if (staleLegacy && wasRunning) ServiceControlHelper.StartService(RyanDpiEngineService.EngineServiceName, 8000);
                        }
                        else misalignedServices.Add(RyanDpiEngineService.EngineServiceName);
                    }
                    else
                    {
                        misalignedServices.Add(RyanDpiEngineService.EngineServiceName);
                    }
                }
            }

            checks.Add(new InstallHealthCheckItem
            {
                Name = "Service Binary Alignment",
                State = misalignedServices.Count > 0 ? "WARNING" : (migratedServices.Count > 0 ? "AUTO-FIXED" : "OK"),
                Detail = misalignedServices.Count > 0
                    ? $"Service path needs update: {string.Join(", ", misalignedServices)}"
                    : migratedServices.Count > 0
                        ? $"Auto-migrated service path(s) to current install: {string.Join(", ", migratedServices)}"
                        : "All installed RyanPrivacy services point cleanly to the current install folder."
            });

            // 5. Legacy Duplicate Install Cleanup (C:\Program Files\RyanDPI\ stale launchers)
            int cleanedLegacyFiles = 0;
            if (!isLegacyPath && Directory.Exists(RyanDpiEngineService.LegacyInstallRootDir))
            {
                var staleGuiFiles = new[]
                {
                    "RyanPrivacy.exe", "RyanPrivacy.dll", "RyanPrivacy.deps.json", "RyanPrivacy.runtimeconfig.json",
                    "RyanDPI.exe", "RyanDPI.dll", "RyanDPI.deps.json", "RyanDPI.runtimeconfig.json"
                };
                if (autoFix)
                {
                    foreach (var f in staleGuiFiles)
                    {
                        var full = Path.Combine(RyanDpiEngineService.LegacyInstallRootDir, f);
                        if (File.Exists(full))
                        {
                            try { File.Delete(full); cleanedLegacyFiles++; } catch { }
                        }
                    }
                }
            }

            bool legacyStillHasExe = !isLegacyPath &&
                (File.Exists(Path.Combine(RyanDpiEngineService.LegacyInstallRootDir, "RyanPrivacy.exe")) ||
                 File.Exists(Path.Combine(RyanDpiEngineService.LegacyInstallRootDir, "RyanDPI.exe")));
            checks.Add(new InstallHealthCheckItem
            {
                Name = "Clean Single-Install Check",
                State = legacyStillHasExe ? "WARNING" : (cleanedLegacyFiles > 0 ? "AUTO-FIXED" : "OK"),
                Detail = legacyStillHasExe
                    ? "Stale executable still exists in C:\\Program Files\\RyanDPI\\ (close old instance to remove)."
                    : cleanedLegacyFiles > 0
                        ? $"Cleaned {cleanedLegacyFiles} stale legacy file(s) from C:\\Program Files\\RyanDPI\\."
                        : "Clean single install — zero duplicate legacy executables."
            });

            return new InstallHealthReport { Checks = checks };
        }

        private static void CheckAndAlignService(
            string serviceName,
            string expectedExePath,
            string desiredBinPath,
            string displayName,
            string description,
            bool autoStart,
            bool delayedAutoStart,
            string[]? dependencies,
            bool autoFix,
            List<string> migrated,
            List<string> misaligned)
        {
            var state = ServiceControlHelper.QueryServiceState(serviceName);
            if (state == ComponentState.NotInstalled || !File.Exists(expectedExePath)) return;

            var currentBin = ServiceControlHelper.QueryServiceBinaryPath(serviceName);
            bool matchesCurrent = currentBin.Contains(expectedExePath, StringComparison.OrdinalIgnoreCase);
            uint desiredStart = ServiceControlHelper.ComputeDesiredStartType(autoStart);
            bool startMatches = ServiceControlHelper.QueryServiceStartType(serviceName) == desiredStart;
            bool desiredDelayed = autoStart && delayedAutoStart;
            bool delayedMatches = ServiceControlHelper.QueryServiceDelayedAutoStart(serviceName) == desiredDelayed;
            bool depsMatch = dependencies == null ||
                             ServiceControlHelper.HasMatchingDependencies(
                                 ServiceControlHelper.QueryServiceDependencies(serviceName),
                                 dependencies);
            if (matchesCurrent && startMatches && delayedMatches && depsMatch) return;

            if (!autoFix)
            {
                misaligned.Add(serviceName);
                return;
            }

            bool wasRunning = state == ComponentState.Running;
            if (!matchesCurrent && wasRunning) ServiceControlHelper.StopService(serviceName, 6000);
            var (ok, _) = ServiceControlHelper.CreateOrUpdateServiceNative(
                serviceName, displayName, description, desiredBinPath,
                autoStart: autoStart, delayedAutoStart: delayedAutoStart, dependencies: dependencies);
            if (ok)
            {
                migrated.Add(serviceName);
                if (!matchesCurrent && wasRunning) ServiceControlHelper.StartService(serviceName, 10000);
            }
            else
            {
                misaligned.Add(serviceName);
            }
        }
    }
}
