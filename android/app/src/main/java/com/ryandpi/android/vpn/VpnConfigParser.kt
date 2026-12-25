package com.ryandpi.android.vpn

import org.json.JSONArray
import org.json.JSONObject
import java.net.URI
import java.net.URLDecoder
import java.util.Locale

/**
 * Unified, pure, unit-testable Android VPN parser & sing-box 1.14+ config generator supporting:
 *  - Standard WireGuard (.conf) with safe MTU=1280 & PersistentKeepalive=25 defaults
 *  - AmneziaWG (.conf with Jc/Jmin/Jmax/S1/S2/H1-H4 TSPU bypass obfuscation)
 *  - VLESS + Reality / TLS (vless:// URI or sing-box JSON)
 *  - Hysteria2 (hysteria2:// / hy2:// URI or sing-box JSON)
 */
object VpnConfigParser {

    private val COUNTRY_PREFIX_REGEX = Regex("""(?:^|[^A-Za-z])(NL|DE|US|GB|UK|FR|JP|PL|RO|CH|SE|FI|NO|CA|SG|TR|RU|BR|UA|ES|IT|AT|CZ|HK|KR|AU)[-_#\s]""")

    fun parseAny(rawText: String, suggestedName: String = ""): Result<ParsedAnyVpnProfile> {
        val trimmed = rawText.trim()
        if (trimmed.isEmpty()) {
            return Result.failure(IllegalArgumentException("Configuration input is empty."))
        }
        return when {
            trimmed.startsWith("vless://", ignoreCase = true) -> parseVlessUri(trimmed, suggestedName)
            trimmed.startsWith("hysteria2://", ignoreCase = true) ||
                trimmed.startsWith("hy2://", ignoreCase = true) -> parseHysteria2Uri(trimmed, suggestedName)
            trimmed.startsWith("{") -> parseSingBoxJson(trimmed, suggestedName)
            else -> parseWireGuardOrAmneziaConf(trimmed, suggestedName)
        }
    }

    fun parseWireGuardOrAmneziaConf(rawConf: String, suggestedName: String = ""): Result<ParsedAnyVpnProfile> {
        var section = ""
        var privateKey = ""
        val addresses = mutableListOf<String>()
        val dnsServers = mutableListOf<String>()
        var mtu = 1280
        var publicKey = ""
        var presharedKey: String? = null
        val allowedIps = mutableListOf<String>()
        var endpointRaw = ""
        var keepalive = 25
        var detectedTag = ""

        var jc = 0
        var jmin = 40
        var jmax = 70
        var s1 = 0
        var s2 = 0
        var h1 = 1L
        var h2 = 2L
        var h3 = 3L
        var h4 = 4L

        for (rawLine in rawConf.lines()) {
            val line = rawLine.trim()
            if (line.isEmpty()) continue
            if (line.startsWith("#") || line.startsWith(";")) {
                val comment = line.trimStart('#', ';').trim()
                if (detectedTag.isEmpty() && comment.isNotBlank() &&
                    !comment.startsWith("Key for", ignoreCase = true) &&
                    !comment.startsWith("Bouncing", ignoreCase = true) &&
                    !comment.startsWith("NAT-PMP", ignoreCase = true) &&
                    !comment.startsWith("VPN Accelerator", ignoreCase = true) &&
                    !comment.startsWith("Uncomment", ignoreCase = true) &&
                    !comment.startsWith("Endpoint", ignoreCase = true)
                ) {
                    detectedTag = comment.take(48)
                }
                continue
            }
            if (line.startsWith("[") && line.endsWith("]")) {
                section = line.substring(1, line.length - 1).trim().lowercase(Locale.ROOT)
                continue
            }
            val eqIdx = line.indexOf('=')
            if (eqIdx <= 0) continue
            val key = line.substring(0, eqIdx).trim().lowercase(Locale.ROOT)
            val value = line.substring(eqIdx + 1).trim()

            when (section) {
                "interface" -> when (key) {
                    "privatekey" -> privateKey = value
                    "address" -> value.split(',').map { it.trim() }.filter { it.isNotEmpty() }.forEach {
                        addresses.add(if (it.contains('/')) it else if (it.contains(':')) "$it/128" else "$it/32")
                    }
                    "dns" -> value.split(',').map { it.trim() }.filter { it.isNotEmpty() }.forEach { dnsServers.add(it) }
                    "mtu" -> value.toIntOrNull()?.let { mtu = it.coerceIn(1280, 1420) }
                    "jc" -> jc = (value.toIntOrNull() ?: 0).coerceIn(0, 12)
                    "jmin" -> jmin = (value.toIntOrNull() ?: 40).coerceIn(0, 1280)
                    "jmax" -> jmax = (value.toIntOrNull() ?: 70).coerceIn(0, 1280)
                    "s1" -> s1 = (value.toIntOrNull() ?: 0).coerceIn(0, 1132)
                    "s2" -> s2 = (value.toIntOrNull() ?: 0).coerceIn(0, 1188)
                    "h1" -> value.toLongOrNull()?.let { if (it > 0L) h1 = it }
                    "h2" -> value.toLongOrNull()?.let { if (it > 0L) h2 = it }
                    "h3" -> value.toLongOrNull()?.let { if (it > 0L) h3 = it }
                    "h4" -> value.toLongOrNull()?.let { if (it > 0L) h4 = it }
                }
                "peer" -> when (key) {
                    "publickey" -> publicKey = value
                    "presharedkey" -> if (value.isNotEmpty()) presharedKey = value
                    "allowedips" -> value.split(',').map { it.trim() }.filter { it.isNotEmpty() }.forEach { allowedIps.add(it) }
                    "endpoint" -> endpointRaw = value
                    "persistentkeepalive" -> value.toIntOrNull()?.let { if (it > 0) keepalive = it }
                }
            }
        }

        if (privateKey.isBlank()) return Result.failure(IllegalArgumentException("WireGuard .conf is missing [Interface] PrivateKey."))
        if (addresses.isEmpty()) return Result.failure(IllegalArgumentException("WireGuard .conf is missing [Interface] Address."))
        if (publicKey.isBlank()) return Result.failure(IllegalArgumentException("WireGuard .conf is missing [Peer] PublicKey."))
        if (endpointRaw.isBlank()) return Result.failure(IllegalArgumentException("WireGuard .conf is missing [Peer] Endpoint."))

        val (epHost, epPort) = splitHostPort(endpointRaw)
            ?: return Result.failure(IllegalArgumentException("Invalid WireGuard Endpoint '$endpointRaw'."))

        if (allowedIps.isEmpty()) {
            allowedIps.add("0.0.0.0/0")
            allowedIps.add("::/0")
        }
        val fixedJmax = jmax.coerceAtLeast(jmin)
        val awg = AmneziaWgParams(jc = jc, jmin = jmin, jmax = fixedJmax, s1 = s1, s2 = s2, h1 = h1, h2 = h2, h3 = h3, h4 = h4)
        val proto = if (awg.isEnabled) VpnProtocolType.AMNEZIA_WG else VpnProtocolType.WIREGUARD

        val wg = ParsedWireGuardConfig(
            privateKey = privateKey,
            addresses = addresses,
            dnsServers = dnsServers.ifEmpty { listOf("1.1.1.1") },
            mtu = mtu.coerceIn(1280, 1420),
            publicKey = publicKey,
            presharedKey = presharedKey,
            allowedIps = allowedIps,
            endpointHost = epHost,
            endpointPort = epPort,
            persistentKeepalive = if (keepalive > 0) keepalive else 25,
            detectedServerTag = detectedTag,
            amneziaWg = awg
        )

        val cleanSuggested = suggestedName.substringBeforeLast('.').trim()
        val label = detectedTag.ifBlank { cleanSuggested.ifBlank { epHost } }
        val cc = detectCountryCode("$detectedTag $suggestedName")

        return Result.success(
            ParsedAnyVpnProfile(
                protocol = proto,
                displayName = label,
                countryCode = cc,
                endpointHost = epHost,
                endpointPort = epPort,
                hasDualStack = wg.hasDualStack,
                rawConfig = rawConf.trim(),
                wireGuard = wg
            )
        )
    }

    fun parseVlessUri(uriText: String, suggestedName: String = ""): Result<ParsedAnyVpnProfile> {
        val firstLine = uriText.lines().firstOrNull { it.isNotBlank() }?.trim()
            ?: return Result.failure(IllegalArgumentException("Empty VLESS URI."))
        val uri = runCatching { URI(firstLine) }.getOrNull()
            ?: return Result.failure(IllegalArgumentException("Invalid vless:// URI syntax."))

        val uuid = decodeUrlPart(uri.rawUserInfo.orEmpty()).trim()
        val host = (uri.host ?: "").trim().trim('[', ']')
        val port = if (uri.port > 0) uri.port else 443
        if (uuid.isBlank()) return Result.failure(IllegalArgumentException("VLESS URI is missing UUID."))
        if (host.isBlank()) return Result.failure(IllegalArgumentException("VLESS URI is missing server host."))

        val q = parseQuery(uri.rawQuery)
        val security = (q["security"] ?: "reality").lowercase(Locale.ROOT)
        val sni = q["sni"] ?: q["servername"] ?: host
        val pbk = q["pbk"] ?: q["publickey"] ?: ""
        val sid = q["sid"] ?: q["shortid"] ?: ""
        val fp = q["fp"]?.ifBlank { "chrome" } ?: "chrome"
        val flow = q["flow"] ?: ""
        val netType = (q["type"] ?: "tcp").lowercase(Locale.ROOT)
        val tag = decodeUrlPart(uri.rawFragment.orEmpty()).trim()

        val out = JSONObject().apply {
            put("type", "vless")
            put("tag", "proxy-active")
            put("server", host)
            put("server_port", port)
            put("uuid", uuid)
            if (flow.isNotBlank()) put("flow", flow)
        }

        if (security == "reality") {
            if (pbk.isBlank()) return Result.failure(IllegalArgumentException("VLESS Reality URI is missing public key (pbk=...)."))
            out.put("tls", JSONObject().apply {
                put("enabled", true)
                put("server_name", sni)
                put("utls", JSONObject().apply {
                    put("enabled", true)
                    put("fingerprint", fp)
                })
                put("reality", JSONObject().apply {
                    put("enabled", true)
                    put("public_key", pbk)
                    put("short_id", sid)
                })
            })
        } else if (security == "tls") {
            val tls = JSONObject().apply {
                put("enabled", true)
                put("server_name", sni)
                if (fp.isNotBlank()) {
                    put("utls", JSONObject().apply {
                        put("enabled", true)
                        put("fingerprint", fp)
                    })
                }
                if (q["allowinsecure"] == "1" || q["insecure"] == "1") {
                    put("insecure", true)
                }
            }
            out.put("tls", tls)
        }

        when (netType) {
            "ws" -> out.put("transport", JSONObject().apply {
                put("type", "ws")
                put("path", q["path"] ?: "/")
                val wsHost = q["host"] ?: sni
                if (wsHost.isNotBlank()) put("headers", JSONObject().put("Host", wsHost))
            })
            "grpc" -> out.put("transport", JSONObject().apply {
                put("type", "grpc")
                put("service_name", q["servicename"] ?: q["path"] ?: "")
            })
        }

        val label = tag.ifBlank { suggestedName.substringBeforeLast('.').ifBlank { host } }
        return Result.success(
            ParsedAnyVpnProfile(
                protocol = VpnProtocolType.VLESS_REALITY,
                displayName = label,
                countryCode = detectCountryCode("$tag $suggestedName"),
                endpointHost = host,
                endpointPort = port,
                hasDualStack = true,
                rawConfig = firstLine,
                singBoxOutboundJson = out.toString()
            )
        )
    }

    fun parseHysteria2Uri(uriText: String, suggestedName: String = ""): Result<ParsedAnyVpnProfile> {
        val firstLine = uriText.lines().firstOrNull { it.isNotBlank() }?.trim()
            ?: return Result.failure(IllegalArgumentException("Empty Hysteria2 URI."))
        val uri = runCatching { URI(firstLine) }.getOrNull()
            ?: return Result.failure(IllegalArgumentException("Invalid hysteria2:// URI syntax."))

        val password = decodeUrlPart(uri.rawUserInfo.orEmpty()).trim()
        val host = (uri.host ?: "").trim().trim('[', ']')
        val port = if (uri.port > 0) uri.port else 443
        if (password.isBlank()) return Result.failure(IllegalArgumentException("Hysteria2 URI is missing password."))
        if (host.isBlank()) return Result.failure(IllegalArgumentException("Hysteria2 URI is missing server host."))

        val q = parseQuery(uri.rawQuery)
        val sni = q["sni"] ?: host
        val obfs = q["obfs"] ?: ""
        val obfsPass = q["obfs-password"] ?: ""
        val insecure = q["insecure"] == "1" || q["allowinsecure"] == "1" || q["insecure"].equals("true", ignoreCase = true)
        val tag = decodeUrlPart(uri.rawFragment.orEmpty()).trim()

        val out = JSONObject().apply {
            put("type", "hysteria2")
            put("tag", "proxy-active")
            put("server", host)
            put("server_port", port)
            put("password", password)
            put("tls", JSONObject().apply {
                put("enabled", true)
                put("server_name", sni)
                put("insecure", insecure)
            })
            if (obfs.isNotBlank()) {
                put("obfs", JSONObject().apply {
                    put("type", obfs)
                    put("password", obfsPass)
                })
            }
            q["upmbps"]?.toIntOrNull()?.takeIf { it > 0 }?.let { put("up_mbps", it) }
            q["downmbps"]?.toIntOrNull()?.takeIf { it > 0 }?.let { put("down_mbps", it) }
        }

        val label = tag.ifBlank { suggestedName.substringBeforeLast('.').ifBlank { host } }
        return Result.success(
            ParsedAnyVpnProfile(
                protocol = VpnProtocolType.HYSTERIA2,
                displayName = label,
                countryCode = detectCountryCode("$tag $suggestedName"),
                endpointHost = host,
                endpointPort = port,
                hasDualStack = true,
                rawConfig = firstLine,
                singBoxOutboundJson = out.toString()
            )
        )
    }

    fun parseSingBoxJson(jsonText: String, suggestedName: String = ""): Result<ParsedAnyVpnProfile> {
        return runCatching {
            val root = JSONObject(jsonText)
            var outObj = root
            if (!root.has("type") && root.has("outbounds")) {
                val arr = root.getJSONArray("outbounds")
                var found: JSONObject? = null
                for (i in 0 until arr.length()) {
                    val item = arr.optJSONObject(i) ?: continue
                    val t = item.optString("type", "").lowercase(Locale.ROOT)
                    if (t == "vless" || t == "hysteria2") {
                        found = item
                        break
                    }
                }
                outObj = found ?: throw IllegalArgumentException("JSON does not contain a 'vless' or 'hysteria2' outbound.")
            }
            val typeStr = outObj.optString("type", "").lowercase(Locale.ROOT)
            val proto = when (typeStr) {
                "vless" -> VpnProtocolType.VLESS_REALITY
                "hysteria2" -> VpnProtocolType.HYSTERIA2
                else -> throw IllegalArgumentException("Unsupported JSON outbound type '$typeStr'. Expected 'vless' or 'hysteria2'.")
            }
            val host = outObj.optString("server", "").trim()
            val port = outObj.optInt("server_port", 443)
            if (host.isBlank()) throw IllegalArgumentException("JSON outbound is missing 'server'.")
            val tag = outObj.optString("tag", "").ifBlank { suggestedName.substringBeforeLast('.').ifBlank { host } }

            val copy = JSONObject(outObj.toString()).put("tag", "proxy-active")
            ParsedAnyVpnProfile(
                protocol = proto,
                displayName = tag,
                countryCode = detectCountryCode("$tag $suggestedName"),
                endpointHost = host,
                endpointPort = port,
                hasDualStack = true,
                rawConfig = jsonText.trim(),
                singBoxOutboundJson = copy.toString()
            )
        }
    }

    /**
     * Generates a schema-validated sing-box 1.14+ JSON config for Android userspace SOCKS5 tunneling
     * (paired with hev-socks5-tunnel.aar inside the isolated :vpn process).
     * Enforces safe WireGuard MTU=1280 and PersistentKeepalive=25 defaults.
     */
    fun buildSingBoxSocksConfigJson(
        parsed: ParsedAnyVpnProfile,
        socksListenPort: Int,
        awgLocalRelayPort: Int? = null
    ): String {
        val root = JSONObject()
        root.put("log", JSONObject().put("level", "warn").put("timestamp", true))

        val inbounds = JSONArray().put(
            JSONObject().apply {
                put("type", "socks")
                put("tag", "socks-in")
                put("listen", "127.0.0.1")
                put("listen_port", socksListenPort)
            }
        )
        root.put("inbounds", inbounds)

        val mainTag: String
        val vpnDnsIp: String
        val outbounds = JSONArray()

        if (parsed.wireGuard != null) {
            val wg = parsed.wireGuard
            mainTag = "wg-active"
            vpnDnsIp = wg.dnsServers.firstOrNull { !it.contains(':') } ?: "1.1.1.1"

            val peerHost = if (awgLocalRelayPort != null) "127.0.0.1" else wg.endpointHost
            val peerPort = awgLocalRelayPort ?: wg.endpointPort

            val peer = JSONObject().apply {
                put("address", peerHost)
                put("port", peerPort)
                put("public_key", wg.publicKey)
                put("allowed_ips", JSONArray(wg.allowedIps))
                if (!wg.presharedKey.isNullOrBlank()) put("pre_shared_key", wg.presharedKey)
                put("persistent_keepalive_interval", if (wg.persistentKeepalive > 0) wg.persistentKeepalive else 25)
            }

            val endpoint = JSONObject().apply {
                put("type", "wireguard")
                put("tag", mainTag)
                put("mtu", wg.mtu.coerceIn(1280, 1420))
                put("address", JSONArray(wg.addresses))
                put("private_key", wg.privateKey)
                put("peers", JSONArray().put(peer))
                put("detour", "direct-wg")
            }
            root.put("endpoints", JSONArray().put(endpoint))

            outbounds.put(JSONObject().put("type", "direct").put("tag", "direct"))
            outbounds.put(JSONObject().put("type", "direct").put("tag", "direct-wg").put("connect_timeout", "10s"))
        } else {
            mainTag = "proxy-active"
            vpnDnsIp = "1.1.1.1"
            val outObj = JSONObject(parsed.singBoxOutboundJson ?: throw IllegalStateException("Missing sing-box outbound JSON"))
            outObj.put("tag", mainTag)
            outbounds.put(outObj)
            outbounds.put(JSONObject().put("type", "direct").put("tag", "direct"))
        }
        root.put("outbounds", outbounds)

        val dnsServers = JSONArray().apply {
            put(JSONObject().put("type", "udp").put("tag", "vpn-dns").put("server", vpnDnsIp).put("detour", mainTag))
            put(JSONObject().put("type", "udp").put("tag", "local-dns").put("server", "1.1.1.1"))
        }
        root.put("dns", JSONObject().put("servers", dnsServers).put("final", "vpn-dns"))

        val rules = JSONArray().apply {
            put(JSONObject().put("action", "sniff"))
            put(JSONObject().put("protocol", "dns").put("action", "hijack-dns"))
        }
        val endpointIsIp = isLiteralIp(parsed.endpointHost)
        val route = JSONObject().apply {
            put("rules", rules)
            put("final", mainTag)
            put("default_domain_resolver", if (endpointIsIp) "vpn-dns" else "local-dns")
        }
        root.put("route", route)

        return root.toString(2)
    }

    internal fun detectCountryCode(hint: String): String {
        val m = COUNTRY_PREFIX_REGEX.find(hint.uppercase(Locale.ROOT)) ?: return "XX"
        val raw = m.groupValues[1]
        return if (raw == "UK") "GB" else raw
    }

    private fun splitHostPort(raw: String): Pair<String, Int>? {
        val s = raw.trim()
        if (s.startsWith("[")) {
            val close = s.indexOf(']')
            if (close <= 1 || close + 2 >= s.length || s[close + 1] != ':') return null
            val host = s.substring(1, close)
            val port = s.substring(close + 2).toIntOrNull() ?: return null
            return if (port in 1..65535) host to port else null
        }
        val colon = s.lastIndexOf(':')
        if (colon <= 0 || colon >= s.length - 1) return null
        val host = s.substring(0, colon).trim()
        val port = s.substring(colon + 1).trim().toIntOrNull() ?: return null
        return if (host.isNotBlank() && port in 1..65535) host to port else null
    }

    private fun parseQuery(rawQuery: String?): Map<String, String> {
        if (rawQuery.isNullOrBlank()) return emptyMap()
        val map = LinkedHashMap<String, String>()
        for (part in rawQuery.split('&')) {
            val eq = part.indexOf('=')
            if (eq <= 0) continue
            val k = decodeUrlPart(part.substring(0, eq)).trim().lowercase(Locale.ROOT)
            val v = decodeUrlPart(part.substring(eq + 1)).trim()
            map[k] = v
        }
        return map
    }

    private fun decodeUrlPart(s: String): String {
        return runCatching { URLDecoder.decode(s.replace("+", "%2B"), "UTF-8") }.getOrDefault(s)
    }

    private fun isLiteralIp(host: String): Boolean {
        val h = host.trim()
        if (h.contains(':')) return true
        val parts = h.split('.')
        return parts.size == 4 && parts.all { it.toIntOrNull()?.let { n -> n in 0..255 } == true }
    }
}
