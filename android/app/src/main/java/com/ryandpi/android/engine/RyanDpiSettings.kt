package com.ryandpi.android.engine

import android.content.Context
import android.content.SharedPreferences
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.util.Locale

enum class RegionPreset {
    GLOBAL_UNIVERSAL,
    TURKEY,
    RUSSIA,
    BRAZIL
}

enum class BrazilTunnelMode {
    BUILTIN_WARP_MASQUE,
    CUSTOM_SOCKS5
}

enum class DnsMode {
    ENCRYPTED_DOH,
    DIRECT_NATIVE_DNS
}

enum class DohProvider(val displayName: String, val endpointUrl: String, val plainIp: String) {
    CLOUDFLARE("Cloudflare (1.1.1.1)", "https://1.1.1.1/dns-query", "1.1.1.1"),
    GOOGLE("Google (8.8.8.8)", "https://8.8.8.8/dns-query", "8.8.8.8"),
    QUAD9("Quad9 (9.9.9.9)", "https://9.9.9.9/dns-query", "9.9.9.9"),
    ADGUARD("AdGuard (94.140.14.14)", "https://94.140.14.14/dns-query", "94.140.14.14")
}

enum class BypassProfile {
    AUTO_UNIVERSAL,
    TURKEY_BTK,
    RUSSIA_TSPU,
    CLASSIC_BYEDPI,
    STRICT_ISP,
    CUSTOM
}

enum class SplitTunnelMode {
    EXCLUDE_SELECTED, // Unlock all apps except the excluded list
    ONLY_SELECTED     // Route ONLY checked apps (maximum battery & 0ms gaming ping)
}

data class ParsedSocksEndpoint(val host: String, val port: Int)

data class RyanDpiSettings(
    val isDarkTheme: Boolean = true,
    val language: String = "en",
    val regionConfigured: Boolean = false,
    val region: RegionPreset = RegionPreset.GLOBAL_UNIVERSAL,
    val brazilTunnel: BrazilTunnelMode = BrazilTunnelMode.BUILTIN_WARP_MASQUE,
    val brazilIncludeBrowsers: Boolean = false,
    val customSocksEndpoint: String = "",
    val customSocksUsername: String = "",
    val customSocksPassword: String = "",
    val dnsMode: DnsMode = DnsMode.ENCRYPTED_DOH,
    val dohProvider: DohProvider = DohProvider.CLOUDFLARE,
    val bypassProfile: BypassProfile = BypassProfile.AUTO_UNIVERSAL,
    val customStrategyArgs: String = AUTO_UNIVERSAL_STRATEGY,
    val udpBypass: Boolean = false,
    val discordScreenShareSafeMode: Boolean = true,
    val ipv6Enabled: Boolean = false,
    val permanentAlwaysOn: Boolean = false,
    val showLiveTrafficNotification: Boolean = false,
    val autoStartOnBoot: Boolean = false,
    val autoCheckUpdates: Boolean = true,
    val splitTunnelMode: SplitTunnelMode = SplitTunnelMode.EXCLUDE_SELECTED,
    val excludedPackages: Set<String> = emptySet(),
    val selectedOnlyPackages: Set<String> = emptySet(),
    val activeEngineMode: ActiveTunnelEngineMode = ActiveTunnelEngineMode.DPI_BYPASS,
    val activeStrategyLabel: String = ""
) {
    companion object {
        const val GATEWAY_PORT = 1080
        const val CIADPI_INTERNAL_PORT = 1081
        const val USQUE_SOCKS_PORT = 1082
        const val SINGBOX_SOCKS_PORT = 1089
        const val VIRTUAL_TUN_IPV4 = "10.10.10.1"
        const val VIRTUAL_DNS_IPV4 = "10.10.10.2"
        const val VIRTUAL_TUN_IPV6 = "fd00::1"
        // WebRTC & WireGuard safe MTU (1400 for DPI, 1280 for RyanVPN WireGuard/sing-box)
        const val TUN_MTU = 1400
        const val VPN_TUN_MTU = 1280

        val SUPPORTED_LANGUAGES = listOf("en", "tr", "pt", "ru", "fa", "id", "zh", "ar")

        // 10-stage Global Zero-Lag strategy (matches RyanDPI Windows & iOS v3.2.0 Unbound):
        // Dedicated --hosts :googlevideo.com fast-track FIRST for Russia YouTube videos, followed by 0ms Stage 1
        // (--tlsrec 1+s) + proven v3.1.6 Russia Discord/YouTube stages (--split 2 --disorder -1+s & --oob 1+s).
        const val AUTO_UNIVERSAL_STRATEGY =
            "--hosts :googlevideo.com --tlsrec 1+s --tlsrec -5+se --split 2 --disorder 1+s --split 4:14:3+s " +
                "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --split 2 --disoob 1+s --tlsrec -5+se --split 4:14:3+s " +
                "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --fake -1 --ttl 3 --fake-sni www.wikipedia.org --fake-tls-mod=rand --tlsrec -5+se --disorder 1+s --split 4:14:3+s " +
                "--auto=none --tlsrec 1+s --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --tlsrec 1+s --split 1 --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s " +
                "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
                "--auto=torst,redirect,ssl_err --split 1 --disorder 3+s --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err"

        // Ultra-lean 3-stage Turkey BTK strategy: 0ms Stage 1 + Superonline fallbacks (zero wasted Russia/Iran retries)
        const val TURKEY_BTK_STRATEGY =
            "--tlsrec 1+s --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --tlsrec 1+s --split 1 --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s " +
                "--auto=torst,redirect,ssl_err"

        const val RUSSIA_TSPU_STRATEGY =
            "--hosts :googlevideo.com --tlsrec 1+s --tlsrec -5+se --split 2 --disorder 1+s --split 4:14:3+s " +
                "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --split 2 --disoob 1+s --tlsrec -5+se --split 4:14:3+s " +
                "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --fake -1 --ttl 3 --fake-sni www.wikipedia.org --fake-tls-mod=rand --tlsrec -5+se --disorder 1+s --split 4:14:3+s " +
                "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --fake -1 --ttl 7 --fake-sni www.wikipedia.org --fake-tls-mod=rand --tlsrec -5+se --disorder 1+s --split 4:14:3+s " +
                "--auto=none --tlsrec 1+s --split 1 --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s " +
                "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
                "--auto=torst,redirect,ssl_err --split 1 --disorder 3+s --tlsrec -5+se --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err"

        const val CLASSIC_BYEDPI_STRATEGY =
            "--tlsrec 1+s --mod-http=h,d --auto=torst --split 1 --disorder 3+s"

        const val STRICT_ISP_STRATEGY =
            "--split 2 --disorder -1+s --tlsrec -5+se --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec -5+se " +
                "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
                "--auto=torst,redirect,ssl_err --split 1 --disorder 3+s --tlsrec -5+se --mod-http=h,d " +
                "--auto=torst,redirect,ssl_err"

        private const val PREFS_NAME = "ryandpi_settings"
        private const val SETTINGS_FILE = "ryandpi_settings.json"
        private const val RUNTIME_STATE_FILE = "ryandpi_runtime_state.json"
        private val fileIoLock = Any()

        fun normalizeLanguage(code: String?): String {
            val raw = code?.trim()?.lowercase(Locale.ROOT).orEmpty()
            return when {
                raw.startsWith("tr") -> "tr"
                raw.startsWith("pt") -> "pt"
                raw.startsWith("ru") -> "ru"
                raw.startsWith("fa") || raw.startsWith("pr") -> "fa"
                raw.startsWith("id") || raw.startsWith("in") -> "id"
                raw.startsWith("zh") || raw.startsWith("cn") -> "zh"
                raw.startsWith("ar") -> "ar"
                else -> "en"
            }
        }

        fun nextLanguage(current: String): String {
            val norm = normalizeLanguage(current)
            val idx = SUPPORTED_LANGUAGES.indexOf(norm).coerceAtLeast(0)
            return SUPPORTED_LANGUAGES[(idx + 1) % SUPPORTED_LANGUAGES.size]
        }

        fun parseSocksEndpoint(raw: String?): ParsedSocksEndpoint? {
            if (raw.isNullOrBlank()) return null
            val cleaned = raw.trim()
                .removePrefix("socks5://")
                .removePrefix("socks5h://")
                .trimEnd('/')
            val lastColon = cleaned.lastIndexOf(':')
            if (lastColon <= 0 || lastColon >= cleaned.length - 1) return null
            val host = cleaned.substring(0, lastColon).trim().trim('[', ']')
            val port = cleaned.substring(lastColon + 1).trim().toIntOrNull() ?: return null
            if (host.isBlank() || port !in 1..65535) return null
            return ParsedSocksEndpoint(host, port)
        }

        private fun writeAtomicJson(file: File, json: JSONObject) {
            synchronized(fileIoLock) {
                runCatching {
                    val tmp = File(file.parentFile, "${file.name}.tmp.${android.os.Process.myPid()}")
                    tmp.writeText(json.toString(), Charsets.UTF_8)
                    if (!tmp.renameTo(file)) {
                        tmp.copyTo(file, overwrite = true)
                        tmp.delete()
                    }
                }
            }
        }

        private fun readRuntimeState(context: Context): JSONObject {
            val file = File(context.filesDir, RUNTIME_STATE_FILE)
            if (file.exists()) {
                val parsed = runCatching { JSONObject(file.readText(Charsets.UTF_8)) }.getOrNull()
                if (parsed != null) return parsed
            }
            val legacyWants = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                .getBoolean("user_wants_connected", false)
            return JSONObject().put("user_wants_connected", legacyWants)
        }

        fun setUserWantsConnected(context: Context, wants: Boolean) {
            synchronized(fileIoLock) {
                val state = readRuntimeState(context)
                state.put("user_wants_connected", wants)
                if (!wants) {
                    state.put("revive_count", 0)
                    state.put("revive_window_start", 0L)
                }
                writeAtomicJson(File(context.filesDir, RUNTIME_STATE_FILE), state)
            }
            context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                .edit()
                .putBoolean("user_wants_connected", wants)
                .apply()
        }

        fun getUserWantsConnected(context: Context): Boolean {
            return readRuntimeState(context).optBoolean("user_wants_connected", false)
        }

        fun checkAndRecordReviveAttempt(
            context: Context,
            maxAttempts: Int = 5,
            windowMs: Long = 120_000L
        ): Boolean {
            synchronized(fileIoLock) {
                val state = readRuntimeState(context)
                val now = System.currentTimeMillis()
                val windowStart = state.optLong("revive_window_start", 0L)
                val count = if (now - windowStart > windowMs) 0 else state.optInt("revive_count", 0)
                if (count >= maxAttempts) return false
                state.put("revive_window_start", if (count == 0) now else windowStart)
                state.put("revive_count", count + 1)
                writeAtomicJson(File(context.filesDir, RUNTIME_STATE_FILE), state)
                return true
            }
        }

        fun toJsonObject(settings: RyanDpiSettings): JSONObject {
            return JSONObject().apply {
                put("dark_theme", settings.isDarkTheme)
                put("language", normalizeLanguage(settings.language))
                put("region_configured", settings.regionConfigured)
                put("region_preset", settings.region.name)
                put("brazil_tunnel", settings.brazilTunnel.name)
                put("brazil_include_browsers", settings.brazilIncludeBrowsers)
                put("custom_socks_endpoint", settings.customSocksEndpoint)
                put("custom_socks_user", settings.customSocksUsername)
                put("custom_socks_pass", settings.customSocksPassword)
                put("dns_mode", settings.dnsMode.name)
                put("doh_provider", settings.dohProvider.name)
                put("bypass_profile", settings.bypassProfile.name)
                put("custom_strategy", settings.customStrategyArgs)
                put("udp_bypass", settings.udpBypass)
                put("discord_screen_share_safe", settings.discordScreenShareSafeMode)
                put("ipv6_enabled", settings.ipv6Enabled)
                put("permanent_always_on", settings.permanentAlwaysOn)
                put("live_traffic_notification", settings.showLiveTrafficNotification)
                put("auto_start_boot", settings.autoStartOnBoot)
                put("auto_check_updates", settings.autoCheckUpdates)
                put("split_tunnel_mode", settings.splitTunnelMode.name)
                put("excluded_packages", JSONArray(settings.excludedPackages.toList()))
                put("selected_only_packages", JSONArray(settings.selectedOnlyPackages.toList()))
                put("active_engine_mode", settings.activeEngineMode.name)
                put("active_strategy_label", settings.activeStrategyLabel)
            }
        }

        fun fromJsonObject(obj: JSONObject, defaultLang: String = "en"): RyanDpiSettings {
            fun readSet(key: String): Set<String> {
                val arr = obj.optJSONArray(key) ?: return emptySet()
                val out = LinkedHashSet<String>(arr.length())
                for (i in 0 until arr.length()) {
                    val v = arr.optString(i, "")
                    if (v.isNotBlank()) out.add(v)
                }
                return out
            }
            val rawCustom = obj.optString("custom_strategy", AUTO_UNIVERSAL_STRATEGY)
                .takeIf { it.isNotBlank() } ?: AUTO_UNIVERSAL_STRATEGY
            return RyanDpiSettings(
                isDarkTheme = obj.optBoolean("dark_theme", true),
                language = normalizeLanguage(obj.optString("language", defaultLang)),
                regionConfigured = obj.optBoolean("region_configured", false),
                region = runCatching { RegionPreset.valueOf(obj.optString("region_preset", "")) }
                    .getOrDefault(RegionPreset.GLOBAL_UNIVERSAL),
                brazilTunnel = runCatching { BrazilTunnelMode.valueOf(obj.optString("brazil_tunnel", "")) }
                    .getOrDefault(BrazilTunnelMode.BUILTIN_WARP_MASQUE),
                brazilIncludeBrowsers = obj.optBoolean("brazil_include_browsers", false),
                customSocksEndpoint = obj.optString("custom_socks_endpoint", ""),
                customSocksUsername = obj.optString("custom_socks_user", ""),
                customSocksPassword = obj.optString("custom_socks_pass", ""),
                dnsMode = runCatching { DnsMode.valueOf(obj.optString("dns_mode", "")) }
                    .getOrDefault(DnsMode.ENCRYPTED_DOH),
                dohProvider = runCatching { DohProvider.valueOf(obj.optString("doh_provider", "")) }
                    .getOrDefault(DohProvider.CLOUDFLARE),
                bypassProfile = runCatching { BypassProfile.valueOf(obj.optString("bypass_profile", "")) }
                    .getOrDefault(BypassProfile.AUTO_UNIVERSAL),
                customStrategyArgs = rawCustom,
                udpBypass = obj.optBoolean("udp_bypass", false),
                discordScreenShareSafeMode = obj.optBoolean("discord_screen_share_safe", true),
                ipv6Enabled = obj.optBoolean("ipv6_enabled", false),
                permanentAlwaysOn = obj.optBoolean("permanent_always_on", false),
                showLiveTrafficNotification = obj.optBoolean("live_traffic_notification", false),
                autoStartOnBoot = obj.optBoolean("auto_start_boot", false),
                autoCheckUpdates = obj.optBoolean("auto_check_updates", true),
                splitTunnelMode = runCatching { SplitTunnelMode.valueOf(obj.optString("split_tunnel_mode", "")) }
                    .getOrDefault(SplitTunnelMode.EXCLUDE_SELECTED),
                excludedPackages = readSet("excluded_packages"),
                selectedOnlyPackages = readSet("selected_only_packages"),
                activeEngineMode = runCatching { ActiveTunnelEngineMode.valueOf(obj.optString("active_engine_mode", "")) }
                    .getOrDefault(ActiveTunnelEngineMode.DPI_BYPASS),
                activeStrategyLabel = obj.optString("active_strategy_label", "")
            )
        }

        fun load(context: Context): RyanDpiSettings {
            val defaultLang = normalizeLanguage(Locale.getDefault().language)
            val jsonFile = File(context.filesDir, SETTINGS_FILE)
            if (jsonFile.exists()) {
                val loaded = runCatching {
                    fromJsonObject(JSONObject(jsonFile.readText(Charsets.UTF_8)), defaultLang)
                }.getOrNull()
                if (loaded != null) return loaded
            }

            // One-time transparent migration from legacy SharedPreferences to cross-process atomic JSON
            val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            if (!prefs.getBoolean("perf_migrated_v321", false)) {
                val savedRegion = prefs.getString("region_preset", RegionPreset.GLOBAL_UNIVERSAL.name)
                val editor = prefs.edit()
                    .putBoolean("perf_migrated_v321", true)
                    .putBoolean("live_traffic_notification", false)
                if (savedRegion != RegionPreset.RUSSIA.name) {
                    editor.putBoolean("udp_bypass", false)
                }
                editor.apply()
            }
            val regionName = prefs.getString("region_preset", RegionPreset.GLOBAL_UNIVERSAL.name)
            val brTunnelName = prefs.getString("brazil_tunnel", BrazilTunnelMode.BUILTIN_WARP_MASQUE.name)
            val dnsModeName = prefs.getString("dns_mode", DnsMode.ENCRYPTED_DOH.name)
            val dohName = prefs.getString("doh_provider", DohProvider.CLOUDFLARE.name)
            val profileName = prefs.getString("bypass_profile", BypassProfile.AUTO_UNIVERSAL.name)
            val splitModeName = prefs.getString("split_tunnel_mode", SplitTunnelMode.EXCLUDE_SELECTED.name)
            val engineModeName = prefs.getString("active_engine_mode", ActiveTunnelEngineMode.DPI_BYPASS.name)
            val rawCustom = prefs.getString("custom_strategy", AUTO_UNIVERSAL_STRATEGY)
                ?.takeIf { it.isNotBlank() } ?: AUTO_UNIVERSAL_STRATEGY

            val migrated = RyanDpiSettings(
                isDarkTheme = prefs.getBoolean("dark_theme", true),
                language = normalizeLanguage(prefs.getString("language", defaultLang)),
                regionConfigured = prefs.getBoolean("region_configured", false),
                region = runCatching { RegionPreset.valueOf(regionName ?: "") }.getOrDefault(RegionPreset.GLOBAL_UNIVERSAL),
                brazilTunnel = runCatching { BrazilTunnelMode.valueOf(brTunnelName ?: "") }.getOrDefault(BrazilTunnelMode.BUILTIN_WARP_MASQUE),
                brazilIncludeBrowsers = prefs.getBoolean("brazil_include_browsers", false),
                customSocksEndpoint = prefs.getString("custom_socks_endpoint", "") ?: "",
                customSocksUsername = prefs.getString("custom_socks_user", "") ?: "",
                customSocksPassword = prefs.getString("custom_socks_pass", "") ?: "",
                dnsMode = runCatching { DnsMode.valueOf(dnsModeName ?: "") }.getOrDefault(DnsMode.ENCRYPTED_DOH),
                dohProvider = runCatching { DohProvider.valueOf(dohName ?: "") }.getOrDefault(DohProvider.CLOUDFLARE),
                bypassProfile = runCatching { BypassProfile.valueOf(profileName ?: "") }.getOrDefault(BypassProfile.AUTO_UNIVERSAL),
                customStrategyArgs = rawCustom,
                udpBypass = prefs.getBoolean("udp_bypass", false),
                discordScreenShareSafeMode = prefs.getBoolean("discord_screen_share_safe", true),
                ipv6Enabled = prefs.getBoolean("ipv6_enabled", false),
                permanentAlwaysOn = prefs.getBoolean("permanent_always_on", false),
                showLiveTrafficNotification = prefs.getBoolean("live_traffic_notification", false),
                autoStartOnBoot = prefs.getBoolean("auto_start_boot", false),
                autoCheckUpdates = prefs.getBoolean("auto_check_updates", true),
                splitTunnelMode = runCatching { SplitTunnelMode.valueOf(splitModeName ?: "") }.getOrDefault(SplitTunnelMode.EXCLUDE_SELECTED),
                excludedPackages = prefs.getStringSet("excluded_packages", emptySet())?.toSet() ?: emptySet(),
                selectedOnlyPackages = prefs.getStringSet("selected_only_packages", emptySet())?.toSet() ?: emptySet(),
                activeEngineMode = runCatching { ActiveTunnelEngineMode.valueOf(engineModeName ?: "") }.getOrDefault(ActiveTunnelEngineMode.DPI_BYPASS),
                activeStrategyLabel = prefs.getString("active_strategy_label", "") ?: ""
            )
            writeAtomicJson(jsonFile, toJsonObject(migrated))
            return migrated
        }

        fun save(context: Context, settings: RyanDpiSettings) {
            writeAtomicJson(File(context.filesDir, SETTINGS_FILE), toJsonObject(settings))
            val prefs: SharedPreferences = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            prefs.edit()
                .putBoolean("dark_theme", settings.isDarkTheme)
                .putString("language", normalizeLanguage(settings.language))
                .putBoolean("region_configured", settings.regionConfigured)
                .putString("region_preset", settings.region.name)
                .putString("brazil_tunnel", settings.brazilTunnel.name)
                .putBoolean("brazil_include_browsers", settings.brazilIncludeBrowsers)
                .putString("custom_socks_endpoint", settings.customSocksEndpoint)
                .putString("custom_socks_user", settings.customSocksUsername)
                .putString("custom_socks_pass", settings.customSocksPassword)
                .putString("dns_mode", settings.dnsMode.name)
                .putString("doh_provider", settings.dohProvider.name)
                .putString("bypass_profile", settings.bypassProfile.name)
                .putString("custom_strategy", settings.customStrategyArgs)
                .putBoolean("udp_bypass", settings.udpBypass)
                .putBoolean("discord_screen_share_safe", settings.discordScreenShareSafeMode)
                .putBoolean("ipv6_enabled", settings.ipv6Enabled)
                .putBoolean("permanent_always_on", settings.permanentAlwaysOn)
                .putBoolean("live_traffic_notification", settings.showLiveTrafficNotification)
                .putBoolean("auto_start_boot", settings.autoStartOnBoot)
                .putBoolean("auto_check_updates", settings.autoCheckUpdates)
                .putString("split_tunnel_mode", settings.splitTunnelMode.name)
                .putStringSet("excluded_packages", settings.excludedPackages)
                .putStringSet("selected_only_packages", settings.selectedOnlyPackages)
                .putString("active_engine_mode", settings.activeEngineMode.name)
                .putString("active_strategy_label", settings.activeStrategyLabel)
                .apply()
        }
    }

    fun withRegionPreset(selected: RegionPreset): RyanDpiSettings {
        return when (selected) {
            RegionPreset.TURKEY -> copy(
                region = selected,
                regionConfigured = true,
                bypassProfile = BypassProfile.TURKEY_BTK,
                dnsMode = DnsMode.ENCRYPTED_DOH,
                udpBypass = false
            )
            RegionPreset.RUSSIA -> copy(
                region = selected,
                regionConfigured = true,
                bypassProfile = BypassProfile.RUSSIA_TSPU,
                dnsMode = DnsMode.ENCRYPTED_DOH,
                udpBypass = true
            )
            RegionPreset.BRAZIL -> copy(
                region = selected,
                regionConfigured = true,
                dnsMode = DnsMode.DIRECT_NATIVE_DNS
            )
            RegionPreset.GLOBAL_UNIVERSAL -> copy(
                region = selected,
                regionConfigured = true,
                bypassProfile = BypassProfile.AUTO_UNIVERSAL,
                dnsMode = DnsMode.ENCRYPTED_DOH,
                udpBypass = false
            )
        }
    }

    fun activeCiadpiPort(): Int {
        return if (dnsMode == DnsMode.ENCRYPTED_DOH) CIADPI_INTERNAL_PORT else GATEWAY_PORT
    }

    fun activeStrategyString(): String {
        return when (bypassProfile) {
            BypassProfile.AUTO_UNIVERSAL -> AUTO_UNIVERSAL_STRATEGY
            BypassProfile.TURKEY_BTK -> TURKEY_BTK_STRATEGY
            BypassProfile.RUSSIA_TSPU -> RUSSIA_TSPU_STRATEGY
            BypassProfile.CLASSIC_BYEDPI -> CLASSIC_BYEDPI_STRATEGY
            BypassProfile.STRICT_ISP -> STRICT_ISP_STRATEGY
            BypassProfile.CUSTOM -> customStrategyArgs.takeIf { it.isNotBlank() } ?: AUTO_UNIVERSAL_STRATEGY
        }
    }

    fun buildCiadpiArgList(listenPort: Int = activeCiadpiPort()): List<String> {
        // Healthy mobile connection ceiling (-c 512, ByeDPI default) prevents Wi-Fi connection starvation across apps
        val args = mutableListOf(
            "-i", "127.0.0.1",
            "-p", listenPort.toString(),
            "-c", "512",
            "-b", "16384",
            "-u", "86400",
            "-T", "2",
            "-L", "3"
        )
        val tokens = activeStrategyString()
            .replace('\r', ' ')
            .replace('\n', ' ')
            .trim()
            .split(Regex("\\s+"))
            .filter { it.isNotBlank() }
            .toMutableList()

        // Attach UDP fake (-a 1) inside the general --auto=none group ONLY when udpBypass=true
        // AND discordScreenShareSafeMode=false (never corrupt WebRTC video UDP when Screen Share Safe Mode is ON!)
        if (udpBypass && !discordScreenShareSafeMode && !tokens.contains("-a")) {
            val autoNoneIdx = tokens.indexOf("--auto=none")
            if (autoNoneIdx >= 0) {
                tokens.add(autoNoneIdx + 1, "-a")
                tokens.add(autoNoneIdx + 2, "1")
            } else {
                args.add("-a")
                args.add("1")
            }
        }
        args.addAll(tokens)
        return args
    }

    fun orderedDohEndpoints(): List<String> {
        val primary = dohProvider.endpointUrl
        val fallbacks = listOf(
            DohProvider.CLOUDFLARE.endpointUrl,
            DohProvider.GOOGLE.endpointUrl,
            DohProvider.QUAD9.endpointUrl,
            DohProvider.ADGUARD.endpointUrl
        )
        return (listOf(primary) + fallbacks).distinct()
    }
}
