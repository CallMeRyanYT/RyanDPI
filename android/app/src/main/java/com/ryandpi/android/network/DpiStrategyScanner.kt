package com.ryandpi.android.network

import android.content.Context
import com.ryandpi.android.BuildConfig
import com.ryandpi.android.engine.CiadpiProcessManager
import com.ryandpi.android.engine.DohDnsResolver
import com.ryandpi.android.engine.LogRepository
import com.ryandpi.android.engine.RegionPreset
import com.ryandpi.android.engine.RyanDpiSettings
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import okhttp3.ConnectionPool
import okhttp3.Dns
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.ServerSocket
import java.util.concurrent.TimeUnit

data class AndroidStrategyCandidate(
    val id: String,
    val name: String,
    val regionHint: String,
    val args: String
)

data class StrategyScanEntry(
    val candidate: AndroidStrategyCandidate,
    val passedCount: Int,
    val totalCount: Int,
    val avgLatencyMs: Long,
    val detail: String
) {
    val passedAll: Boolean get() = passedCount == totalCount && totalCount > 0
}

data class StrategyScanReport(
    val entries: List<StrategyScanEntry>,
    val bestWinner: StrategyScanEntry?
)

/**
 * 1-Click "Auto-Find Working Strategy" scanner for Android (TR / RU TSPU / GLOBAL).
 * Tests real TLS connections through isolated ephemeral libciadpi.so instances + Encrypted DoH
 * and automatically selects the fastest working strategy.
 */
object DpiStrategyScanner {

    fun getStrategyMatrix(region: RegionPreset): List<AndroidStrategyCandidate> {
        val ruFirst = listOf(
            AndroidStrategyCandidate(
                id = "ru-disorder-tlsrec",
                name = "RU TSPU Disorder + TLSRec",
                regionHint = "Rostelecom / MTS / Megafon",
                args = "--hosts :googlevideo.com --tlsrec 1+s --tlsrec -5+se --split 2 --disorder 1+s --split 4:14:3+s --auto=none --split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "ru-oob-tlsrec",
                name = "RU TSPU OOB + Split",
                regionHint = "Beeline / Dom.ru / MGTS",
                args = "--hosts :googlevideo.com --split 2 --disoob 1+s --tlsrec -5+se --split 4:14:3+s --auto=none --oob 1+s --tlsrec 1+s --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "ru-disoob-split2",
                name = "RU TSPU DisOOB + TLSRec -5",
                regionHint = "Strict Mobile TSPU",
                args = "--disoob 1+s --tlsrec -5+se --split 2 --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "ru-fake-ttl5",
                name = "RU TSPU Fake SNI (TTL 5)",
                regionHint = "Deep Stateful DPI",
                args = "--fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se"
            ),
            AndroidStrategyCandidate(
                id = "ru-fake-ttl7",
                name = "RU TSPU Fake SNI (TTL 7)",
                regionHint = "Mobile LTE/5G Carriers",
                args = "--fake -1 --ttl 7 --fake-sni www.google.com --fake-tls-mod=rand --split 1 --disorder 3+s --tlsrec 1+s"
            ),
            AndroidStrategyCandidate(
                id = "ru-adaptive-full",
                name = "RU TSPU Full Adaptive Chain",
                regionHint = "Auto-Fallback Multi-ISP",
                args = RyanDpiSettings.RUSSIA_TSPU_STRATEGY
            )
        )

        val trFirst = listOf(
            AndroidStrategyCandidate(
                id = "tr-tlsrec-0ms",
                name = "TR Zero-Lag TLSRec 1+s",
                regionHint = "TurkTelekom / TurkNet / Kablonet",
                args = "--tlsrec 1+s --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "tr-split1-tlsrec",
                name = "TR Superonline Split-1 + TLSRec",
                regionHint = "Superonline / Vodafone TR",
                args = "--tlsrec 1+s --split 1 --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "tr-oob-tlsrec",
                name = "TR Strict OOB + TLSRec",
                regionHint = "Strict Mobile 4.5G/5G",
                args = "--oob 1+s --tlsrec 1+s --mod-http=h,d"
            ),
            AndroidStrategyCandidate(
                id = "tr-btk-adaptive",
                name = "TR BTK Adaptive Chain",
                regionHint = "All Turkish ISPs",
                args = RyanDpiSettings.TURKEY_BTK_STRATEGY
            )
        )

        val global = listOf(
            AndroidStrategyCandidate(
                id = "global-universal",
                name = "Global Universal Adaptive",
                regionHint = "Worldwide DPI Bypass",
                args = RyanDpiSettings.AUTO_UNIVERSAL_STRATEGY
            )
        )

        return when (region) {
            RegionPreset.TURKEY -> trFirst + ruFirst.take(2) + global
            RegionPreset.RUSSIA -> ruFirst + trFirst.take(1)
            else -> trFirst.take(2) + ruFirst.take(3) + global
        }
    }

    suspend fun runAutoScan(
        context: Context,
        settings: RyanDpiSettings,
        onProgress: (String) -> Unit
    ): StrategyScanReport = withContext(Dispatchers.IO) {
        val candidates = getStrategyMatrix(settings.region)
        val targets = if (settings.region == RegionPreset.TURKEY) {
            listOf(
                "Discord API" to "https://discord.com/api/v10/gateway",
                "Phoenix Upd" to "https://updates.discord.com/",
                "Discord CDN" to "https://cdn.discordapp.com/",
                "Roblox" to "https://www.roblox.com/"
            )
        } else {
            listOf(
                "Discord API" to "https://discord.com/api/v10/gateway",
                "Phoenix Upd" to "https://updates.discord.com/",
                "Discord CDN" to "https://cdn.discordapp.com/",
                "YouTube" to "https://www.youtube.com/"
            )
        }

        val doh = DohDnsResolver(endpoints = settings.orderedDohEndpoints(), fallbackSocksPort = null)
        val results = mutableListOf<StrategyScanEntry>()

        try {
            candidates.forEachIndexed { idx, cand ->
                onProgress("Testing [${idx + 1}/${candidates.size}] ${cand.name}...")
                val entry = testSingleCandidate(context, settings, cand, targets, doh)
                results.add(entry)
                LogRepository.info("[StrategyScan] ${cand.name}: ${entry.passedCount}/${entry.totalCount} (${entry.avgLatencyMs}ms)")
            }
        } finally {
            runCatching { doh.close() }
        }

        val winner = results
            .filter { it.passedCount >= 3 }
            .sortedWith(compareByDescending<StrategyScanEntry> { it.passedCount }.thenBy { if (it.avgLatencyMs > 0) it.avgLatencyMs else Long.MAX_VALUE })
            .firstOrNull()
            ?: results.filter { it.passedCount > 0 }.maxByOrNull { it.passedCount }

        StrategyScanReport(entries = results, bestWinner = winner)
    }

    private suspend fun testSingleCandidate(
        context: Context,
        baseSettings: RyanDpiSettings,
        candidate: AndroidStrategyCandidate,
        targets: List<Pair<String, String>>,
        doh: DohDnsResolver
    ): StrategyScanEntry = coroutineScope {
        val port = runCatching { ServerSocket(0).use { it.localPort } }.getOrNull()
            ?: return@coroutineScope StrategyScanEntry(candidate, 0, targets.size, 0L, "No free test port")

        val testSettings = baseSettings.copy(
            bypassProfile = com.ryandpi.android.engine.BypassProfile.CUSTOM,
            customStrategyArgs = candidate.args
        )
        val mgr = CiadpiProcessManager(context)
        val startRes = mgr.start(testSettings, port)
        if (startRes.isFailure) {
            return@coroutineScope StrategyScanEntry(
                candidate, 0, targets.size, 0L,
                startRes.exceptionOrNull()?.message ?: "Engine failed"
            )
        }

        val dns = object : Dns {
            override fun lookup(hostname: String): List<InetAddress> {
                val ips = SelfTestEngine.queryAAddresses(doh, hostname)
                return ips.ifEmpty { Dns.SYSTEM.lookup(hostname) }
            }
        }

        val client = OkHttpClient.Builder()
            .proxy(Proxy(Proxy.Type.SOCKS, InetSocketAddress("127.0.0.1", port)))
            .dns(dns)
            .protocols(listOf(Protocol.HTTP_2, Protocol.HTTP_1_1))
            .connectionPool(ConnectionPool(4, 10, TimeUnit.SECONDS))
            .connectTimeout(4, TimeUnit.SECONDS)
            .readTimeout(5, TimeUnit.SECONDS)
            .followRedirects(true)
            .build()

        try {
            val probes = targets.map { (label, url) ->
                async(Dispatchers.IO) {
                    val t0 = System.nanoTime()
                    try {
                        val req = Request.Builder()
                            .url(url)
                            .header("User-Agent", "RyanPrivacy-Android/${BuildConfig.VERSION_NAME}")
                            .get()
                            .build()
                        client.newCall(req).execute().use { resp ->
                            val ok = resp.code in 200..499
                            val ms = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)
                            Triple(label, ok, ms)
                        }
                    } catch (_: Exception) {
                        Triple(label, false, 0L)
                    }
                }
            }.awaitAll()

            val passed = probes.count { it.second }
            val avgMs = probes.filter { it.second && it.third > 0L }.map { it.third }.average()
                .let { if (it.isNaN()) 0L else it.toLong() }
            val summary = probes.joinToString(" • ") { (lbl, ok, _) -> if (ok) "✓ $lbl" else "✕ $lbl" }
            StrategyScanEntry(candidate, passed, targets.size, avgMs, summary)
        } finally {
            runCatching { client.dispatcher.executorService.shutdown() }
            runCatching { client.connectionPool.evictAll() }
            mgr.stop()
        }
    }
}
