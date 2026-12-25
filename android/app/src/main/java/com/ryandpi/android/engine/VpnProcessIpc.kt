package com.ryandpi.android.engine

import android.content.Context
import android.content.Intent
import android.os.Debug
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import org.json.JSONObject
import java.io.File

/**
 * Ultra-lightweight cross-process bridge between the isolated `:vpn` service process and the main Compose UI / Tile process.
 * - Uses an atomic snapshot file in filesDir + package-scoped broadcasts ONLY on status transitions or while UI is visible.
 * - ZERO background IPCs when screen is off or RyanPrivacy UI is backgrounded (prevents LMKD/SystemUI pressure).
 */
object VpnProcessIpc {
    const val ACTION_VPN_STATE_UPDATE = "com.ryandpi.android.ipc.VPN_STATE_UPDATE"
    const val ACTION_VPN_LOG_LINE = "com.ryandpi.android.ipc.VPN_LOG_LINE"
    const val ACTION_UI_VISIBILITY = "com.ryandpi.android.ipc.UI_VISIBILITY"

    const val EXTRA_UI_VISIBLE = "ui_visible"
    const val EXTRA_LOG_LEVEL = "log_level"
    const val EXTRA_LOG_TS = "log_ts"
    const val EXTRA_LOG_MSG = "log_msg"

    private const val SNAPSHOT_FILE = "vpn_ipc_state.json"

    data class ProcessMemoryMb(val pssMb: Double, val rssMb: Double)

    fun readCurrentProcessMemoryMb(): ProcessMemoryMb {
        var pssMb = 0.0
        var rssMb = 0.0
        runCatching {
            val mi = Debug.MemoryInfo()
            Debug.getMemoryInfo(mi)
            pssMb = mi.totalPss / 1024.0
        }
        runCatching {
            val statusFile = File("/proc/self/status")
            if (statusFile.exists()) {
                statusFile.useLines { lines ->
                    for (line in lines) {
                        if (line.startsWith("VmRSS:")) {
                            val kb = line.substringAfter("VmRSS:").trim().substringBefore(' ').toLongOrNull() ?: 0L
                            rssMb = kb / 1024.0
                            break
                        }
                    }
                }
            }
        }
        return ProcessMemoryMb(pssMb = pssMb, rssMb = if (rssMb > 0.0) rssMb else pssMb)
    }

    fun writeAndBroadcastState(context: Context, state: VpnUiState, broadcastNow: Boolean) {
        runCatching {
            val obj = JSONObject().apply {
                put("status", state.status.name)
                put("connectedSinceMs", state.connectedSinceMs)
                put("txBytes", state.txBytes)
                put("rxBytes", state.rxBytes)
                put("txBytesPerSec", state.txBytesPerSec)
                put("rxBytesPerSec", state.rxBytesPerSec)
                put("dnsQueries", state.dnsQueries)
                put("dnsCacheHits", state.dnsCacheHits)
                put("networkLabel", state.networkLabel)
                put("activeDnsMode", state.activeDnsMode.name)
                put("activeProfile", state.activeProfile.name)
                put("errorMessage", state.errorMessage ?: "")
                put("vpnPssMb", state.vpnPssMb)
                put("vpnRssMb", state.vpnRssMb)
                put("reconnectCount", state.reconnectCount)
                put("activeEngineMode", state.activeEngineMode.name)
                put("activeVpnProfileName", state.activeVpnProfileName)
            }
            val tmp = File(context.filesDir, "$SNAPSHOT_FILE.tmp")
            val dst = File(context.filesDir, SNAPSHOT_FILE)
            tmp.writeText(obj.toString(), Charsets.UTF_8)
            if (!tmp.renameTo(dst)) {
                tmp.copyTo(dst, overwrite = true)
                tmp.delete()
            }
        }

        if (broadcastNow) {
            runCatching {
                val intent = Intent(ACTION_VPN_STATE_UPDATE).apply {
                    setPackage(context.packageName)
                    putExtra("status", state.status.name)
                    putExtra("connectedSinceMs", state.connectedSinceMs)
                    putExtra("txBytes", state.txBytes)
                    putExtra("rxBytes", state.rxBytes)
                    putExtra("txBytesPerSec", state.txBytesPerSec)
                    putExtra("rxBytesPerSec", state.rxBytesPerSec)
                    putExtra("dnsQueries", state.dnsQueries)
                    putExtra("dnsCacheHits", state.dnsCacheHits)
                    putExtra("networkLabel", state.networkLabel)
                    putExtra("activeDnsMode", state.activeDnsMode.name)
                    putExtra("activeProfile", state.activeProfile.name)
                    putExtra("errorMessage", state.errorMessage ?: "")
                    putExtra("vpnPssMb", state.vpnPssMb)
                    putExtra("vpnRssMb", state.vpnRssMb)
                    putExtra("reconnectCount", state.reconnectCount)
                    putExtra("activeEngineMode", state.activeEngineMode.name)
                    putExtra("activeVpnProfileName", state.activeVpnProfileName)
                }
                context.sendBroadcast(intent)
            }
        }
    }

    fun readSnapshot(context: Context): VpnUiState? {
        return runCatching {
            val file = File(context.filesDir, SNAPSHOT_FILE)
            if (!file.exists()) return null
            val obj = JSONObject(file.readText(Charsets.UTF_8))
            val status = runCatching { VpnStatus.valueOf(obj.optString("status", "DISCONNECTED")) }
                .getOrDefault(VpnStatus.DISCONNECTED)
            val dnsMode = runCatching { DnsMode.valueOf(obj.optString("activeDnsMode", "ENCRYPTED_DOH")) }
                .getOrDefault(DnsMode.ENCRYPTED_DOH)
            val profile = runCatching { BypassProfile.valueOf(obj.optString("activeProfile", "AUTO_UNIVERSAL")) }
                .getOrDefault(BypassProfile.AUTO_UNIVERSAL)
            VpnUiState(
                status = status,
                connectedSinceMs = obj.optLong("connectedSinceMs", 0L),
                txBytes = obj.optLong("txBytes", 0L),
                rxBytes = obj.optLong("rxBytes", 0L),
                txBytesPerSec = obj.optLong("txBytesPerSec", 0L),
                rxBytesPerSec = obj.optLong("rxBytesPerSec", 0L),
                dnsQueries = obj.optLong("dnsQueries", 0L),
                dnsCacheHits = obj.optLong("dnsCacheHits", 0L),
                networkLabel = obj.optString("networkLabel", ""),
                activeDnsMode = dnsMode,
                activeProfile = profile,
                errorMessage = obj.optString("errorMessage", "").takeIf { it.isNotBlank() },
                vpnPssMb = obj.optDouble("vpnPssMb", 0.0),
                vpnRssMb = obj.optDouble("vpnRssMb", 0.0),
                reconnectCount = obj.optInt("reconnectCount", 0),
                activeEngineMode = runCatching { ActiveTunnelEngineMode.valueOf(obj.optString("activeEngineMode", "DPI_BYPASS")) }
                    .getOrDefault(ActiveTunnelEngineMode.DPI_BYPASS),
                activeVpnProfileName = obj.optString("activeVpnProfileName", "")
            )
        }.getOrNull()
    }

    fun parseBroadcastIntent(intent: Intent): VpnUiState? {
        val statusName = intent.getStringExtra("status") ?: return null
        val status = runCatching { VpnStatus.valueOf(statusName) }.getOrDefault(VpnStatus.DISCONNECTED)
        val dnsMode = runCatching { DnsMode.valueOf(intent.getStringExtra("activeDnsMode") ?: "") }
            .getOrDefault(DnsMode.ENCRYPTED_DOH)
        val profile = runCatching { BypassProfile.valueOf(intent.getStringExtra("activeProfile") ?: "") }
            .getOrDefault(BypassProfile.AUTO_UNIVERSAL)
        return VpnUiState(
            status = status,
            connectedSinceMs = intent.getLongExtra("connectedSinceMs", 0L),
            txBytes = intent.getLongExtra("txBytes", 0L),
            rxBytes = intent.getLongExtra("rxBytes", 0L),
            txBytesPerSec = intent.getLongExtra("txBytesPerSec", 0L),
            rxBytesPerSec = intent.getLongExtra("rxBytesPerSec", 0L),
            dnsQueries = intent.getLongExtra("dnsQueries", 0L),
            dnsCacheHits = intent.getLongExtra("dnsCacheHits", 0L),
            networkLabel = intent.getStringExtra("networkLabel") ?: "",
            activeDnsMode = dnsMode,
            activeProfile = profile,
            errorMessage = intent.getStringExtra("errorMessage")?.takeIf { it.isNotBlank() },
            vpnPssMb = intent.getDoubleExtra("vpnPssMb", 0.0),
            vpnRssMb = intent.getDoubleExtra("vpnRssMb", 0.0),
            reconnectCount = intent.getIntExtra("reconnectCount", 0),
            activeEngineMode = runCatching { ActiveTunnelEngineMode.valueOf(intent.getStringExtra("activeEngineMode") ?: "") }
                .getOrDefault(ActiveTunnelEngineMode.DPI_BYPASS),
            activeVpnProfileName = intent.getStringExtra("activeVpnProfileName") ?: ""
        )
    }

    fun notifyUiVisibilityToVpnProcess(context: Context, visible: Boolean) {
        runCatching {
            val intent = Intent(ACTION_UI_VISIBILITY).apply {
                setPackage(context.packageName)
                putExtra(EXTRA_UI_VISIBLE, visible)
            }
            context.sendBroadcast(intent)
        }
    }

    fun broadcastLogIfUiVisible(context: Context, level: LogLevel, timestamp: String, message: String) {
        if (!VpnStateHolder.uiVisible.value) return
        runCatching {
            val intent = Intent(ACTION_VPN_LOG_LINE).apply {
                setPackage(context.packageName)
                putExtra(EXTRA_LOG_LEVEL, level.name)
                putExtra(EXTRA_LOG_TS, timestamp)
                putExtra(EXTRA_LOG_MSG, message)
            }
            context.sendBroadcast(intent)
        }
    }
}
