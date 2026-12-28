using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using RyanDPI.Models;

namespace RyanDPI.Services
{
    /// <summary>
    /// Native Win32 DNS resolver cache flush (replaces hidden ipconfig / PowerShell Clear-DnsClientCache spawns).
    /// </summary>
    internal static class NativeDnsFlush
    {
        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        private static extern bool DnsFlushResolverCacheNative();

        public static bool Flush()
        {
            try
            {
                return DnsFlushResolverCacheNative();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Native Windows Firewall COM API wrapper (HNetCfg.FwPolicy2 / HNetCfg.FWRule).
    /// Replaces dozens of hidden netsh.exe advfirewall child-process spawns with clean in-process COM calls,
    /// eliminating behavioral AV false positives and speeding up rule updates by >20x.
    /// </summary>
    public static class WindowsFirewallHelper
    {
        public const int ProtoTcp = 6;
        public const int ProtoUdp = 17;
        public const int ProtoAny = 256;

        private const int DirIn = 1;
        private const int DirOut = 2;
        private const int ActionBlock = 0;
        private const int ActionAllow = 1;
        private const int ProfilesAll = 0x7FFFFFFF;

        private static dynamic? CreatePolicy()
        {
            var t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            return t != null ? Activator.CreateInstance(t) : null;
        }

        private static dynamic? CreateRule()
        {
            var t = Type.GetTypeFromProgID("HNetCfg.FWRule");
            return t != null ? Activator.CreateInstance(t) : null;
        }

        public static bool HasRule(string ruleName)
        {
            try
            {
                dynamic? policy = CreatePolicy();
                if (policy == null) return false;
                foreach (dynamic rule in policy.Rules)
                {
                    if (string.Equals((string?)rule.Name, ruleName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static bool DeleteRuleByName(string ruleName)
        {
            try
            {
                dynamic? policy = CreatePolicy();
                if (policy == null) return false;

                // Remove every duplicate rule sharing the exact name (matching netsh delete rule behavior)
                int guard = 0;
                while (guard++ < 32 && HasRule(ruleName))
                {
                    policy.Rules.Remove(ruleName);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool AddOrReplaceRule(
            string name,
            bool outbound,
            bool allow,
            int protocol = ProtoAny,
            string? programPath = null,
            string? remotePorts = null,
            string? localPorts = null,
            string? remoteAddresses = null,
            string? localAddresses = null,
            bool deleteExistingFirst = true)
        {
            try
            {
                dynamic? policy = CreatePolicy();
                dynamic? rule = CreateRule();
                if (policy == null || rule == null) return false;

                if (deleteExistingFirst)
                {
                    DeleteRuleByName(name);
                }

                rule!.Name = name;
                rule.Description = "RyanPrivacy network rule";
                rule.Grouping = "RyanPrivacy";
                rule.Direction = outbound ? DirOut : DirIn;
                rule.Action = allow ? ActionAllow : ActionBlock;
                rule.Profiles = ProfilesAll;
                rule.Protocol = protocol;
                if (!string.IsNullOrWhiteSpace(programPath)) rule.ApplicationName = programPath;
                if (!string.IsNullOrWhiteSpace(remotePorts)) rule.RemotePorts = remotePorts;
                if (!string.IsNullOrWhiteSpace(localPorts)) rule.LocalPorts = localPorts;
                if (!string.IsNullOrWhiteSpace(remoteAddresses)) rule.RemoteAddresses = remoteAddresses;
                if (!string.IsNullOrWhiteSpace(localAddresses)) rule.LocalAddresses = localAddresses;
                rule.Enabled = true;

                policy!.Rules.Add(rule);
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Firewall COM] Failed to add rule '{name}': {ex.Message}");
                return false;
            }
        }

        public static bool SetDefaultOutboundBlocked(bool blockOutbound)
        {
            try
            {
                dynamic? policy = CreatePolicy();
                if (policy == null) return false;
                int action = blockOutbound ? ActionBlock : ActionAllow;
                // 1 = Domain, 2 = Private, 4 = Public
                policy.DefaultOutboundAction[1] = action;
                policy.DefaultOutboundAction[2] = action;
                policy.DefaultOutboundAction[4] = action;
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Firewall COM] Failed to set DefaultOutboundAction={blockOutbound}: {ex.Message}");
                return false;
            }
        }

        public static bool IsAnyProfileDefaultOutboundBlocked()
        {
            try
            {
                dynamic? policy = CreatePolicy();
                if (policy == null) return false;
                return (int)policy.DefaultOutboundAction[1] == ActionBlock ||
                       (int)policy.DefaultOutboundAction[2] == ActionBlock ||
                       (int)policy.DefaultOutboundAction[4] == ActionBlock;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Native Windows Task Scheduler COM helper strictly for deleting RyanPrivacy's OWN legacy
    /// scheduled task during uninstall cleanup (replaces schtasks.exe spawns).
    /// </summary>
    internal static class NativeTaskSchedulerCleanup
    {
        public static void DeleteOwnLegacyTask(string taskName)
        {
            try
            {
                var t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return;
                dynamic? svc = Activator.CreateInstance(t);
                if (svc == null) return;
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                root.DeleteTask(taskName, 0);
                LogService.Info($"Removed legacy RyanPrivacy scheduled task '{taskName}'.");
            }
            catch
            {
                // Task does not exist or already removed
            }
        }
    }

    /// <summary>
    /// Native Win32 Service Control Manager (advapi32.dll) operations for RyanPrivacy's OWN services
    /// and strictly read-only service/driver enumeration. Eliminates hidden sc.exe / powershell.exe spawns,
    /// enforces DEMAND_START by default (AUTO_START only when user opts in), and clears aggressive
    /// SCM failure-restart recovery actions so stopped or quarantined services never respawn forever.
    /// </summary>
    public static class ServiceControlHelper
    {
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;

        private const uint SERVICE_QUERY_CONFIG = 0x0001;
        private const uint SERVICE_CHANGE_CONFIG = 0x0002;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_START = 0x0010;
        private const uint SERVICE_STOP = 0x0020;
        private const uint DELETE = 0x00010000;
        private const uint SERVICE_ALL_ACCESS = 0xF01FF;

        private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
        public const uint SERVICE_AUTO_START = 0x00000002;
        public const uint SERVICE_DEMAND_START = 0x00000003;
        private const uint SERVICE_ERROR_NORMAL = 0x00000001;

        private const uint SERVICE_CONTROL_STOP = 0x00000001;
        private const uint SERVICE_STOPPED = 0x00000001;
        private const uint SERVICE_START_PENDING = 0x00000002;
        private const uint SERVICE_STOP_PENDING = 0x00000003;
        private const uint SERVICE_RUNNING = 0x00000004;
        private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;

        private const uint SERVICE_CONFIG_DESCRIPTION = 1;
        private const uint SERVICE_CONFIG_FAILURE_ACTIONS = 2;
        private const uint SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;

        private const uint SERVICE_WIN32 = 0x00000030;
        private const uint SERVICE_DRIVER = 0x0000000B;
        private const uint SERVICE_ACTIVE = 0x00000001;
        private const int SC_ENUM_PROCESS_INFO = 0;

        private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
        private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
        private const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;
        private const int ERROR_SERVICE_EXISTS = 1073;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const int ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
            public uint dwProcessId;
            public uint dwServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ENUM_SERVICE_STATUS_PROCESS
        {
            public IntPtr lpServiceName;
            public IntPtr lpDisplayName;
            public SERVICE_STATUS_PROCESS ServiceStatusProcess;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct QUERY_SERVICE_CONFIG
        {
            public uint dwServiceType;
            public uint dwStartType;
            public uint dwErrorControl;
            public IntPtr lpBinaryPathName;
            public IntPtr lpLoadOrderGroup;
            public uint dwTagId;
            public IntPtr lpDependencies;
            public IntPtr lpServiceStartName;
            public IntPtr lpDisplayName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SERVICE_DESCRIPTION
        {
            public string lpDescription;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_DELAYED_AUTO_START_INFO
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool fDelayedAutostart;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SERVICE_FAILURE_ACTIONS
        {
            public uint dwResetPeriod;
            public IntPtr lpRebootMsg;
            public IntPtr lpCommand;
            public uint cActions;
            public IntPtr lpsaActions;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateServiceW(
            IntPtr hSCManager,
            string lpServiceName,
            string lpDisplayName,
            uint dwDesiredAccess,
            uint dwServiceType,
            uint dwStartType,
            uint dwErrorControl,
            string lpBinaryPathName,
            string? lpLoadOrderGroup,
            IntPtr lpdwTagId,
            byte[]? lpDependencies,
            string? lpServiceStartName,
            string? lpPassword);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ChangeServiceConfigW(
            IntPtr hService,
            uint dwServiceType,
            uint dwStartType,
            uint dwErrorControl,
            string? lpBinaryPathName,
            string? lpLoadOrderGroup,
            IntPtr lpdwTagId,
            byte[]? lpDependencies,
            string? lpServiceStartName,
            string? lpPassword,
            string? lpDisplayName);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ChangeServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpInfo);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool EnumServicesStatusExW(
            IntPtr hSCManager,
            int infoLevel,
            uint dwServiceType,
            uint dwServiceState,
            IntPtr lpServices,
            uint cbBufSize,
            out uint pcbBytesNeeded,
            out uint lpServicesReturned,
            ref uint lpResumeHandle,
            string? pszGroupName);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DeleteService(IntPtr hService);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        /// <summary>
        /// Pure, unit-testable start-type policy: DEMAND_START by default; AUTO_START only when
        /// the user explicitly opted into StartWithWindows.
        /// </summary>
        public static uint ComputeDesiredStartType(bool startWithWindows) =>
            startWithWindows ? SERVICE_AUTO_START : SERVICE_DEMAND_START;

        /// <summary>
        /// Pure, unit-testable policy: ProxiFyreService already declares explicit SCM dependencies
        /// (NDISRD + nsi + RyanDpiEngine), so it MUST use immediate AUTO_START (DelayedAutostart=false)
        /// instead of Windows's ~2-minute Delayed-Auto holdback that leaves App Router inactive after boot.
        /// </summary>
        public static bool ComputeProxiFyreDelayedAutoStart(bool startWithWindows) => false;

        /// <summary>
        /// Case-insensitive, order-independent comparison of Windows service dependency lists.
        /// </summary>
        public static bool HasMatchingDependencies(IEnumerable<string>? actual, IEnumerable<string>? expected)
        {
            var actSet = new HashSet<string>(
                (actual ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.OrdinalIgnoreCase);
            var expSet = new HashSet<string>(
                (expected ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.OrdinalIgnoreCase);
            return actSet.SetEquals(expSet);
        }

        public static bool IsServiceStartPending(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return false;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;

                return QueryServiceStatus(svc, out var status) && status.dwCurrentState == SERVICE_START_PENDING;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static bool QueryServiceDelayedAutoStart(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return false;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
                if (svc == IntPtr.Zero) return false;

                QueryServiceConfig2W(svc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 4096) return false;

                buf = Marshal.AllocHGlobal((int)needed);
                if (!QueryServiceConfig2W(svc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, buf, needed, out _)) return false;

                var info = Marshal.PtrToStructure<SERVICE_DELAYED_AUTO_START_INFO>(buf);
                return info.fDelayedAutostart;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static List<string> QueryServiceDependencies(string serviceName)
        {
            var result = new List<string>();
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return result;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
                if (svc == IntPtr.Zero) return result;

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 65536) return result;

                buf = Marshal.AllocHGlobal((int)needed);
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return result;

                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
                if (cfg.lpDependencies == IntPtr.Zero) return result;

                IntPtr cursor = cfg.lpDependencies;
                while (true)
                {
                    var item = Marshal.PtrToStringUni(cursor);
                    if (string.IsNullOrEmpty(item)) break;
                    result.Add(item);
                    cursor = IntPtr.Add(cursor, (item.Length + 1) * 2);
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
            return result;
        }

        /// <summary>
        /// Pure, unit-testable safe WinDivert driver cleanup decision:
        /// NEVER attempt to stop WinDivert if a foreign process (e.g., user's zapret/GoodbyeDPI) owns it.
        /// </summary>
        public static bool ShouldStopWinDivertDriver(bool ownWinWsStopped, bool hasForeignWinDivertOwner, ComponentState driverState) =>
            ownWinWsStopped && !hasForeignWinDivertOwner && driverState == ComponentState.Running;

        public static ComponentState QueryServiceState(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return ComponentState.NotInstalled;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    return err == ERROR_SERVICE_DOES_NOT_EXIST ? ComponentState.NotInstalled : ComponentState.Stopped;
                }

                if (QueryServiceStatus(svc, out var status))
                {
                    return status.dwCurrentState == SERVICE_RUNNING
                        ? ComponentState.Running
                        : ComponentState.Stopped;
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
            return ComponentState.NotInstalled;
        }

        public static string QueryServiceBinaryPath(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return string.Empty;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
                if (svc == IntPtr.Zero) return string.Empty;

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 65536) return string.Empty;

                buf = Marshal.AllocHGlobal((int)needed);
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return string.Empty;

                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
                return cfg.lpBinaryPathName != IntPtr.Zero
                    ? Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? string.Empty
                    : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static uint QueryServiceStartType(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return 0;

                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
                if (svc == IntPtr.Zero) return 0;

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 65536) return 0;

                buf = Marshal.AllocHGlobal((int)needed);
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return 0;

                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
                return cfg.dwStartType;
            }
            catch
            {
                return 0;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static List<(string ServiceName, ComponentState State)> EnumerateRunningServicesAndDriversNative()
        {
            var result = new List<(string, ComponentState)>();
            IntPtr scm = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
                if (scm == IntPtr.Zero) return result;

                uint needed = 0;
                uint returned = 0;
                uint resume = 0;
                EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_ACTIVE,
                    IntPtr.Zero, 0, out needed, out returned, ref resume, null);
                if (needed == 0) return result;

                buf = Marshal.AllocHGlobal((int)needed);
                resume = 0;
                if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_ACTIVE,
                    buf, needed, out needed, out returned, ref resume, null))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_MORE_DATA && err != ERROR_INSUFFICIENT_BUFFER) return result;
                }

                int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < returned; i++)
                {
                    IntPtr ptr = IntPtr.Add(buf, i * structSize);
                    var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(ptr);
                    var name = entry.lpServiceName != IntPtr.Zero
                        ? Marshal.PtrToStringUni(entry.lpServiceName)
                        : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    var st = entry.ServiceStatusProcess.dwCurrentState == SERVICE_RUNNING
                        ? ComponentState.Running
                        : ComponentState.Stopped;
                    result.Add((name, st));
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
            return result;
        }

        public static (bool Success, int Win32Error) StartService(string serviceName, int waitMs = 12000)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

                svc = OpenServiceW(scm, serviceName, SERVICE_START | SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING)
                        return (false, err);
                }

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < waitMs)
                {
                    if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING)
                        return (true, 0);
                    Thread.Sleep(200);
                }
                return (QueryServiceStatus(svc, out var finalSt) && finalSt.dwCurrentState == SERVICE_RUNNING, 0);
            }
            catch
            {
                return (false, -1);
            }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static (bool Success, int Win32Error) CreateOrUpdateServiceNative(
            string serviceName,
            string displayName,
            string description,
            string binPath,
            bool autoStart,
            bool delayedAutoStart = false,
            string[]? dependencies = null)
        {
            uint startType = ComputeDesiredStartType(autoStart);
            byte[]? depBytes = BuildDependencyMultiSz(dependencies);

            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
                if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

                for (int attempt = 1; attempt <= 8; attempt++)
                {
                    svc = CreateServiceW(
                        scm,
                        serviceName,
                        displayName,
                        SERVICE_ALL_ACCESS,
                        SERVICE_WIN32_OWN_PROCESS,
                        startType,
                        SERVICE_ERROR_NORMAL,
                        binPath,
                        null,
                        IntPtr.Zero,
                        depBytes,
                        null,
                        null);

                    if (svc != IntPtr.Zero) break;

                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_SERVICE_EXISTS)
                    {
                        svc = OpenServiceW(scm, serviceName, SERVICE_ALL_ACCESS);
                        if (svc != IntPtr.Zero)
                        {
                            if (ChangeServiceConfigW(
                                svc,
                                SERVICE_WIN32_OWN_PROCESS,
                                startType,
                                SERVICE_ERROR_NORMAL,
                                binPath,
                                null,
                                IntPtr.Zero,
                                depBytes,
                                null,
                                null,
                                displayName))
                            {
                                break;
                            }
                            CloseServiceHandle(svc);
                            svc = IntPtr.Zero;
                        }
                    }
                    else if (err == ERROR_SERVICE_MARKED_FOR_DELETE)
                    {
                        Thread.Sleep(450);
                        continue;
                    }

                    return (false, err);
                }

                if (svc == IntPtr.Zero) return (false, ERROR_SERVICE_MARKED_FOR_DELETE);

                ApplyServiceMetadataAndClearRecovery(svc, description, autoStart && delayedAutoStart);
                return (true, 0);
            }
            catch
            {
                return (false, -1);
            }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        public static bool UpdateServiceStartTypeAndClearRecovery(string serviceName, bool autoStart, string? description = null)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return false;
                svc = OpenServiceW(scm, serviceName, SERVICE_CHANGE_CONFIG | SERVICE_START);
                if (svc == IntPtr.Zero) return false;

                uint startType = ComputeDesiredStartType(autoStart);
                bool ok = ChangeServiceConfigW(
                    svc, SERVICE_NO_CHANGE, startType, SERVICE_NO_CHANGE,
                    null, null, IntPtr.Zero, null, null, null, null);
                ApplyServiceMetadataAndClearRecovery(svc, description, delayedAutoStart: false);
                return ok;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
        }

        private static void ApplyServiceMetadataAndClearRecovery(IntPtr svc, string? description, bool delayedAutoStart)
        {
            if (!string.IsNullOrWhiteSpace(description))
            {
                IntPtr descPtr = IntPtr.Zero;
                try
                {
                    var desc = new SERVICE_DESCRIPTION { lpDescription = description };
                    descPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTION>());
                    Marshal.StructureToPtr(desc, descPtr, false);
                    ChangeServiceConfig2W(svc, SERVICE_CONFIG_DESCRIPTION, descPtr);
                }
                catch { }
                finally
                {
                    if (descPtr != IntPtr.Zero)
                    {
                        Marshal.DestroyStructure<SERVICE_DESCRIPTION>(descPtr);
                        Marshal.FreeHGlobal(descPtr);
                    }
                }
            }

            // Explicitly clear aggressive SCM failure-restart actions so manual stops or deleted binaries never respawn forever
            IntPtr failPtr = IntPtr.Zero;
            try
            {
                var fail = new SERVICE_FAILURE_ACTIONS
                {
                    dwResetPeriod = 0,
                    lpRebootMsg = IntPtr.Zero,
                    lpCommand = IntPtr.Zero,
                    cActions = 0,
                    lpsaActions = IntPtr.Zero
                };
                failPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_FAILURE_ACTIONS>());
                Marshal.StructureToPtr(fail, failPtr, false);
                ChangeServiceConfig2W(svc, SERVICE_CONFIG_FAILURE_ACTIONS, failPtr);
            }
            catch { }
            finally
            {
                if (failPtr != IntPtr.Zero) Marshal.FreeHGlobal(failPtr);
            }

            IntPtr delayPtr = IntPtr.Zero;
            try
            {
                var di = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = delayedAutoStart };
                delayPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DELAYED_AUTO_START_INFO>());
                Marshal.StructureToPtr(di, delayPtr, false);
                ChangeServiceConfig2W(svc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, delayPtr);
            }
            catch { }
            finally
            {
                if (delayPtr != IntPtr.Zero) Marshal.FreeHGlobal(delayPtr);
            }
        }

        private static byte[]? BuildDependencyMultiSz(string[]? deps)
        {
            if (deps == null || deps.Length == 0) return null;
            var joined = string.Join("\0", deps.Where(d => !string.IsNullOrWhiteSpace(d))) + "\0\0";
            return System.Text.Encoding.Unicode.GetBytes(joined);
        }

        public static void StopService(string serviceName, int waitMs = 8000)
        {
            var state = QueryServiceState(serviceName);
            if (state == ComponentState.NotInstalled || state == ComponentState.Stopped) return;

            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    svc = OpenServiceW(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
                    if (svc != IntPtr.Zero)
                    {
                        ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    }
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                if (QueryServiceState(serviceName) != ComponentState.Running) break;
                Thread.Sleep(200);
            }
        }

        /// <summary>
        /// Safely stops the WinDivert kernel driver ONLY after our own winws.exe has fully exited
        /// and ONLY when no foreign winws/goodbyedpi process holds an active handle to WinDivert.
        /// Never leaves WinDivert wedged in Unload Pending when another user tool owns it.
        /// </summary>
        public static void ReleaseWinDivertDriverIfUnused(bool ownWinWsStopped)
        {
            if (!ownWinWsStopped) return;
            if (ExternalDpiConflictService.HasForeignWinDivertOwner())
            {
                LogService.Info("[WinDivert] Foreign WinDivert consumer detected — leaving WinDivert driver untouched.");
                return;
            }

            foreach (var drv in ExternalDpiConflictService.WinDivertDriverNames)
            {
                var st = QueryServiceState(drv);
                if (!ShouldStopWinDivertDriver(ownWinWsStopped, hasForeignWinDivertOwner: false, st))
                    continue;

                IntPtr scm = IntPtr.Zero;
                IntPtr svc = IntPtr.Zero;
                try
                {
                    scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                    if (scm == IntPtr.Zero) continue;
                    svc = OpenServiceW(scm, drv, SERVICE_STOP | SERVICE_QUERY_STATUS);
                    if (svc == IntPtr.Zero) continue;

                    if (QueryServiceStatus(svc, out var cur) && cur.dwCurrentState == SERVICE_STOP_PENDING)
                    {
                        // Already unloading; don't hammer it
                        continue;
                    }

                    if (ControlService(svc, SERVICE_CONTROL_STOP, out _))
                    {
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 3000)
                        {
                            if (QueryServiceStatus(svc, out var stNow) && stNow.dwCurrentState == SERVICE_STOPPED)
                            {
                                LogService.Info($"[WinDivert] Cleanly unloaded driver '{drv}' after handle release.");
                                break;
                            }
                            Thread.Sleep(150);
                        }
                    }
                }
                catch { }
                finally
                {
                    if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                    if (scm != IntPtr.Zero) CloseServiceHandle(scm);
                }
            }
        }

        public static void StopAndDeleteService(string serviceName, int waitDeleteMs = 8000)
        {
            var state = QueryServiceState(serviceName);
            if (state == ComponentState.NotInstalled) return;

            StopService(serviceName, waitMs: Math.Min(waitDeleteMs, 8000));

            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    svc = OpenServiceW(scm, serviceName, DELETE);
                    if (svc != IntPtr.Zero)
                    {
                        DeleteService(svc);
                    }
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitDeleteMs)
            {
                if (QueryServiceState(serviceName) == ComponentState.NotInstalled) break;
                Thread.Sleep(200);
            }
        }
    }
}
