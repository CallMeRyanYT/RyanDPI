package com.ryandpi.android.vpn

enum class VpnProtocolType(val shortTag: String, val displayLabel: String) {
    WIREGUARD("WG", "WireGuard"),
    AMNEZIA_WG("AWG", "AmneziaWG"),
    VLESS_REALITY("VLESS", "VLESS + Reality"),
    HYSTERIA2("HY2", "Hysteria2")
}

enum class ActiveTunnelEngineMode {
    DPI_BYPASS,
    RYAN_VPN
}

data class AmneziaWgParams(
    val jc: Int = 0,
    val jmin: Int = 40,
    val jmax: Int = 70,
    val s1: Int = 0,
    val s2: Int = 0,
    val h1: Long = 1L,
    val h2: Long = 2L,
    val h3: Long = 3L,
    val h4: Long = 4L
) {
    val isEnabled: Boolean
        get() = jc > 0 || s1 > 0 || s2 > 0 ||
            (h1 != 0L && h1 != 1L) ||
            (h2 != 0L && h2 != 2L) ||
            (h3 != 0L && h3 != 3L) ||
            (h4 != 0L && h4 != 4L)
}

data class ParsedWireGuardConfig(
    val privateKey: String,
    val addresses: List<String>,
    val dnsServers: List<String>,
    val mtu: Int = 1280,
    val publicKey: String,
    val presharedKey: String? = null,
    val allowedIps: List<String> = listOf("0.0.0.0/0", "::/0"),
    val endpointHost: String,
    val endpointPort: Int,
    val persistentKeepalive: Int = 25,
    val detectedServerTag: String = "",
    val amneziaWg: AmneziaWgParams = AmneziaWgParams()
) {
    val hasDualStack: Boolean
        get() = addresses.any { it.contains(':') }
}

data class ParsedAnyVpnProfile(
    val protocol: VpnProtocolType,
    val displayName: String,
    val countryCode: String,
    val endpointHost: String,
    val endpointPort: Int,
    val hasDualStack: Boolean,
    val rawConfig: String,
    val wireGuard: ParsedWireGuardConfig? = null,
    val singBoxOutboundJson: String? = null
) {
    val endpointDisplay: String
        get() = if (endpointHost.contains(':')) "[$endpointHost]:$endpointPort" else "$endpointHost:$endpointPort"
}

data class AndroidVpnProfile(
    val id: String,
    val displayName: String,
    val protocol: VpnProtocolType,
    val countryCode: String = "XX",
    val endpointHost: String,
    val endpointPort: Int,
    val rawConfig: String,
    val lastPingMs: Long = -1L,
    val lastExitIp: String = "",
    val lastExitCountry: String = "",
    val handshakeVerified: Boolean = false,
    val lastHealthError: String = ""
) {
    val endpointDisplay: String
        get() = if (endpointHost.contains(':')) "[$endpointHost]:$endpointPort" else "$endpointHost:$endpointPort"

    val flagEmoji: String
        get() {
            val cc = countryCode.trim().uppercase()
            if (cc.length != 2 || !cc.all { it in 'A'..'Z' }) return "\uD83C\uDF10"
            val first = Character.toChars(0x1F1E6 + (cc[0] - 'A'))
            val second = Character.toChars(0x1F1E6 + (cc[1] - 'A'))
            return String(first) + String(second)
        }
}

data class VpnProfileHealthResult(
    val profileId: String,
    val handshakePassed: Boolean,
    val latencyMs: Long,
    val exitIp: String = "",
    val exitCountry: String = "",
    val detail: String = "",
    val tspuSuspected: Boolean = false
)
