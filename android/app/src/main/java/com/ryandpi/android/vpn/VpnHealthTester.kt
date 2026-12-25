package com.ryandpi.android.vpn

import android.content.Context
import com.ryandpi.android.BuildConfig
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.ConnectionPool
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.ServerSocket
import java.util.concurrent.TimeUnit

/**
 * Real in-tunnel handshake & HTTPS connectivity tester for Android RyanVPN.
 * NEVER trusts ICMP-only ping (which gives false positives on Russian TSPU when WireGuard UDP
 * handshakes are dropped!). Instead spins up an isolated short-lived sing-box test instance,
 * sends a real HTTPS request through the tunnel, and extracts verified latency + exit country/IP.
 */
object VpnHealthTester {

    suspend fun testProfileRealHandshake(
        context: Context,
        profile: AndroidVpnProfile
    ): VpnProfileHealthResult = withContext(Dispatchers.IO) {
        val testPort = findFreeLoopbackPort()
            ?: return@withContext VpnProfileHealthResult(
                profileId = profile.id,
                handshakePassed = false,
                latencyMs = -1L,
                detail = "No free local test port available."
            )

        val mgr = SingBoxProcessManager(context)
        val cfgName = "ryanvpn-test-${profile.id.take(8)}.json"
        val started = mgr.start(profile, testPort, configFileName = cfgName, logOutput = false)
        if (started.isFailure) {
            return@withContext VpnProfileHealthResult(
                profileId = profile.id,
                handshakePassed = false,
                latencyMs = -1L,
                detail = started.exceptionOrNull()?.message ?: "Failed to start test tunnel."
            )
        }

        val client = OkHttpClient.Builder()
            .proxy(Proxy(Proxy.Type.SOCKS, InetSocketAddress("127.0.0.1", testPort)))
            .protocols(listOf(Protocol.HTTP_2, Protocol.HTTP_1_1))
            .connectionPool(ConnectionPool(2, 10, TimeUnit.SECONDS))
            .connectTimeout(6, TimeUnit.SECONDS)
            .readTimeout(7, TimeUnit.SECONDS)
            .build()

        try {
            val t0 = System.nanoTime()
            val req = Request.Builder()
                .url("https://1.1.1.1/cdn-cgi/trace")
                .header("User-Agent", "RyanPrivacy-Android/${BuildConfig.VERSION_NAME}")
                .build()

            client.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) {
                    return@withContext VpnProfileHealthResult(
                        profileId = profile.id,
                        handshakePassed = false,
                        latencyMs = -1L,
                        detail = "In-tunnel HTTPS probe returned HTTP ${resp.code}"
                    )
                }
                val body = resp.body?.string().orEmpty()
                val ms = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)
                var loc = ""
                var ip = ""
                for (line in body.lines()) {
                    if (line.startsWith("loc=")) loc = line.removePrefix("loc=").trim()
                    else if (line.startsWith("ip=")) ip = line.removePrefix("ip=").trim()
                }
                VpnProfileHealthResult(
                    profileId = profile.id,
                    handshakePassed = true,
                    latencyMs = ms,
                    exitIp = ip,
                    exitCountry = loc,
                    detail = "Verified handshake • ${ms} ms • Exit $loc ($ip)"
                )
            }
        } catch (e: Exception) {
            val tspuHint = profile.protocol == VpnProtocolType.WIREGUARD
            val msg = if (tspuHint) {
                "WireGuard handshake timed out — ISP/TSPU may be blocking standard WireGuard. Use AmneziaWG, VLESS+Reality, or Hysteria2."
            } else {
                "Tunnel handshake failed: ${(e.message ?: e.javaClass.simpleName).take(60)}"
            }
            VpnProfileHealthResult(
                profileId = profile.id,
                handshakePassed = false,
                latencyMs = -1L,
                detail = msg,
                tspuSuspected = tspuHint
            )
        } finally {
            runCatching { client.dispatcher.executorService.shutdown() }
            runCatching { client.connectionPool.evictAll() }
            mgr.stop()
        }
    }

    private fun findFreeLoopbackPort(): Int? {
        return runCatching {
            ServerSocket(0).use { it.localPort }
        }.getOrNull()
    }
}
