package com.ryandpi.android.service

import android.app.AlarmManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.ComponentCallbacks2
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import android.os.SystemClock
import android.service.quicksettings.TileService
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.ryandpi.android.MainActivity
import com.ryandpi.android.R
import com.ryandpi.android.engine.BrazilTunnelMode
import com.ryandpi.android.engine.CiadpiProcessManager
import com.ryandpi.android.engine.DnsMode
import com.ryandpi.android.engine.DohDnsResolver
import com.ryandpi.android.engine.LogRepository
import com.ryandpi.android.engine.RegionPreset
import com.ryandpi.android.engine.RyanDpiSettings
import com.ryandpi.android.engine.RyanDpiSocksGateway
import com.ryandpi.android.engine.SplitTunnelMode
import com.ryandpi.android.engine.UsqueProcessManager
import com.ryandpi.android.engine.VpnProcessIpc
import com.ryandpi.android.engine.VpnStateHolder
import com.ryandpi.android.engine.VpnStatus
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import com.ryandpi.android.vpn.AndroidVpnProfile
import com.ryandpi.android.vpn.SingBoxProcessManager
import com.ryandpi.android.vpn.VpnProfileRepository
import hev.htproxy.TProxyService
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.File
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

class RyanDpiVpnService : VpnService() {

    companion object {
        const val ACTION_START = "com.ryandpi.android.action.START"
        const val ACTION_START_DPI = "com.ryandpi.android.action.START_DPI"
        const val ACTION_START_VPN = "com.ryandpi.android.action.START_VPN"
        const val ACTION_STOP = "com.ryandpi.android.action.STOP"
        const val ACTION_RESTART = "com.ryandpi.android.action.RESTART"
        const val EXTRA_VPN_PROFILE_ID = "com.ryandpi.android.extra.VPN_PROFILE_ID"
        private const val EXTRA_STARTED_AS_FGS = "com.ryandpi.android.extra.STARTED_AS_FGS"

        private const val NOTIFICATION_CHANNEL_ID = "ryandpi_vpn_tunnel"
        private const val NOTIFICATION_ID = 1080
        private const val FOREGROUND_STATS_INTERVAL_MS = 1500L
        private const val BACKGROUND_NOTIF_INTERVAL_MS = 5000L
        private const val HEALTH_WATCHDOG_INTERVAL_MS = 15_000L
        private const val NETWORK_HANDOFF_DEBOUNCE_MS = 600L

        private val DISCORD_PACKAGES = listOf(
            "com.discord",
            "com.discord.phoenix",
            "com.discord.beta",
            "com.discord.alpha",
            "com.discord.canary"
        )
        private val BROWSER_PACKAGES = listOf(
            "com.android.chrome",
            "org.mozilla.firefox",
            "com.brave.browser",
            "com.microsoft.emmx",
            "com.opera.browser",
            "com.opera.gx"
        )

        fun startService(context: Context) {
            RyanDpiSettings.setUserWantsConnected(context, true)
            val intent = Intent(context, RyanDpiVpnService::class.java).setAction(ACTION_START)
            ContextCompat.startForegroundService(context, intent)
        }

        fun startDpiService(context: Context) {
            val cur = RyanDpiSettings.load(context)
            RyanDpiSettings.save(context, cur.copy(activeEngineMode = ActiveTunnelEngineMode.DPI_BYPASS))
            RyanDpiSettings.setUserWantsConnected(context, true)
            val intent = Intent(context, RyanDpiVpnService::class.java).setAction(ACTION_START_DPI)
            ContextCompat.startForegroundService(context, intent)
        }

        fun startVpnService(context: Context, profileId: String) {
            if (profileId.isNotBlank()) {
                VpnProfileRepository.select(context, profileId)
            }
            val cur = RyanDpiSettings.load(context)
            RyanDpiSettings.save(context, cur.copy(activeEngineMode = ActiveTunnelEngineMode.RYAN_VPN))
            RyanDpiSettings.setUserWantsConnected(context, true)
            val intent = Intent(context, RyanDpiVpnService::class.java)
                .setAction(ACTION_START_VPN)
                .putExtra(EXTRA_VPN_PROFILE_ID, profileId)
            ContextCompat.startForegroundService(context, intent)
        }

        fun stopService(context: Context) {
            RyanDpiSettings.setUserWantsConnected(context, false)
            val intent = Intent(context, RyanDpiVpnService::class.java).setAction(ACTION_STOP)
            try {
                context.startService(intent)
            } catch (_: IllegalStateException) {
                // Android 8+ background start restriction: deliver stop cleanly via FGS with immediate stopSelf()
                intent.putExtra(EXTRA_STARTED_AS_FGS, true)
                runCatching { ContextCompat.startForegroundService(context, intent) }
            } catch (_: Exception) {
                // Service not running
            }
        }

        fun restartService(context: Context) {
            RyanDpiSettings.setUserWantsConnected(context, true)
            val intent = Intent(context, RyanDpiVpnService::class.java).setAction(ACTION_RESTART)
            ContextCompat.startForegroundService(context, intent)
        }

        fun formatSpeed(bytesPerSec: Long): String {
            if (bytesPerSec < 1024L) return "$bytesPerSec B/s"
            val kb = bytesPerSec / 1024.0
            if (kb < 1024.0) return String.format(Locale.US, "%.0f KB/s", kb)
            val mb = kb / 1024.0
            return String.format(Locale.US, "%.1f MB/s", mb)
        }

        fun formatCompactBytes(bytes: Long): String {
            if (bytes < 1024L) return "$bytes B"
            val kb = bytes / 1024.0
            if (kb < 1024.0) return String.format(Locale.US, "%.0f KB", kb)
            val mb = kb / 1024.0
            if (mb < 1024.0) return String.format(Locale.US, "%.1f MB", mb)
            return String.format(Locale.US, "%.2f GB", mb / 1024.0)
        }
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lifecycleLock = Any()
    private val recoveringChild = AtomicBoolean(false)
    private val crashRecoveryPolicy = CrashRecoveryPolicy()

    private var ciadpiManager: CiadpiProcessManager? = null
    private var usqueManager: UsqueProcessManager? = null
    private var singBoxManager: SingBoxProcessManager? = null
    private var activeVpnProfile: AndroidVpnProfile? = null
    private var socksGateway: RyanDpiSocksGateway? = null
    private var dohResolver: DohDnsResolver? = null
    private var tunInterface: ParcelFileDescriptor? = null
    private var statsJob: Job? = null
    private var watchdogJob: Job? = null
    private var networkChangeJob: Job? = null
    private var retryStartJob: Job? = null
    private var activeSettings: RyanDpiSettings? = null

    private val screenInteractiveFlow = MutableStateFlow(true)
    private var screenReceiverRegistered: Boolean = false
    private var uiVisibilityReceiverRegistered: Boolean = false
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private val physicalNetworks = ConcurrentHashMap<Long, Network>()
    @Volatile private var activePhysicalHandle: Long = -1L
    @Volatile private var activePhysicalTransport: String = ""
    @Volatile private var activePhysicalLinkSig: String = ""
    private var lastNotifSummary: String = ""
    private var reconnectCount: Int = 0

    private val uiVisibilityReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action == VpnProcessIpc.ACTION_UI_VISIBILITY) {
                val visible = intent.getBooleanExtra(VpnProcessIpc.EXTRA_UI_VISIBLE, false)
                VpnStateHolder.setUiVisible(visible)
                if (visible) {
                    val mem = VpnProcessIpc.readCurrentProcessMemoryMb()
                    val snap = VpnStateHolder.state.value.copy(
                        vpnPssMb = mem.pssMb,
                        vpnRssMb = mem.rssMb,
                        reconnectCount = reconnectCount
                    )
                    VpnProcessIpc.writeAndBroadcastState(this@RyanDpiVpnService, snap, broadcastNow = true)
                }
            }
        }
    }

    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            when (intent?.action) {
                Intent.ACTION_SCREEN_ON -> screenInteractiveFlow.value = true
                Intent.ACTION_SCREEN_OFF -> screenInteractiveFlow.value = false
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        ensureNotificationChannel()
        val pm = getSystemService(PowerManager::class.java)
        screenInteractiveFlow.value = pm?.isInteractive ?: true
        val filter = IntentFilter().apply {
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_SCREEN_OFF)
        }
        ContextCompat.registerReceiver(this, screenReceiver, filter, ContextCompat.RECEIVER_NOT_EXPORTED)
        screenReceiverRegistered = true

        val ipcFilter = IntentFilter(VpnProcessIpc.ACTION_UI_VISIBILITY)
        ContextCompat.registerReceiver(this, uiVisibilityReceiver, ipcFilter, ContextCompat.RECEIVER_NOT_EXPORTED)
        uiVisibilityReceiverRegistered = true

        LogRepository.onLineAppended = { level, ts, msg ->
            VpnProcessIpc.broadcastLogIfUiVisible(this, level, ts, msg)
        }
    }

    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        if (level >= ComponentCallbacks2.TRIM_MEMORY_BACKGROUND) {
            val aggressive = level > ComponentCallbacks2.TRIM_MEMORY_BACKGROUND
            socksGateway?.trimMemory(aggressive)
            dohResolver?.trimMemory(aggressive)
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                RyanDpiSettings.setUserWantsConnected(this, false)
                retryStartJob?.cancel()
                retryStartJob = null
                if (intent.getBooleanExtra(EXTRA_STARTED_AS_FGS, false)) {
                    promoteToForeground(connecting = false)
                }
                serviceScope.launch { stopTunnel(stopSelfService = true) }
            }
            ACTION_RESTART -> {
                RyanDpiSettings.setUserWantsConnected(this, true)
                retryStartJob?.cancel()
                retryStartJob = null
                promoteToForeground(connecting = true)
                serviceScope.launch {
                    stopTunnel(stopSelfService = false)
                    delay(180)
                    startTunnel()
                }
            }
            ACTION_START_DPI -> {
                val cur = RyanDpiSettings.load(this)
                RyanDpiSettings.save(this, cur.copy(activeEngineMode = ActiveTunnelEngineMode.DPI_BYPASS))
                RyanDpiSettings.setUserWantsConnected(this, true)
                retryStartJob?.cancel()
                retryStartJob = null
                promoteToForeground(connecting = true)
                serviceScope.launch {
                    stopTunnel(stopSelfService = false)
                    delay(120)
                    startTunnel()
                }
            }
            ACTION_START_VPN -> {
                val pid = intent.getStringExtra(EXTRA_VPN_PROFILE_ID).orEmpty()
                if (pid.isNotBlank()) VpnProfileRepository.select(this, pid)
                val cur = RyanDpiSettings.load(this)
                RyanDpiSettings.save(this, cur.copy(activeEngineMode = ActiveTunnelEngineMode.RYAN_VPN))
                RyanDpiSettings.setUserWantsConnected(this, true)
                retryStartJob?.cancel()
                retryStartJob = null
                promoteToForeground(connecting = true)
                serviceScope.launch {
                    stopTunnel(stopSelfService = false)
                    delay(120)
                    startTunnel()
                }
            }
            ACTION_START, SERVICE_INTERFACE -> {
                RyanDpiSettings.setUserWantsConnected(this, true)
                retryStartJob?.cancel()
                retryStartJob = null
                promoteToForeground(connecting = true)
                serviceScope.launch { startTunnel() }
            }
            null -> {
                // START_STICKY OS revival after process kill: ONLY reconnect if user actually wanted VPN active!
                if (RyanDpiSettings.getUserWantsConnected(this) && VpnService.prepare(this) == null) {
                    LogRepository.info("Android restarted :vpn service (START_STICKY) — restoring tunnel seamlessly.")
                    promoteToForeground(connecting = true)
                    serviceScope.launch { startTunnel() }
                } else {
                    stopForegroundCompat()
                    stopSelf()
                }
            }
        }
        return START_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        val settings = RyanDpiSettings.load(this)
        if (RyanDpiSettings.getUserWantsConnected(this) && settings.permanentAlwaysOn) {
            LogRepository.info("App swiped from Recents — Permanent Always-On keeping RyanPrivacy active!")
            schedulePermanentRevive(delayMs = 1500L)
        }
        super.onTaskRemoved(rootIntent)
    }

    override fun onRevoke() {
        LogRepository.warn("VPN permission revoked by system or another VPN app.")
        RyanDpiSettings.setUserWantsConnected(this, false)
        retryStartJob?.cancel()
        retryStartJob = null
        serviceScope.launch { stopTunnel(stopSelfService = true) }
        super.onRevoke()
    }

    override fun onDestroy() {
        val shouldRevive = RyanDpiSettings.getUserWantsConnected(this)
        unregisterNetworkWatcher()
        if (screenReceiverRegistered) {
            runCatching { unregisterReceiver(screenReceiver) }
            screenReceiverRegistered = false
        }
        if (uiVisibilityReceiverRegistered) {
            runCatching { unregisterReceiver(uiVisibilityReceiver) }
            uiVisibilityReceiverRegistered = false
        }
        LogRepository.onLineAppended = null
        stopTunnelSync()
        serviceScope.cancel()
        if (shouldRevive && VpnService.prepare(this) == null) {
            LogRepository.warn("Service destroyed unexpectedly by OS while active — scheduling automatic revive.")
            schedulePermanentRevive(delayMs = 2000L)
        }
        super.onDestroy()
    }

    private fun schedulePermanentRevive(delayMs: Long) {
        // Cross-process atomic rate-limit (max 5 attempts per 2 min) so OEM restrictions never drain battery
        if (!RyanDpiSettings.checkAndRecordReviveAttempt(this, maxAttempts = 5, windowMs = 120_000L)) {
            LogRepository.warn("Automatic revive throttled (5 attempts in 2 min); waiting for user or network/boot.")
            return
        }

        runCatching {
            val reviveIntent = Intent(this, BootReceiver::class.java).setAction(BootReceiver.ACTION_REVIVE)
            val pi = PendingIntent.getBroadcast(
                this,
                3080,
                reviveIntent,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            val am = getSystemService(AlarmManager::class.java)
            val triggerAt = SystemClock.elapsedRealtime() + delayMs
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                am?.setAndAllowWhileIdle(AlarmManager.ELAPSED_REALTIME_WAKEUP, triggerAt, pi)
            } else {
                am?.set(AlarmManager.ELAPSED_REALTIME_WAKEUP, triggerAt, pi)
            }
        }
    }

    private fun failStartupAndStop(err: String, engineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS) {
        val isFatal = CrashRecoveryPolicy.isFatalStartupError(err) || VpnService.prepare(this) != null
        val userWants = RyanDpiSettings.getUserWantsConnected(this)

        if (!isFatal && userWants) {
            val backoffMs = crashRecoveryPolicy.recordFailureAndNextBackoffMs(SystemClock.elapsedRealtime())
            LogRepository.warn("Transient startup issue: $err — retrying automatically in ${backoffMs}ms (keeping VPN alive).")
            stopTunnelLocked()
            val cfg = activeSettings ?: RyanDpiSettings.load(this)
            VpnStateHolder.setConnecting(
                cfg.dnsMode,
                cfg.bypassProfile,
                engineMode = engineMode,
                vpnProfileName = activeVpnProfile?.displayName.orEmpty()
            )
            VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
            promoteToForeground(connecting = true, settings = cfg, statusOverride = "Retrying engine in ${backoffMs / 1000.0}s...")
            retryStartJob?.cancel()
            retryStartJob = serviceScope.launch {
                delay(backoffMs)
                if (RyanDpiSettings.getUserWantsConnected(this@RyanDpiVpnService)) {
                    startTunnel()
                }
            }
            return
        }

        // Fatal config/binary/permission error: clear userWantsConnected so we never loop
        RyanDpiSettings.setUserWantsConnected(this, false)
        LogRepository.error(err)
        stopTunnelLocked()
        VpnStateHolder.setError(err, engineMode = engineMode)
        VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
        refreshQuickTile()
        stopForegroundCompat()
        stopSelf()
    }

    private fun startTunnel() {
        synchronized(lifecycleLock) {
            if (tunInterface != null && VpnStateHolder.state.value.status == VpnStatus.CONNECTED) {
                return
            }
            stopTunnelLocked()

            val settings = RyanDpiSettings.load(this)
            activeSettings = settings
            val isRyanVpn = settings.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN
            val selectedVpnProfile = if (isRyanVpn) {
                val store = VpnProfileRepository.load(this)
                store.profiles.firstOrNull { it.id == store.selectedProfileId } ?: store.profiles.firstOrNull()
            } else null
            activeVpnProfile = selectedVpnProfile

            VpnStateHolder.setConnecting(
                settings.dnsMode,
                settings.bypassProfile,
                engineMode = settings.activeEngineMode,
                vpnProfileName = selectedVpnProfile?.displayName.orEmpty()
            )
            VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
            refreshQuickTile()

            var socksHost = "127.0.0.1"
            var socksPort = RyanDpiSettings.GATEWAY_PORT
            var socksUser: String? = null
            var socksPass: String? = null

            if (isRyanVpn) {
                if (selectedVpnProfile == null) {
                    failStartupAndStop(
                        "No RyanVPN profile selected. Import a WireGuard/AmneziaWG .conf, vless://, or hysteria2:// profile first.",
                        engineMode = ActiveTunnelEngineMode.RYAN_VPN
                    )
                    return
                }
                val sbMgr = SingBoxProcessManager(this)
                val sbRes = sbMgr.start(
                    selectedVpnProfile,
                    RyanDpiSettings.SINGBOX_SOCKS_PORT
                ) {
                    handleChildProcessCrash("sing-box")
                }
                if (sbRes.isFailure) {
                    failStartupAndStop(
                        sbRes.exceptionOrNull()?.message ?: "Failed to start RyanVPN sing-box engine.",
                        engineMode = ActiveTunnelEngineMode.RYAN_VPN
                    )
                    return
                }
                singBoxManager = sbMgr
                socksHost = "127.0.0.1"
                socksPort = RyanDpiSettings.SINGBOX_SOCKS_PORT
            } else if (settings.region == RegionPreset.BRAZIL) {
                if (settings.brazilTunnel == BrazilTunnelMode.CUSTOM_SOCKS5) {
                    val parsed = RyanDpiSettings.parseSocksEndpoint(settings.customSocksEndpoint)
                    if (parsed == null) {
                        failStartupAndStop("Invalid Custom SOCKS5 endpoint. Enter host:port in Settings (e.g. 1.2.3.4:1080).")
                        return
                    }
                    socksHost = parsed.host
                    socksPort = parsed.port
                    socksUser = settings.customSocksUsername.takeIf { it.isNotBlank() }
                    socksPass = settings.customSocksPassword
                } else {
                    val uMgr = UsqueProcessManager(this)
                    val res = uMgr.start(RyanDpiSettings.USQUE_SOCKS_PORT) {
                        handleChildProcessCrash("WARP MASQUE")
                    }
                    if (res.isFailure) {
                        failStartupAndStop(res.exceptionOrNull()?.message ?: "Failed to start Brazil WARP MASQUE engine.")
                        return
                    }
                    usqueManager = uMgr
                    socksHost = "127.0.0.1"
                    socksPort = RyanDpiSettings.USQUE_SOCKS_PORT
                }
            } else {
                // Global / Turkey / Russia: local zero-speed-loss ciadpi DPI engine + optional Encrypted DoH
                val ciadpiPort = settings.activeCiadpiPort()
                val manager = CiadpiProcessManager(this)
                val startResult = manager.start(settings, ciadpiPort) {
                    handleChildProcessCrash("ciadpi")
                }
                if (startResult.isFailure) {
                    failStartupAndStop(startResult.exceptionOrNull()?.message ?: "Failed to start local DPI engine.")
                    return
                }
                ciadpiManager = manager

                if (settings.dnsMode == DnsMode.ENCRYPTED_DOH) {
                    try {
                        val resolver = DohDnsResolver(
                            endpoints = settings.orderedDohEndpoints(),
                            fallbackSocksPort = ciadpiPort,
                            suppressAaaa = !settings.ipv6Enabled
                        )
                        val gateway = RyanDpiSocksGateway(
                            listenPort = RyanDpiSettings.GATEWAY_PORT,
                            upstreamCiadpiPort = ciadpiPort,
                            dohResolver = resolver
                        )
                        gateway.start()
                        dohResolver = resolver
                        socksGateway = gateway
                    } catch (e: Exception) {
                        failStartupAndStop("Encrypted DoH gateway failed to start: ${e.message}")
                        return
                    }
                }
            }

            // Build Android local VpnService TUN (with LAN/multicast exclusions so Wi-Fi never breaks)
            val tun = try {
                buildTunInterface(settings)
            } catch (e: Exception) {
                failStartupAndStop("Failed to create Android VPN tunnel: ${e.message}")
                return
            }

            if (tun == null) {
                failStartupAndStop("VPN permission not granted. Open RyanPrivacy and tap Connect to approve.")
                return
            }
            tunInterface = tun

            // Bind VPN explicitly to the best active physical network (Wi-Fi / 5G) immediately
            val initialPhysical = applyBestUnderlyingNetwork()

            val configFile = File(cacheDir, "ryandpi-tproxy.yml")
            try {
                configFile.writeText(
                    TProxyConfigBuilder.buildYaml(settings, socksHost, socksPort, socksUser, socksPass),
                    Charsets.UTF_8
                )
                TProxyService.TProxyStartService(configFile.absolutePath, tun.fd)
            } catch (e: Throwable) {
                failStartupAndStop("Failed to start native TUN tunnel: ${e.message}")
                return
            }

            crashRecoveryPolicy.reset()
            val cm = getSystemService(ConnectivityManager::class.java)
            val netLabel = if (cm != null && initialPhysical != null) {
                describeTransport(cm.getNetworkCapabilities(initialPhysical))
            } else {
                detectCurrentNetworkLabel()
            }
            lastNotifSummary = ""
            val mem = VpnProcessIpc.readCurrentProcessMemoryMb()
            VpnStateHolder.setConnected(
                settings.dnsMode,
                settings.bypassProfile,
                netLabel,
                reconnectCount = reconnectCount,
                vpnPssMb = mem.pssMb,
                vpnRssMb = mem.rssMb,
                engineMode = settings.activeEngineMode,
                vpnProfileName = selectedVpnProfile?.let { "${it.flagEmoji} ${it.displayName} [${it.protocol.shortTag}]" }.orEmpty()
            )
            VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
            promoteToForeground(connecting = false, settings = settings)
            refreshQuickTile()
            registerNetworkWatcher()

            val modeLabel = when {
                isRyanVpn && selectedVpnProfile != null ->
                    "RyanVPN [${selectedVpnProfile.protocol.shortTag}] ${selectedVpnProfile.displayName} (sing-box MTU=1280)"
                settings.region == RegionPreset.BRAZIL ->
                    "Brazil Discord-Only Split-Tunnel ($socksHost:$socksPort — Games 0ms Direct)"
                settings.splitTunnelMode == SplitTunnelMode.ONLY_SELECTED && settings.selectedOnlyPackages.isNotEmpty() ->
                    "${settings.region.name} Only-Selected (${settings.selectedOnlyPackages.size} apps)"
                else -> "${settings.region.name} DPI Bypass (${settings.bypassProfile.name})"
            }
            LogRepository.info("RyanPrivacy active! Mode: $modeLabel${if (settings.permanentAlwaysOn) " [Permanent Always-On]" else ""}")

            startScreenAwareStatsLoop()
            startHealthWatchdogLoop()
        }
    }

    private fun handleChildProcessCrash(engineName: String) {
        if (!recoveringChild.compareAndSet(false, true)) return
        serviceScope.launch {
            try {
                while (
                    isActive &&
                    VpnStateHolder.state.value.status == VpnStatus.CONNECTED &&
                    RyanDpiSettings.getUserWantsConnected(this@RyanDpiVpnService)
                ) {
                    val backoffMs = crashRecoveryPolicy.recordFailureAndNextBackoffMs(SystemClock.elapsedRealtime())
                    val attempt = crashRecoveryPolicy.getConsecutiveFailures()
                    LogRepository.warn("$engineName exited unexpectedly — keeping VPN alive, recovery attempt #$attempt in ${backoffMs}ms...")
                    val cfg = activeSettings ?: RyanDpiSettings.load(this@RyanDpiVpnService)
                    updateNotificationStatus(cfg, "Reconnecting $engineName...")

                    delay(backoffMs)

                    if (!isActive ||
                        VpnStateHolder.state.value.status != VpnStatus.CONNECTED ||
                        !RyanDpiSettings.getUserWantsConnected(this@RyanDpiVpnService)
                    ) {
                        return@launch
                    }

                    val ok = synchronized(lifecycleLock) {
                        if (VpnStateHolder.state.value.status != VpnStatus.CONNECTED) return@synchronized false
                        restartActiveChildEngineLocked(engineName, cfg)
                    }
                    if (ok) {
                        reconnectCount++
                        LogRepository.info("$engineName recovered seamlessly without dropping VPN (reconnect #$reconnectCount)!")
                        updateNotificationStatus(cfg, null)
                        VpnProcessIpc.writeAndBroadcastState(
                            this@RyanDpiVpnService,
                            VpnStateHolder.state.value.copy(reconnectCount = reconnectCount),
                            broadcastNow = true
                        )
                        return@launch
                    }
                }
            } finally {
                recoveringChild.set(false)
            }
        }
    }

    private fun restartActiveChildEngineLocked(engineName: String, settings: RyanDpiSettings): Boolean {
        return when (engineName) {
            "sing-box" -> {
                val sbMgr = singBoxManager ?: return false
                val prof = activeVpnProfile ?: return false
                sbMgr.start(prof, RyanDpiSettings.SINGBOX_SOCKS_PORT) {
                    handleChildProcessCrash("sing-box")
                }.isSuccess
            }
            "WARP MASQUE" -> {
                val uMgr = usqueManager ?: return false
                uMgr.start(RyanDpiSettings.USQUE_SOCKS_PORT) {
                    handleChildProcessCrash("WARP MASQUE")
                }.isSuccess
            }
            else -> {
                val cMgr = ciadpiManager ?: return false
                val ok = cMgr.start(settings, settings.activeCiadpiPort()) {
                    handleChildProcessCrash("ciadpi")
                }.isSuccess
                if (ok && settings.dnsMode == DnsMode.ENCRYPTED_DOH && socksGateway?.isHealthy() == false) {
                    rebuildSocksGatewayLocked(settings)
                }
                ok
            }
        }
    }

    private fun rebuildSocksGatewayLocked(settings: RyanDpiSettings) {
        runCatching { socksGateway?.stop() }
        socksGateway = null
        dohResolver = null
        runCatching {
            val ciadpiPort = settings.activeCiadpiPort()
            val resolver = DohDnsResolver(
                endpoints = settings.orderedDohEndpoints(),
                fallbackSocksPort = ciadpiPort,
                suppressAaaa = !settings.ipv6Enabled
            )
            val gateway = RyanDpiSocksGateway(
                listenPort = RyanDpiSettings.GATEWAY_PORT,
                upstreamCiadpiPort = ciadpiPort,
                dohResolver = resolver
            )
            gateway.start()
            dohResolver = resolver
            socksGateway = gateway
            LogRepository.info("Rebuilt NIO DoH SOCKS5 Gateway seamlessly without dropping VPN.")
        }.onFailure { err ->
            LogRepository.warn("Failed to rebuild SOCKS5 Gateway: ${err.message}")
        }
    }

    private fun describeTransport(caps: NetworkCapabilities?): String {
        if (caps == null) return ""
        return when {
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> "Ethernet"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> "Wi-Fi"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> "5G/4G"
            else -> ""
        }
    }

    private fun buildLinkSignature(cm: ConnectivityManager, network: Network): String {
        return runCatching {
            val lp = cm.getLinkProperties(network) ?: return ""
            val ips = lp.linkAddresses
                .mapNotNull { it.address?.hostAddress?.substringBefore('%') }
                .filter { !it.startsWith("fe80", ignoreCase = true) }
                .sorted()
            val iface = lp.interfaceName.orEmpty()
            "$iface:${ips.joinToString(",")}"
        }.getOrDefault("")
    }

    private fun selectBestPhysicalNetwork(cm: ConnectivityManager): Network? {
        val candidates = ArrayList<Network>()
        if (physicalNetworks.isNotEmpty()) {
            candidates.addAll(physicalNetworks.values)
        } else {
            @Suppress("DEPRECATION")
            runCatching {
                for (n in cm.allNetworks) {
                    val c = cm.getNetworkCapabilities(n) ?: continue
                    if (c.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                        c.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                    ) {
                        candidates.add(n)
                    }
                }
            }
        }
        var best: Network? = null
        var bestScore = Int.MIN_VALUE
        for (n in candidates) {
            val caps = runCatching { cm.getNetworkCapabilities(n) }.getOrNull() ?: continue
            if (!caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) ||
                !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            ) continue
            var score = 0
            if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)) score += 100
            if (caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) score += 30
            else if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) score += 20
            else if (caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) score += 10
            if (score > bestScore) {
                bestScore = score
                best = n
            }
        }
        return best
    }

    private fun applyBestUnderlyingNetwork(): Network? {
        val cm = getSystemService(ConnectivityManager::class.java) ?: return null
        val best = selectBestPhysicalNetwork(cm)
        runCatching {
            if (best != null) {
                setUnderlyingNetworks(arrayOf(best))
                activePhysicalHandle = best.networkHandle
                activePhysicalTransport = describeTransport(cm.getNetworkCapabilities(best))
                activePhysicalLinkSig = buildLinkSignature(cm, best)
            } else {
                setUnderlyingNetworks(null)
            }
        }
        return best
    }

    private fun detectCurrentNetworkLabel(): String {
        return runCatching {
            val cm = getSystemService(ConnectivityManager::class.java) ?: return ""
            val best = selectBestPhysicalNetwork(cm)
            if (best != null) {
                describeTransport(cm.getNetworkCapabilities(best))
            } else {
                describeTransport(cm.getNetworkCapabilities(cm.activeNetwork))
            }
        }.getOrDefault("")
    }

    private fun registerNetworkWatcher() {
        unregisterNetworkWatcher()
        runCatching {
            val cm = getSystemService(ConnectivityManager::class.java) ?: return
            physicalNetworks.clear()
            val req = NetworkRequest.Builder()
                .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                .build()

            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    physicalNetworks[network.networkHandle] = network
                    schedulePhysicalNetworkReconcile()
                }

                override fun onLost(network: Network) {
                    physicalNetworks.remove(network.networkHandle)
                    schedulePhysicalNetworkReconcile()
                }

                override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                    if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                        caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                    ) {
                        physicalNetworks[network.networkHandle] = network
                        if (network.networkHandle == activePhysicalHandle) {
                            val label = describeTransport(caps)
                            if (label.isNotEmpty() && label != activePhysicalTransport) {
                                schedulePhysicalNetworkReconcile()
                            }
                        } else if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)) {
                            schedulePhysicalNetworkReconcile()
                        }
                    }
                }

                override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                    if (network.networkHandle == activePhysicalHandle) {
                        val nextSig = buildLinkSignature(cm, network)
                        if (nextSig.isNotEmpty() && nextSig != activePhysicalLinkSig) {
                            schedulePhysicalNetworkReconcile()
                        }
                    }
                }
            }
            cm.registerNetworkCallback(req, cb)
            networkCallback = cb
        }
    }

    private fun schedulePhysicalNetworkReconcile() {
        networkChangeJob?.cancel()
        networkChangeJob = serviceScope.launch {
            delay(NETWORK_HANDOFF_DEBOUNCE_MS)
            if (VpnStateHolder.state.value.status != VpnStatus.CONNECTED) return@launch
            val cm = getSystemService(ConnectivityManager::class.java) ?: return@launch
            val best = selectBestPhysicalNetwork(cm)

            if (best == null) {
                // Temporarily offline (e.g. toggling Wi-Fi / airplane / tunnel): keep VPN alive and wait cleanly
                activePhysicalHandle = -2L
                activePhysicalLinkSig = ""
                runCatching { setUnderlyingNetworks(null) }
                VpnStateHolder.updateNetworkLabel("Offline (waiting)")
                VpnProcessIpc.writeAndBroadcastState(this@RyanDpiVpnService, VpnStateHolder.state.value, broadcastNow = true)
                return@launch
            }

            val newHandle = best.networkHandle
            val newTransport = describeTransport(cm.getNetworkCapabilities(best))
            val newLinkSig = buildLinkSignature(cm, best)
            val prevHandle = activePhysicalHandle
            val prevTransport = activePhysicalTransport
            val prevLinkSig = activePhysicalLinkSig

            // Always pin VPN underlying network to the best validated physical network
            runCatching { setUnderlyingNetworks(arrayOf(best)) }
            activePhysicalHandle = newHandle
            activePhysicalTransport = newTransport
            activePhysicalLinkSig = newLinkSig

            if (newTransport.isNotEmpty()) {
                VpnStateHolder.updateNetworkLabel(newTransport)
            }

            val wasOffline = prevHandle == -2L
            val handleChanged = prevHandle > 0L && newHandle != prevHandle
            val linkChanged = prevLinkSig.isNotEmpty() && newLinkSig.isNotEmpty() && newLinkSig != prevLinkSig
            val transportChanged = prevTransport.isNotEmpty() && newTransport.isNotEmpty() && newTransport != prevTransport

            if (wasOffline || handleChanged || linkChanged) {
                LogRepository.info("Physical network handoff ($prevTransport -> $newTransport) — flushing dead sockets & refreshing engine without dropping VPN.")
                val gw = socksGateway
                if (gw != null) {
                    gw.onNetworkChanged()
                } else {
                    dohResolver?.onNetworkChanged()
                }

                val cfg = activeSettings ?: RyanDpiSettings.load(this@RyanDpiVpnService)
                synchronized(lifecycleLock) {
                    if (VpnStateHolder.state.value.status != VpnStatus.CONNECTED) return@synchronized
                    when {
                        cfg.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN -> {
                            // Rebind WireGuard / VLESS / Hysteria2 UDP/TCP sockets to the new interface
                            val ok = restartActiveChildEngineLocked("sing-box", cfg)
                            if (ok) reconnectCount++
                        }
                        cfg.region == RegionPreset.BRAZIL && cfg.brazilTunnel == BrazilTunnelMode.BUILTIN_WARP_MASQUE -> {
                            // Rebind WARP MASQUE QUIC/UDP socket to the new interface
                            val ok = restartActiveChildEngineLocked("WARP MASQUE", cfg)
                            if (ok) reconnectCount++
                        }
                        else -> {
                            // On Wi-Fi <-> Cellular transport change or stale engine: refresh ciadpi to clear old ISP's 24h strategy cache!
                            val unhealthy = ciadpiManager?.isHealthy(cfg.activeCiadpiPort()) != true
                            if (transportChanged || wasOffline || unhealthy) {
                                val ok = restartActiveChildEngineLocked("ciadpi", cfg)
                                if (ok) reconnectCount++
                            }
                            if (cfg.dnsMode == DnsMode.ENCRYPTED_DOH && socksGateway?.isHealthy() == false) {
                                rebuildSocksGatewayLocked(cfg)
                            }
                        }
                    }
                }
                updateNotificationStatus(cfg, null)
                VpnProcessIpc.writeAndBroadcastState(
                    this@RyanDpiVpnService,
                    VpnStateHolder.state.value.copy(reconnectCount = reconnectCount),
                    broadcastNow = true
                )
            }
        }
    }

    private fun unregisterNetworkWatcher() {
        networkChangeJob?.cancel()
        networkChangeJob = null
        physicalNetworks.clear()
        activePhysicalHandle = -1L
        activePhysicalTransport = ""
        activePhysicalLinkSig = ""
        val cb = networkCallback ?: return
        networkCallback = null
        runCatching {
            getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(cb)
        }
    }

    /**
     * Zero-battery-drain screen-aware health watchdog:
     * - Completely suspended while screen is OFF (0 CPU wakeups).
     * - While screen is ON, checks every 15s that ciadpi/sing-box/usque & NIO SOCKS5 gateway are alive
     *   and accepting loopback connections; auto-recovers any silently wedged component without dropping the VPN icon!
     */
    private fun startHealthWatchdogLoop() {
        watchdogJob?.cancel()
        watchdogJob = serviceScope.launch {
            while (isActive && VpnStateHolder.state.value.status == VpnStatus.CONNECTED) {
                if (!screenInteractiveFlow.value) {
                    screenInteractiveFlow.first { it }
                    continue
                }
                delay(HEALTH_WATCHDOG_INTERVAL_MS)
                if (!isActive || !screenInteractiveFlow.value) continue
                if (VpnStateHolder.state.value.status != VpnStatus.CONNECTED) break
                if (recoveringChild.get()) continue

                val cfg = activeSettings ?: continue
                var allHealthy = true

                when {
                    cfg.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN -> {
                        if (singBoxManager?.isHealthy(RyanDpiSettings.SINGBOX_SOCKS_PORT) != true) {
                            allHealthy = false
                            LogRepository.warn("Watchdog detected stalled sing-box engine — recovering seamlessly.")
                            handleChildProcessCrash("sing-box")
                        }
                    }
                    cfg.region == RegionPreset.BRAZIL && cfg.brazilTunnel == BrazilTunnelMode.BUILTIN_WARP_MASQUE -> {
                        if (usqueManager?.isHealthy(RyanDpiSettings.USQUE_SOCKS_PORT) != true) {
                            allHealthy = false
                            LogRepository.warn("Watchdog detected stalled WARP MASQUE engine — recovering seamlessly.")
                            handleChildProcessCrash("WARP MASQUE")
                        }
                    }
                    cfg.region != RegionPreset.BRAZIL -> {
                        if (ciadpiManager?.isHealthy(cfg.activeCiadpiPort()) != true) {
                            allHealthy = false
                            LogRepository.warn("Watchdog detected stalled ciadpi engine — recovering seamlessly.")
                            handleChildProcessCrash("ciadpi")
                        } else if (cfg.dnsMode == DnsMode.ENCRYPTED_DOH && socksGateway?.isHealthy() == false) {
                            allHealthy = false
                            LogRepository.warn("Watchdog detected stalled DoH SOCKS5 gateway — rebuilding in place.")
                            synchronized(lifecycleLock) {
                                if (VpnStateHolder.state.value.status == VpnStatus.CONNECTED) {
                                    rebuildSocksGatewayLocked(cfg)
                                }
                            }
                        }
                    }
                }

                if (allHealthy) {
                    crashRecoveryPolicy.recordHealthy(SystemClock.elapsedRealtime())
                }
            }
        }
    }

    private fun buildTunInterface(settings: RyanDpiSettings): ParcelFileDescriptor? {
        val openAppIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val isRyanVpn = settings.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN
        val effectiveMtu = if (isRyanVpn) RyanDpiSettings.VPN_TUN_MTU else RyanDpiSettings.TUN_MTU

        val builder = Builder()
            .setSession("RyanPrivacy")
            .setConfigureIntent(openAppIntent)
            .setMtu(effectiveMtu)
            .addAddress(RyanDpiSettings.VIRTUAL_TUN_IPV4, 32)

        // Route ALL public IPv4 through tun0 while bypassing local Wi-Fi LAN / link-local / mDNS / broadcast!
        // Preserves 10.10.10.0/30 so virtual Encrypted DoH DNS (10.10.10.2) always enters tun0.
        val includeVirtualDns = !isRyanVpn &&
            settings.region != RegionPreset.BRAZIL &&
            settings.dnsMode == DnsMode.ENCRYPTED_DOH
        for (route in VpnRoutePlanner.computePublicIpv4Routes(includeVirtualDnsSubnet = includeVirtualDns)) {
            builder.addRoute(route.address, route.prefixLength)
        }

        if (settings.ipv6Enabled && !isRyanVpn && settings.region != RegionPreset.BRAZIL) {
            builder.addAddress(RyanDpiSettings.VIRTUAL_TUN_IPV6, 128)
            val v6 = VpnRoutePlanner.GLOBAL_UNICAST_IPV6_ROUTE
            builder.addRoute(v6.address, v6.prefixLength)
        }

        if (isRyanVpn || settings.region == RegionPreset.BRAZIL) {
            builder.addDnsServer("1.1.1.1")
            builder.addDnsServer("8.8.8.8")
        } else if (settings.dnsMode == DnsMode.ENCRYPTED_DOH) {
            builder.addDnsServer(RyanDpiSettings.VIRTUAL_DNS_IPV4)
        } else {
            builder.addDnsServer(settings.dohProvider.plainIp)
            val secondary = if (settings.dohProvider.plainIp == "1.1.1.1") "8.8.8.8" else "1.1.1.1"
            builder.addDnsServer(secondary)
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            builder.setMetered(false)
        }

        if (!isRyanVpn && settings.region == RegionPreset.BRAZIL) {
            // Brazil ANPD Mode: ONLY route Discord (+ optional browsers) through the Geo-Unblock tunnel!
            val targets = mutableListOf<String>()
            targets.addAll(DISCORD_PACKAGES)
            if (settings.brazilIncludeBrowsers) {
                targets.addAll(BROWSER_PACKAGES)
            }
            var addedAny = false
            for (pkg in targets) {
                if (isPackageInstalled(pkg)) {
                    runCatching {
                        builder.addAllowedApplication(pkg)
                        addedAny = true
                    }
                }
            }
            if (!addedAny) {
                LogRepository.warn("Discord app not detected yet; falling back to standard tunnel exclusion.")
                runCatching { builder.addDisallowedApplication(packageName) }
            }
        } else if (settings.splitTunnelMode == SplitTunnelMode.ONLY_SELECTED && settings.selectedOnlyPackages.isNotEmpty()) {
            // Ultra-Low Battery / 0ms Gaming Mode: ONLY route user-selected apps!
            var addedAny = false
            for (pkg in settings.selectedOnlyPackages) {
                if (pkg.isNotBlank() && pkg != packageName && isPackageInstalled(pkg)) {
                    runCatching {
                        builder.addAllowedApplication(pkg)
                        addedAny = true
                    }
                }
            }
            if (!addedAny) {
                runCatching { builder.addDisallowedApplication(packageName) }
            }
        } else {
            // MANDATORY: Exclude RyanDPI itself so ciadpi & DoH sockets never loop back into the TUN!
            runCatching { builder.addDisallowedApplication(packageName) }
            for (pkg in settings.excludedPackages) {
                if (pkg.isNotBlank() && pkg != packageName) {
                    runCatching { builder.addDisallowedApplication(pkg) }
                }
            }
        }

        return builder.establish()
    }

    private fun isPackageInstalled(pkg: String): Boolean {
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                packageManager.getPackageInfo(pkg, PackageManager.PackageInfoFlags.of(0))
            } else {
                @Suppress("DEPRECATION")
                packageManager.getPackageInfo(pkg, 0)
            }
            true
        } catch (_: Exception) {
            false
        }
    }

    /**
     * Zero-wakeups UI-aware & screen-aware live stats sampler (v3.2.1):
     * - When screen is OFF, OR when RyanDPI UI is in background and live traffic notification is OFF:
     *   suspends completely (0 CPU wakeups, 0 JNI calls, 0 SystemUI Binder IPCs!).
     * - When RyanDPI UI is open on-screen: updates live sparkline & speeds every 1.5s.
     * - When RyanDPI UI is in background AND user opted into live traffic notification:
     *   throttles NotificationManager.notify() to max once every 5s (preventing SystemUI jank).
     */
    private fun startScreenAwareStatsLoop() {
        statsJob?.cancel()
        statsJob = serviceScope.launch {
            var prevTx = 0L
            var prevRx = 0L
            var prevTimeMs = SystemClock.elapsedRealtime()
            var lastNotifAtMs = 0L
            val notifManager = getSystemService(NotificationManager::class.java)

            while (isActive && VpnStateHolder.state.value.status == VpnStatus.CONNECTED) {
                val cfgNow = activeSettings
                val needNotif = cfgNow?.showLiveTrafficNotification == true
                val uiVisibleNow = VpnStateHolder.uiVisible.value
                val screenOnNow = screenInteractiveFlow.value

                if (!screenOnNow || (!uiVisibleNow && !needNotif)) {
                    // Race-free StateFlow sleep: ZERO wakeups until screen is ON and either UI opens or live notif is needed
                    combine(screenInteractiveFlow, VpnStateHolder.uiVisible) { screenOn, uiVis ->
                        screenOn && (uiVis || (activeSettings?.showLiveTrafficNotification == true))
                    }.first { it }
                    prevTimeMs = SystemClock.elapsedRealtime()
                    val snap = runCatching { TProxyService.TProxyGetStats() }.getOrNull()
                    if (snap != null && snap.size >= 4) {
                        prevTx = snap[1]
                        prevRx = snap[3]
                    }
                    continue
                }

                val intervalMs = if (uiVisibleNow) FOREGROUND_STATS_INTERVAL_MS else BACKGROUND_NOTIF_INTERVAL_MS
                delay(intervalMs)
                if (!screenInteractiveFlow.value || VpnStateHolder.state.value.status != VpnStatus.CONNECTED) continue

                val uiStillVisible = VpnStateHolder.uiVisible.value
                val cfg = activeSettings ?: continue
                if (!uiStillVisible && !cfg.showLiveTrafficNotification) continue

                val nowMs = SystemClock.elapsedRealtime()
                val elapsedMs = (nowMs - prevTimeMs).coerceAtLeast(250L)
                prevTimeMs = nowMs

                val stats = runCatching { TProxyService.TProxyGetStats() }.getOrNull()
                val txBytes = if (stats != null && stats.size >= 4) stats[1] else prevTx
                val rxBytes = if (stats != null && stats.size >= 4) stats[3] else prevRx
                val txSpeed = ((txBytes - prevTx).coerceAtLeast(0L) * 1000L) / elapsedMs
                val rxSpeed = ((rxBytes - prevRx).coerceAtLeast(0L) * 1000L) / elapsedMs
                prevTx = txBytes
                prevRx = rxBytes

                val dnsQ = dohResolver?.getTotalQueries() ?: 0L
                val dnsH = dohResolver?.getCacheHits() ?: 0L

                // Only push StateFlow/sparkline & IPC updates when the RyanPrivacy UI is actually visible
                if (uiStillVisible) {
                    val mem = VpnProcessIpc.readCurrentProcessMemoryMb()
                    VpnStateHolder.updateStats(
                        txBytes, rxBytes, txSpeed, rxSpeed, dnsQ, dnsH,
                        vpnPssMb = mem.pssMb,
                        vpnRssMb = mem.rssMb,
                        reconnectCount = reconnectCount
                    )
                    VpnProcessIpc.writeAndBroadcastState(this@RyanDpiVpnService, VpnStateHolder.state.value, broadcastNow = true)
                }

                // Throttle SystemUI notification updates to >= 5s so StatusBar/NotificationShade never lags
                if (cfg.showLiveTrafficNotification && notifManager != null && (nowMs - lastNotifAtMs) >= BACKGROUND_NOTIF_INTERVAL_MS) {
                    val summaryKey = "${formatSpeed(rxSpeed)}|${formatSpeed(txSpeed)}|${formatCompactBytes(rxBytes)}|${formatCompactBytes(txBytes)}|$dnsQ"
                    if (summaryKey != lastNotifSummary) {
                        lastNotifSummary = summaryKey
                        lastNotifAtMs = nowMs
                        val notif = buildNotification(
                            connecting = false,
                            settings = cfg,
                            rxSpeed = rxSpeed,
                            txSpeed = txSpeed,
                            rxTotal = rxBytes,
                            txTotal = txBytes,
                            dnsQueries = dnsQ,
                            dnsCacheHits = dnsH
                        )
                        runCatching { notifManager.notify(NOTIFICATION_ID, notif) }
                    }
                }
            }
        }
    }

    private fun stopTunnel(stopSelfService: Boolean) {
        synchronized(lifecycleLock) {
            unregisterNetworkWatcher()
            stopTunnelLocked()
            VpnStateHolder.setDisconnected()
            VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
            refreshQuickTile()
            LogRepository.info("RyanPrivacy disconnected.")
        }
        if (stopSelfService) {
            stopForegroundCompat()
            stopSelf()
        }
    }

    private fun stopTunnelSync() {
        synchronized(lifecycleLock) {
            stopTunnelLocked()
            if (VpnStateHolder.state.value.status != VpnStatus.ERROR) {
                VpnStateHolder.setDisconnected()
            }
            VpnProcessIpc.writeAndBroadcastState(this, VpnStateHolder.state.value, broadcastNow = true)
            refreshQuickTile()
        }
    }

    private fun stopTunnelLocked() {
        statsJob?.cancel()
        statsJob = null
        watchdogJob?.cancel()
        watchdogJob = null
        networkChangeJob?.cancel()
        networkChangeJob = null

        runCatching { TProxyService.TProxyStopService() }
        runCatching { tunInterface?.close() }
        tunInterface = null

        runCatching { socksGateway?.stop() }
        socksGateway = null
        dohResolver = null

        runCatching { ciadpiManager?.stop() }
        ciadpiManager = null

        runCatching { usqueManager?.stop() }
        usqueManager = null

        runCatching { singBoxManager?.stop() }
        singBoxManager = null
        activeVpnProfile = null
    }

    private fun ensureNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val manager = getSystemService(NotificationManager::class.java)
            val channel = NotificationChannel(
                NOTIFICATION_CHANNEL_ID,
                getString(R.string.vpn_channel_name),
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = getString(R.string.vpn_channel_desc)
                setShowBadge(false)
                setSound(null, null)
                enableVibration(false)
            }
            manager?.createNotificationChannel(channel)
        }
    }

    private fun promoteToForeground(
        connecting: Boolean,
        settings: RyanDpiSettings? = null,
        statusOverride: String? = null
    ) {
        val notification = buildNotification(connecting, settings, statusOverride = statusOverride)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE
            )
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun updateNotificationStatus(settings: RyanDpiSettings?, statusOverride: String?) {
        runCatching {
            val nm = getSystemService(NotificationManager::class.java) ?: return
            nm.notify(NOTIFICATION_ID, buildNotification(connecting = false, settings = settings, statusOverride = statusOverride))
        }
    }

    private fun stopForegroundCompat() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } else {
            @Suppress("DEPRECATION")
            stopForeground(true)
        }
    }

    private fun buildNotification(
        connecting: Boolean,
        settings: RyanDpiSettings?,
        rxSpeed: Long = 0L,
        txSpeed: Long = 0L,
        rxTotal: Long = 0L,
        txTotal: Long = 0L,
        dnsQueries: Long = 0L,
        dnsCacheHits: Long = 0L,
        statusOverride: String? = null
    ): Notification {
        val cfg = settings ?: RyanDpiSettings.load(this)
        val lang = cfg.language
        val isRyanVpn = cfg.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN
        val isBrazil = !isRyanVpn && cfg.region == RegionPreset.BRAZIL
        val regionTag = if (isRyanVpn) {
            activeVpnProfile?.protocol?.shortTag ?: "VPN"
        } else when (cfg.region) {
            RegionPreset.TURKEY -> "TR"
            RegionPreset.RUSSIA -> "RU"
            RegionPreset.BRAZIL -> "BR"
            RegionPreset.GLOBAL_UNIVERSAL -> "GLOBAL"
        }

        val title = when {
            connecting -> when (lang) {
                "tr" -> "RyanPrivacy Bağlanıyor..."
                "pt" -> "RyanPrivacy Conectando..."
                "ru" -> "RyanPrivacy Подключение..."
                "fa" -> "در حال اتصال RyanPrivacy..."
                "id" -> "RyanPrivacy Menghubungkan..."
                "zh" -> "RyanPrivacy 正在连接..."
                "ar" -> "جاري اتصال RyanPrivacy..."
                else -> "RyanPrivacy Connecting..."
            }
            cfg.showLiveTrafficNotification ->
                "RyanPrivacy [$regionTag]  ↓ ${formatSpeed(rxSpeed)}  ↑ ${formatSpeed(txSpeed)}"
            isRyanVpn ->
                "RyanVPN [$regionTag] — ${activeVpnProfile?.displayName ?: "Connected"}"
            isBrazil -> when (lang) {
                "pt" -> "RyanPrivacy Brasil — Só Discord (0 ms Jogos)"
                "tr" -> "RyanPrivacy Brezilya — Sadece Discord"
                else -> "RyanPrivacy Brazil — Discord Only (0ms Games)"
            }
            else -> when (lang) {
                "tr" -> "RyanPrivacy Aktif — Tüm Uygulamalar Açık"
                "pt" -> "RyanPrivacy Ativo — Todos Apps Liberados"
                "ru" -> "RyanPrivacy Активен — Все приложения открыты"
                "fa" -> "RyanPrivacy فعال — همه برنامه‌ها باز"
                "id" -> "RyanPrivacy Aktif — Semua Aplikasi Terbuka"
                "zh" -> "RyanPrivacy 已连接 — 全部应用已解锁"
                "ar" -> "RyanPrivacy نشط — جميع التطبيقات مفتوحة"
                else -> "RyanPrivacy Active — All Apps Unlocked"
            }
        }

        val text = when {
            !statusOverride.isNullOrBlank() -> statusOverride
            connecting -> "Starting zero-lag engine..."
            cfg.showLiveTrafficNotification -> {
                val totalPart = "↓ ${formatCompactBytes(rxTotal)}  ↑ ${formatCompactBytes(txTotal)}"
                when {
                    isBrazil -> "Discord Only (0ms Games) • $totalPart"
                    cfg.dnsMode == DnsMode.ENCRYPTED_DOH && dnsQueries > 0 -> {
                        val hitPct = ((dnsCacheHits * 100L) / dnsQueries).coerceIn(0L, 100L)
                        "$totalPart • DoH $dnsQueries (${hitPct}%)"
                    }
                    else -> "$totalPart • Zero-Lag DPI"
                }
            }
            isRyanVpn -> "sing-box Full Tunnel (MTU 1280) • ${activeVpnProfile?.endpointDisplay ?: "Encrypted"}"
            isBrazil -> "Discord Screen Share Split-Tunnel • Games 100% Direct"
            cfg.dnsMode == DnsMode.ENCRYPTED_DOH -> "Encrypted DoH DNS • Native Full Speed"
            else -> "Direct Native Engine • Native Full Speed"
        }

        val subText = buildList {
            if (cfg.permanentAlwaysOn) add("Always-On")
            val net = VpnStateHolder.state.value.networkLabel
            if (net.isNotBlank()) add(net)
        }.joinToString(" • ").ifBlank { null }

        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val stopIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, RyanDpiVpnService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val reconnectIntent = PendingIntent.getService(
            this,
            2,
            Intent(this, RyanDpiVpnService::class.java).setAction(ACTION_RESTART),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val disconnectLabel = when (lang) {
            "tr" -> "Kes"
            "pt" -> "Desconectar"
            "ru" -> "Отключить"
            "fa" -> "قطع"
            "id" -> "Putuskan"
            "zh" -> "断开"
            "ar" -> "قطع"
            else -> "Disconnect"
        }

        val reconnectLabel = when (lang) {
            "tr" -> "Yenile"
            "pt" -> "Reconectar"
            "ru" -> "Обновить"
            "fa" -> "اتصال مجدد"
            "id" -> "Muat Ulang"
            "zh" -> "重连"
            "ar" -> "إعادة اتصال"
            else -> "Reconnect"
        }

        return NotificationCompat.Builder(this, NOTIFICATION_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_ryandpi)
            .setContentTitle(title)
            .setContentText(text)
            .setSubText(subText)
            .setOngoing(true)
            .setSilent(true)
            .setOnlyAlertOnce(true)
            .setShowWhen(false)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setColor(0xFFFF1E3C.toInt())
            .setContentIntent(openIntent)
            .addAction(0, disconnectLabel, stopIntent)
            .addAction(0, reconnectLabel, reconnectIntent)
            .build()
    }

    private fun refreshQuickTile() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            runCatching {
                TileService.requestListeningState(
                    this,
                    ComponentName(this, RyanDpiTileService::class.java)
                )
            }
        }
    }
}
