package com.ryandpi.android.vpn

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.util.UUID

/**
 * Atomic JSON profile store for Android RyanVPN (private app filesDir only — never shared/committed).
 * Readable seamlessly by both the UI process and the isolated `:vpn` process.
 */
object VpnProfileRepository {
    private const val STORE_FILE = "ryanvpn_profiles.json"

    data class ProfileStoreState(
        val selectedProfileId: String = "",
        val profiles: List<AndroidVpnProfile> = emptyList()
    )

    fun load(context: Context): ProfileStoreState {
        return runCatching {
            val file = File(context.filesDir, STORE_FILE)
            if (!file.exists()) return ProfileStoreState()
            val root = JSONObject(file.readText(Charsets.UTF_8))
            val selectedId = root.optString("selectedProfileId", "")
            val arr = root.optJSONArray("profiles") ?: JSONArray()
            val list = ArrayList<AndroidVpnProfile>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val proto = runCatching { VpnProtocolType.valueOf(o.optString("protocol", "WIREGUARD")) }
                    .getOrDefault(VpnProtocolType.WIREGUARD)
                list.add(
                    AndroidVpnProfile(
                        id = o.optString("id", UUID.randomUUID().toString()),
                        displayName = o.optString("displayName", "VPN Profile"),
                        protocol = proto,
                        countryCode = o.optString("countryCode", "XX"),
                        endpointHost = o.optString("endpointHost", ""),
                        endpointPort = o.optInt("endpointPort", 51820),
                        rawConfig = o.optString("rawConfig", ""),
                        lastPingMs = o.optLong("lastPingMs", -1L),
                        lastExitIp = o.optString("lastExitIp", ""),
                        lastExitCountry = o.optString("lastExitCountry", ""),
                        handshakeVerified = o.optBoolean("handshakeVerified", false),
                        lastHealthError = o.optString("lastHealthError", "")
                    )
                )
            }
            val effectiveSelected = if (list.any { it.id == selectedId }) selectedId else list.firstOrNull()?.id.orEmpty()
            ProfileStoreState(selectedProfileId = effectiveSelected, profiles = list)
        }.getOrDefault(ProfileStoreState())
    }

    fun save(context: Context, state: ProfileStoreState) {
        runCatching {
            val arr = JSONArray()
            for (p in state.profiles) {
                arr.put(JSONObject().apply {
                    put("id", p.id)
                    put("displayName", p.displayName)
                    put("protocol", p.protocol.name)
                    put("countryCode", p.countryCode)
                    put("endpointHost", p.endpointHost)
                    put("endpointPort", p.endpointPort)
                    put("rawConfig", p.rawConfig)
                    put("lastPingMs", p.lastPingMs)
                    put("lastExitIp", p.lastExitIp)
                    put("lastExitCountry", p.lastExitCountry)
                    put("handshakeVerified", p.handshakeVerified)
                    put("lastHealthError", p.lastHealthError)
                })
            }
            val root = JSONObject().apply {
                put("selectedProfileId", state.selectedProfileId)
                put("profiles", arr)
            }
            val tmp = File(context.filesDir, "$STORE_FILE.tmp")
            val dst = File(context.filesDir, STORE_FILE)
            tmp.writeText(root.toString(2), Charsets.UTF_8)
            if (!tmp.renameTo(dst)) {
                tmp.copyTo(dst, overwrite = true)
                tmp.delete()
            }
        }
    }

    fun importRaw(context: Context, rawText: String, suggestedName: String = ""): Result<Pair<ProfileStoreState, AndroidVpnProfile>> {
        val parsedRes = VpnConfigParser.parseAny(rawText, suggestedName)
        if (parsedRes.isFailure) return Result.failure(parsedRes.exceptionOrNull()!!)
        val parsed = parsedRes.getOrThrow()

        val cur = load(context)
        val profile = AndroidVpnProfile(
            id = UUID.randomUUID().toString(),
            displayName = parsed.displayName,
            protocol = parsed.protocol,
            countryCode = parsed.countryCode,
            endpointHost = parsed.endpointHost,
            endpointPort = parsed.endpointPort,
            rawConfig = parsed.rawConfig
        )
        val next = cur.copy(
            selectedProfileId = cur.selectedProfileId.ifBlank { profile.id },
            profiles = cur.profiles + profile
        )
        save(context, next)
        return Result.success(next to profile)
    }

    fun delete(context: Context, profileId: String): ProfileStoreState {
        val cur = load(context)
        val remaining = cur.profiles.filterNot { it.id == profileId }
        val nextSel = if (cur.selectedProfileId == profileId) remaining.firstOrNull()?.id.orEmpty() else cur.selectedProfileId
        val next = ProfileStoreState(selectedProfileId = nextSel, profiles = remaining)
        save(context, next)
        return next
    }

    fun select(context: Context, profileId: String): ProfileStoreState {
        val cur = load(context)
        val next = cur.copy(selectedProfileId = profileId)
        save(context, next)
        return next
    }

    fun updateHealth(context: Context, result: VpnProfileHealthResult): ProfileStoreState {
        val cur = load(context)
        val updated = cur.profiles.map { p ->
            if (p.id != result.profileId) p
            else p.copy(
                lastPingMs = if (result.handshakePassed) result.latencyMs else -1L,
                lastExitIp = result.exitIp,
                lastExitCountry = result.exitCountry,
                countryCode = if (result.exitCountry.length == 2) result.exitCountry else p.countryCode,
                handshakeVerified = result.handshakePassed,
                lastHealthError = if (result.handshakePassed) "" else result.detail
            )
        }
        val next = cur.copy(profiles = updated)
        save(context, next)
        return next
    }
}
