package com.ryandpi.android.service

import com.ryandpi.android.engine.RegionPreset
import com.ryandpi.android.engine.RyanDpiSettings
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import kotlin.math.min

/**
 * Pure, JVM unit-testable CIDR route planner for Android VpnService.Builder.
 *
 * Excludes local Wi-Fi/LAN, link-local, loopback, multicast, and broadcast prefixes so Android
 * Wi-Fi router gateways, mDNS, Chromecast, DHCP, and local devices NEVER get trapped inside tun0 —
 * while keeping our virtual Encrypted DoH DNS address (10.10.10.1 / 10.10.10.2) routed into tun0.
 * Works identically across Android API 29..36 without relying on API-33-only excludeRoute().
 */
object VpnRoutePlanner {

    data class CidrRoute(val address: String, val prefixLength: Int)

    private data class IpRange(val start: Long, val end: Long)

    // Global unicast IPv6 only (excludes fe80::/10 Wi-Fi RA/NDP link-local & ff00::/8 multicast!)
    val GLOBAL_UNICAST_IPV6_ROUTE = CidrRoute("2000::", 3)

    private val BASE_EXCLUDED_IPV4_CIDRS = listOf(
        "0.0.0.0" to 8,        // "This host" / unspecified
        "10.0.0.0" to 8,       // RFC 1918 private LAN (carved back for 10.10.10.0/30 when DoH virtual DNS is active)
        "127.0.0.0" to 8,      // Loopback
        "169.254.0.0" to 16,   // Link-local (APIPA)
        "172.16.0.0" to 12,    // RFC 1918 private LAN
        "192.168.0.0" to 16,   // RFC 1918 home/office Wi-Fi LAN
        "224.0.0.0" to 4,      // Multicast (mDNS 224.0.0.251, SSDP 239.255.255.250, etc.)
        "240.0.0.0" to 4       // Reserved + Limited Broadcast 255.255.255.255/32
    )

    private val cachedRoutesWithVirtualDns: List<CidrRoute> by lazy {
        buildPublicIpv4RoutesInternal(includeVirtualDnsSubnet = true)
    }

    private val cachedRoutesPublicOnly: List<CidrRoute> by lazy {
        buildPublicIpv4RoutesInternal(includeVirtualDnsSubnet = false)
    }

    fun computePublicIpv4Routes(includeVirtualDnsSubnet: Boolean = true): List<CidrRoute> {
        return if (includeVirtualDnsSubnet) cachedRoutesWithVirtualDns else cachedRoutesPublicOnly
    }

    private fun buildPublicIpv4RoutesInternal(includeVirtualDnsSubnet: Boolean): List<CidrRoute> {
        var allowed = listOf(IpRange(0L, 0xFFFFFFFFL))
        for ((ip, prefix) in BASE_EXCLUDED_IPV4_CIDRS) {
            val excl = cidrToRange(ip, prefix)
            allowed = subtractRange(allowed, excl)
        }
        val out = mutableListOf<CidrRoute>()
        for (range in allowed) {
            rangeToCidrs(range.start, range.end, out)
        }
        if (includeVirtualDnsSubnet) {
            // Re-include ONLY 10.10.10.0/30 (covers VIRTUAL_TUN_IPV4=10.10.10.1 & VIRTUAL_DNS_IPV4=10.10.10.2)
            out.add(CidrRoute("10.10.10.0", 30))
        }
        return out
    }

    fun ipMatchesAnyRoute(ipv4: String, routes: List<CidrRoute>): Boolean {
        val ipVal = ipv4ToLong(ipv4)
        for (r in routes) {
            val range = cidrToRange(r.address, r.prefixLength)
            if (ipVal in range.start..range.end) return true
        }
        return false
    }

    internal fun ipv4ToLong(ip: String): Long {
        val parts = ip.trim().split('.')
        require(parts.size == 4) { "Invalid IPv4: $ip" }
        var res = 0L
        for (p in parts) {
            val n = p.toLong()
            require(n in 0L..255L) { "Invalid IPv4 octet in $ip" }
            res = (res shl 8) or n
        }
        return res
    }

    internal fun longToIpv4(v: Long): String {
        return "${(v ushr 24) and 0xFF}.${(v ushr 16) and 0xFF}.${(v ushr 8) and 0xFF}.${v and 0xFF}"
    }

    private fun cidrToRange(ip: String, prefix: Int): IpRange {
        val addr = ipv4ToLong(ip)
        if (prefix <= 0) return IpRange(0L, 0xFFFFFFFFL)
        val mask = (0xFFFFFFFFL shl (32 - prefix)) and 0xFFFFFFFFL
        val start = addr and mask
        val size = 1L shl (32 - prefix)
        return IpRange(start, start + size - 1L)
    }

    private fun subtractRange(current: List<IpRange>, excl: IpRange): List<IpRange> {
        val next = mutableListOf<IpRange>()
        for (r in current) {
            if (excl.end < r.start || excl.start > r.end) {
                next.add(r)
            } else {
                if (excl.start > r.start) {
                    next.add(IpRange(r.start, excl.start - 1L))
                }
                if (excl.end < r.end) {
                    next.add(IpRange(excl.end + 1L, r.end))
                }
            }
        }
        return next
    }

    private fun rangeToCidrs(startIn: Long, endIn: Long, out: MutableList<CidrRoute>) {
        var cur = startIn
        while (cur <= endIn) {
            // Maximum aligned block size at `cur`
            val maxAlignBits = if (cur == 0L) 32 else java.lang.Long.numberOfTrailingZeros(cur)
            var blockBits = min(maxAlignBits, 32)
            while (blockBits > 0) {
                val blockSize = 1L shl blockBits
                if (cur + blockSize - 1L <= endIn) break
                blockBits--
            }
            val prefix = 32 - blockBits
            out.add(CidrRoute(longToIpv4(cur), prefix))
            cur += (1L shl blockBits)
        }
    }
}

/**
 * Generates crash-safe hev-socks5-tunnel YAML configuration.
 *
 * CRITICAL FIX (v4.4.5): Restores upstream official Android arm64-v8a fiber stack size (86016 bytes)
 * and healthy socket buffers/timeouts. Previously `task-stack-size: 24576` caused native fiber stack
 * overflow SIGSEGVs inside libhev-socks5-tunnel.so under concurrent Wi-Fi/5G bursts, silently killing
 * the `:vpn` process and removing the VPN icon!
 */
object TProxyConfigBuilder {
    const val SAFE_TASK_STACK_SIZE = 86016
    const val SAFE_TCP_BUFFER_SIZE = 65536
    const val SAFE_UDP_RECV_BUFFER_SIZE = 65536
    const val SAFE_CONNECT_TIMEOUT_MS = 10000
    const val SAFE_TCP_RW_TIMEOUT_MS = 300000
    const val SAFE_UDP_RW_TIMEOUT_MS = 60000

    fun buildYaml(
        settings: RyanDpiSettings,
        socksHost: String,
        socksPort: Int,
        socksUser: String? = null,
        socksPass: String? = null
    ): String {
        val isRyanVpn = settings.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN
        val effectiveMtu = if (isRyanVpn) RyanDpiSettings.VPN_TUN_MTU else RyanDpiSettings.TUN_MTU
        val ipv6Line = if (settings.ipv6Enabled && !isRyanVpn && settings.region != RegionPreset.BRAZIL) {
            "  ipv6: '${RyanDpiSettings.VIRTUAL_TUN_IPV6}'\n"
        } else {
            ""
        }
        val escapedUser = socksUser?.replace("'", "''")
        val escapedPass = socksPass?.replace("'", "''")

        return buildString {
            append("tunnel:\n")
            append("  name: tun0\n")
            append("  mtu: $effectiveMtu\n")
            append("  multi-queue: false\n")
            append("  ipv4: ${RyanDpiSettings.VIRTUAL_TUN_IPV4}\n")
            append(ipv6Line)
            append("socks5:\n")
            append("  port: $socksPort\n")
            append("  address: '$socksHost'\n")
            append("  udp: 'udp'\n")
            if (!escapedUser.isNullOrBlank()) {
                append("  username: '$escapedUser'\n")
                append("  password: '${escapedPass ?: ""}'\n")
            }
            append("misc:\n")
            append("  task-stack-size: $SAFE_TASK_STACK_SIZE\n")
            append("  tcp-buffer-size: $SAFE_TCP_BUFFER_SIZE\n")
            append("  udp-recv-buffer-size: $SAFE_UDP_RECV_BUFFER_SIZE\n")
            append("  connect-timeout: $SAFE_CONNECT_TIMEOUT_MS\n")
            append("  tcp-read-write-timeout: $SAFE_TCP_RW_TIMEOUT_MS\n")
            append("  udp-read-write-timeout: $SAFE_UDP_RW_TIMEOUT_MS\n")
            append("  log-file: null\n")
            append("  log-level: error\n")
        }
    }
}

/**
 * Bounded exponential backoff state machine for transient child engine (ciadpi / sing-box / usque)
 * restarts and Phantom Process Killer recovery.
 *
 * - NEVER gives up permanently on transient kills while the user wants the VPN active.
 * - Caps retry interval at 30s to protect battery if the device is offline or restricted.
 * - Automatically resets the backoff counter after 60s of continuous healthy operation.
 */
class CrashRecoveryPolicy(
    private val stableResetMs: Long = 60_000L
) {
    companion object {
        private val BACKOFF_SCHEDULE_MS = longArrayOf(500L, 1500L, 3000L, 8000L, 15000L, 30000L)

        fun isFatalStartupError(errorMessage: String?): Boolean {
            val msg = errorMessage?.lowercase() ?: return false
            return msg.contains("permission") ||
                msg.contains("not found") ||
                msg.contains("no ryanvpn profile selected") ||
                msg.contains("invalid custom socks5") ||
                msg.contains("requires a 64-bit arm") ||
                msg.contains("missing [interface]") ||
                msg.contains("missing [peer]") ||
                msg.contains("invalid vless") ||
                msg.contains("invalid hysteria2") ||
                msg.contains("invalid wireguard")
        }
    }

    private var consecutiveFailures: Int = 0
    private var lastFailureAtMs: Long = 0L

    @Synchronized
    fun recordFailureAndNextBackoffMs(nowMs: Long): Long {
        if (lastFailureAtMs > 0L && (nowMs - lastFailureAtMs) >= stableResetMs) {
            consecutiveFailures = 0
        }
        val idx = consecutiveFailures.coerceIn(0, BACKOFF_SCHEDULE_MS.lastIndex)
        consecutiveFailures++
        lastFailureAtMs = nowMs
        return BACKOFF_SCHEDULE_MS[idx]
    }

    @Synchronized
    fun recordHealthy(nowMs: Long) {
        if (lastFailureAtMs == 0L || (nowMs - lastFailureAtMs) >= stableResetMs) {
            consecutiveFailures = 0
        }
    }

    @Synchronized
    fun reset() {
        consecutiveFailures = 0
        lastFailureAtMs = 0L
    }

    @Synchronized
    fun getConsecutiveFailures(): Int = consecutiveFailures
}
