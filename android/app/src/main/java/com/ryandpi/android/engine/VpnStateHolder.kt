package com.ryandpi.android.engine

import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

enum class VpnStatus {
    DISCONNECTED,
    CONNECTING,
    CONNECTED,
    ERROR
}

data class VpnUiState(
    val status: VpnStatus = VpnStatus.DISCONNECTED,
    val connectedSinceMs: Long = 0L,
    val txBytes: Long = 0L,
    val rxBytes: Long = 0L,
    val txBytesPerSec: Long = 0L,
    val rxBytesPerSec: Long = 0L,
    val rxSpeedHistory: List<Long> = emptyList(),
    val txSpeedHistory: List<Long> = emptyList(),
    val dnsQueries: Long = 0L,
    val dnsCacheHits: Long = 0L,
    val networkLabel: String = "",
    val activeDnsMode: DnsMode = DnsMode.ENCRYPTED_DOH,
    val activeProfile: BypassProfile = BypassProfile.AUTO_UNIVERSAL,
    val errorMessage: String? = null,
    val vpnPssMb: Double = 0.0,
    val vpnRssMb: Double = 0.0,
    val reconnectCount: Int = 0,
    val activeEngineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS,
    val activeVpnProfileName: String = ""
)

object VpnStateHolder {
    private const val MAX_SPARKLINE_POINTS = 20
    private val _state = MutableStateFlow(VpnUiState())
    val state: StateFlow<VpnUiState> = _state.asStateFlow()

    private val _uiVisible = MutableStateFlow(false)
    val uiVisible: StateFlow<Boolean> = _uiVisible.asStateFlow()

    fun setUiVisible(visible: Boolean) {
        _uiVisible.value = visible
    }

    fun setConnecting(
        dnsMode: DnsMode,
        profile: BypassProfile,
        engineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS,
        vpnProfileName: String = ""
    ) {
        _state.value = VpnUiState(
            status = VpnStatus.CONNECTING,
            activeDnsMode = dnsMode,
            activeProfile = profile,
            activeEngineMode = engineMode,
            activeVpnProfileName = vpnProfileName
        )
    }

    fun setConnected(
        dnsMode: DnsMode,
        profile: BypassProfile,
        networkLabel: String = "",
        reconnectCount: Int = 0,
        vpnPssMb: Double = 0.0,
        vpnRssMb: Double = 0.0,
        engineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS,
        vpnProfileName: String = ""
    ) {
        _state.value = VpnUiState(
            status = VpnStatus.CONNECTED,
            connectedSinceMs = System.currentTimeMillis(),
            networkLabel = networkLabel,
            activeDnsMode = dnsMode,
            activeProfile = profile,
            reconnectCount = reconnectCount,
            vpnPssMb = vpnPssMb,
            vpnRssMb = vpnRssMb,
            activeEngineMode = engineMode,
            activeVpnProfileName = vpnProfileName
        )
    }

    fun setDisconnected() {
        _state.value = VpnUiState(status = VpnStatus.DISCONNECTED)
    }

    fun setError(
        message: String,
        engineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS
    ) {
        _state.value = VpnUiState(
            status = VpnStatus.ERROR,
            errorMessage = message,
            activeEngineMode = engineMode
        )
    }

    fun updateNetworkLabel(label: String) {
        _state.update { prev ->
            if (prev.status != VpnStatus.CONNECTED || prev.networkLabel == label) prev
            else prev.copy(networkLabel = label)
        }
    }

    fun updateStats(
        txBytes: Long,
        rxBytes: Long,
        txBytesPerSec: Long,
        rxBytesPerSec: Long,
        dnsQueries: Long,
        dnsCacheHits: Long,
        vpnPssMb: Double = 0.0,
        vpnRssMb: Double = 0.0,
        reconnectCount: Int = 0
    ) {
        _state.update { prev ->
            if (prev.status != VpnStatus.CONNECTED) return@update prev
            val nextRxHist = (prev.rxSpeedHistory + rxBytesPerSec).takeLast(MAX_SPARKLINE_POINTS)
            val nextTxHist = (prev.txSpeedHistory + txBytesPerSec).takeLast(MAX_SPARKLINE_POINTS)
            prev.copy(
                txBytes = txBytes,
                rxBytes = rxBytes,
                txBytesPerSec = txBytesPerSec,
                rxBytesPerSec = rxBytesPerSec,
                rxSpeedHistory = nextRxHist,
                txSpeedHistory = nextTxHist,
                dnsQueries = dnsQueries,
                dnsCacheHits = dnsCacheHits,
                vpnPssMb = if (vpnPssMb > 0.0) vpnPssMb else prev.vpnPssMb,
                vpnRssMb = if (vpnRssMb > 0.0) vpnRssMb else prev.vpnRssMb,
                reconnectCount = reconnectCount
            )
        }
    }

    fun applyRemoteSnapshot(remote: VpnUiState) {
        _state.update { prev ->
            if (remote.status != VpnStatus.CONNECTED) {
                remote
            } else {
                val nextRxHist = if (prev.status == VpnStatus.CONNECTED) {
                    (prev.rxSpeedHistory + remote.rxBytesPerSec).takeLast(MAX_SPARKLINE_POINTS)
                } else {
                    listOf(remote.rxBytesPerSec)
                }
                val nextTxHist = if (prev.status == VpnStatus.CONNECTED) {
                    (prev.txSpeedHistory + remote.txBytesPerSec).takeLast(MAX_SPARKLINE_POINTS)
                } else {
                    listOf(remote.txBytesPerSec)
                }
                remote.copy(
                    rxSpeedHistory = nextRxHist,
                    txSpeedHistory = nextTxHist
                )
            }
        }
    }
}
