package com.ryandpi.android

import com.ryandpi.android.engine.BrazilTunnelMode
import com.ryandpi.android.engine.BypassProfile
import com.ryandpi.android.engine.DnsMode
import com.ryandpi.android.engine.DohDnsResolver
import com.ryandpi.android.engine.DohProvider
import com.ryandpi.android.engine.RegionPreset
import com.ryandpi.android.engine.RyanDpiSettings
import com.ryandpi.android.engine.RyanDpiSocksGateway
import com.ryandpi.android.network.DpiStrategyScanner
import com.ryandpi.android.network.SelfTestEngine
import com.ryandpi.android.network.UpdateChecker
import com.ryandpi.android.service.CrashRecoveryPolicy
import com.ryandpi.android.service.TProxyConfigBuilder
import com.ryandpi.android.service.VpnRoutePlanner
import com.ryandpi.android.ui.StringsRepository
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import com.ryandpi.android.vpn.AmneziaWgParams
import com.ryandpi.android.vpn.AmneziaWgUdpObfuscatorProxy
import com.ryandpi.android.vpn.VpnConfigParser
import com.ryandpi.android.vpn.VpnProtocolType
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.DataInputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket

class RyanDpiAndroidTests {

    @Test
    fun settingsBuildValidCiadpiArgsForAllProfiles() {
        val auto = RyanDpiSettings(
            dnsMode = DnsMode.ENCRYPTED_DOH,
            bypassProfile = BypassProfile.AUTO_UNIVERSAL,
            udpBypass = true,
            discordScreenShareSafeMode = false
        )
        assertEquals(1081, auto.activeCiadpiPort())
        val args = auto.buildCiadpiArgList()
        assertTrue(args.contains("-i"))
        assertTrue(args.contains("127.0.0.1"))
        assertTrue(args.contains("1081"))
        assertTrue(args.contains("-a"))
        // Verify -a 1 is placed after --auto=none (not trapped in Group 0!)
        val autoNonePos = args.indexOf("--auto=none")
        val aPos = args.indexOf("-a")
        assertTrue("Expected -a after --auto=none", aPos > autoNonePos)
        assertTrue(args.contains("--tlsrec"))
        assertTrue(args.contains("1+s"))
        assertTrue(args.contains("--auto=torst,redirect,ssl_err"))

        // Discord Screen Share Safe Mode (default ON): MUST omit -a 1 to prevent WebRTC video black screen!
        val safeAuto = RyanDpiSettings(
            dnsMode = DnsMode.ENCRYPTED_DOH,
            bypassProfile = BypassProfile.AUTO_UNIVERSAL,
            udpBypass = true,
            discordScreenShareSafeMode = true
        )
        assertFalse("Screen Share Safe Mode must not inject -a UDP fake", safeAuto.buildCiadpiArgList().contains("-a"))
        assertEquals("WebRTC/WireGuard safe MTU should be 1400", 1400, RyanDpiSettings.TUN_MTU)

        val direct = RyanDpiSettings(
            dnsMode = DnsMode.DIRECT_NATIVE_DNS,
            bypassProfile = BypassProfile.CLASSIC_BYEDPI,
            udpBypass = false
        )
        assertEquals(1080, direct.activeCiadpiPort())
        val directArgs = direct.buildCiadpiArgList()
        assertFalse(directArgs.contains("-a"))
        assertTrue(directArgs.contains("1080"))

        val custom = RyanDpiSettings(
            bypassProfile = BypassProfile.CUSTOM,
            customStrategyArgs = "  --split 2\n--disorder 1+s  "
        )
        val customArgs = custom.buildCiadpiArgList(1081)
        assertTrue(customArgs.contains("--split"))
        assertTrue(customArgs.contains("2"))
        assertTrue(customArgs.contains("--disorder"))
        assertTrue(customArgs.contains("1+s"))
    }

    @Test
    fun dohResolverResolvesDiscordAndRobloxLiveAndCaches() {
        val resolver = DohDnsResolver(
            endpoints = listOf(
                DohProvider.CLOUDFLARE.endpointUrl,
                DohProvider.GOOGLE.endpointUrl
            )
        )
        try {
            val discordQuery = SelfTestEngine.buildDnsAQuery("discord.com")
            val cacheKey = resolver.extractCacheKey(discordQuery)
            assertEquals("discord.com|1|1", cacheKey)

            val resp1 = resolver.resolveWireQuery(discordQuery)
            val ips1 = SelfTestEngine.parseAAddresses(resp1)
            assertTrue("Expected non-empty IPv4 answers for discord.com via DoH", ips1.isNotEmpty())
            assertTrue("Expected unpoisoned Discord IP", ips1.none { it.hostAddress == "195.175.254.2" })

            // Repeat query with a different Transaction ID must hit cache and rewrite TXID accurately
            val discordQuery2 = discordQuery.copyOf()
            discordQuery2[0] = 0x5A
            discordQuery2[1] = 0xA5.toByte()
            val t0 = System.nanoTime()
            val resp2 = resolver.resolveWireQuery(discordQuery2)
            val cacheMs = (System.nanoTime() - t0) / 1_000_000L
            assertEquals(0x5A.toByte(), resp2[0])
            assertEquals(0xA5.toByte(), resp2[1])
            assertTrue("Expected >=1 cache hit", resolver.getCacheHits() >= 1L)
            assertTrue("Expected fast cache hit (<25ms), got ${cacheMs}ms", cacheMs < 25L)

            val robloxIps = SelfTestEngine.queryAAddresses(resolver, "www.roblox.com")
            assertTrue("Expected non-empty IPv4 answers for www.roblox.com via DoH", robloxIps.isNotEmpty())
        } finally {
            resolver.close()
        }
    }

    @Test
    fun socksGatewayInterceptsUdpDnsRefusesPrivateDnsProbeAndRelaysTcp() {
        // Mock upstream SOCKS5 server (simulating ciadpi)
        val mockUpstream = ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"))
        val mockThread = Thread {
            while (!mockUpstream.isClosed) {
                val s = try {
                    mockUpstream.accept()
                } catch (_: Exception) {
                    break
                }
                Thread {
                    s.use { sock ->
                        val inp = DataInputStream(sock.getInputStream())
                        val out = sock.getOutputStream()
                        // Greeting
                        inp.readUnsignedByte()
                        val nm = inp.readUnsignedByte()
                        inp.readFully(ByteArray(nm))
                        out.write(byteArrayOf(0x05, 0x00))
                        out.flush()
                        // Request
                        inp.readUnsignedByte() // ver
                        inp.readUnsignedByte() // cmd
                        inp.readUnsignedByte() // rsv
                        val atyp = inp.readUnsignedByte()
                        when (atyp) {
                            0x01 -> inp.readFully(ByteArray(4))
                            0x04 -> inp.readFully(ByteArray(16))
                            0x03 -> inp.readFully(ByteArray(inp.readUnsignedByte()))
                        }
                        inp.readUnsignedShort()
                        // Success reply
                        out.write(byteArrayOf(0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80))
                        out.flush()
                        // Echo received bytes back until EOF (supports multi-chunk & large NIO streams)
                        val buf = ByteArray(16384)
                        while (true) {
                            val n = inp.read(buf)
                            if (n <= 0) break
                            out.write(buf, 0, n)
                            out.flush()
                        }
                    }
                }.start()
            }
        }.apply { isDaemon = true; start() }

        val resolver = DohDnsResolver(listOf(DohProvider.CLOUDFLARE.endpointUrl, DohProvider.GOOGLE.endpointUrl))
        val gateway = RyanDpiSocksGateway(
            listenPort = 0,
            upstreamCiadpiPort = mockUpstream.localPort,
            dohResolver = resolver
        )
        gateway.start()
        val gwPort = gateway.boundPort

        try {
            // 1. Test fast refusal of 10.10.10.2:853 (Android Private DNS probe)
            Socket("127.0.0.1", gwPort).use { sock ->
                val out = sock.getOutputStream()
                val inp = DataInputStream(sock.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())

                // CONNECT 10.10.10.2:853 (0x0355)
                out.write(byteArrayOf(0x05, 0x01, 0x00, 0x01, 10, 10, 10, 2, 0x03, 0x55))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals("Expected SOCKS5 Connection Refused (0x05) for 10.10.10.2:853", 0x05, inp.readUnsignedByte())
            }

            // 2. Test UDP ASSOCIATE DNS interception to 10.10.10.2:53 via Encrypted DoH
            Socket("127.0.0.1", gwPort).use { ctrl ->
                val out = ctrl.getOutputStream()
                val inp = DataInputStream(ctrl.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())

                // UDP ASSOCIATE 0.0.0.0:0
                out.write(byteArrayOf(0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                inp.readUnsignedByte()
                assertEquals(0x01, inp.readUnsignedByte())
                val bndAddr = ByteArray(4).also { inp.readFully(it) }
                val relayPort = inp.readUnsignedShort()
                assertTrue(relayPort > 0)

                val dnsQuery = SelfTestEngine.buildDnsAQuery("discord.com")
                // RFC 1928 UDP header targeting 10.10.10.2:53
                val header = byteArrayOf(0x00, 0x00, 0x00, 0x01, 10, 10, 10, 2, 0x00, 53)
                val packetBytes = header + dnsQuery

                DatagramSocket().use { udp ->
                    udp.soTimeout = 5000
                    udp.send(DatagramPacket(packetBytes, packetBytes.size, InetSocketAddress(InetAddress.getByAddress(bndAddr), relayPort)))
                    val recvBuf = ByteArray(4096)
                    val recvPkt = DatagramPacket(recvBuf, recvBuf.size)
                    udp.receive(recvPkt)
                    assertTrue(recvPkt.length > 22)
                    // Verify header preserved (10.10.10.2:53)
                    assertEquals(10.toByte(), recvBuf[4])
                    assertEquals(2.toByte(), recvBuf[7])
                    assertEquals(53.toByte(), recvBuf[9])
                    val dnsResp = recvBuf.copyOfRange(10, recvPkt.length)
                    val ips = SelfTestEngine.parseAAddresses(dnsResp)
                    assertTrue("Expected resolved IPv4 addresses via SOCKS5 UDP DoH", ips.isNotEmpty())
                }
            }

            // 3. Test regular TCP CONNECT relay through mock upstream ciadpi
            Socket("127.0.0.1", gwPort).use { sock ->
                val out = sock.getOutputStream()
                val inp = DataInputStream(sock.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())

                // CONNECT 1.1.1.1:443
                out.write(byteArrayOf(0x05, 0x01, 0x00, 0x01, 1, 1, 1, 1, 0x01, 0xBB.toByte()))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                inp.readFully(ByteArray(8))

                val payload = "RYANDPI-OK".toByteArray(Charsets.US_ASCII)
                out.write(payload)
                out.flush()
                val echoed = ByteArray(payload.size)
                inp.readFully(echoed)
                assertEquals("RYANDPI-OK", String(echoed, Charsets.US_ASCII))
            }

            // 4. Test large multi-chunk NIO TCP relay (256 KB) with backpressure & clean half-close
            Socket("127.0.0.1", gwPort).use { sock ->
                sock.soTimeout = 5000
                val out = sock.getOutputStream()
                val inp = DataInputStream(sock.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())

                out.write(byteArrayOf(0x05, 0x01, 0x00, 0x01, 1, 1, 1, 1, 0x01, 0xBB.toByte()))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                inp.readFully(ByteArray(8))

                val largePayload = ByteArray(256 * 1024) { (it and 0xFF).toByte() }
                val writer = Thread {
                    out.write(largePayload)
                    out.flush()
                    sock.shutdownOutput()
                }.apply { start() }

                val received = ByteArray(largePayload.size)
                inp.readFully(received)
                writer.join(3000)
                assertTrue("256 KB NIO TCP payload mismatch", largePayload.contentEquals(received))
            }

            // 5. Verify inline DNS cache hit works in <15ms via NIO UDP loop & QUIC UDP/443 is dropped cleanly
            Socket("127.0.0.1", gwPort).use { ctrl ->
                val out = ctrl.getOutputStream()
                val inp = DataInputStream(ctrl.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())

                out.write(byteArrayOf(0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
                out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                inp.readUnsignedByte()
                assertEquals(0x01, inp.readUnsignedByte())
                val bndAddr = ByteArray(4).also { inp.readFully(it) }
                val relayPort = inp.readUnsignedShort()

                val target = InetSocketAddress(InetAddress.getByAddress(bndAddr), relayPort)
                DatagramSocket().use { udp ->
                    udp.soTimeout = 1000
                    // Send a QUIC UDP/443 packet first: must be dropped with zero crash/hang
                    val quicHdr = byteArrayOf(0x00, 0x00, 0x00, 0x01, 1, 1, 1, 1, 0x01, 0xBB.toByte())
                    val quicPkt = quicHdr + ByteArray(64)
                    udp.send(DatagramPacket(quicPkt, quicPkt.size, target))

                    // Immediately follow with cached discord.com DNS query -> must answer inline super fast
                    val dnsQuery = SelfTestEngine.buildDnsAQuery("discord.com")
                    val dnsHdr = byteArrayOf(0x00, 0x00, 0x00, 0x01, 10, 10, 10, 2, 0x00, 53)
                    val dnsPkt = dnsHdr + dnsQuery
                    val t0 = System.nanoTime()
                    udp.send(DatagramPacket(dnsPkt, dnsPkt.size, target))
                    val recvBuf = ByteArray(4096)
                    val recvPkt = DatagramPacket(recvBuf, recvBuf.size)
                    udp.receive(recvPkt)
                    val elapsedMs = (System.nanoTime() - t0) / 1_000_000L
                    assertTrue("Expected fast inline cached UDP DNS (<50ms), got ${elapsedMs}ms", elapsedMs < 50L)
                }
            }
        } finally {
            gateway.stop()
            runCatching { mockUpstream.close() }
        }
    }

    @Test
    fun updateCheckerSelectsApkAndValidatesSecurity() {
        val sampleJson = """
        {
          "tag_name": "v3.0.0",
          "name": "RyanDPI v3.0.0 — Unbound",
          "html_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/tag/v3.0.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "RyanDPI-Setup-Windows-3.0.0.exe",
              "size": 18000000,
              "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.0.0/RyanDPI-Setup-Windows-3.0.0.exe"
            },
            {
              "name": "RyanDPI-Android-3.0.0.apk",
              "size": 9500000,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.0.0/RyanDPI-Android-3.0.0.apk"
            }
          ]
        }
        """.trimIndent()

        val result = UpdateChecker.parseReleaseJson(sampleJson, "2.4.0")
        assertTrue(result.success)
        assertTrue(result.updateAvailable)
        assertEquals("3.0.0", result.latestVersion)
        assertEquals("RyanDPI-Android-3.0.0.apk", result.assetName)
        assertEquals(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            result.expectedSha256
        )

        val same = UpdateChecker.parseReleaseJson(sampleJson, "3.0.0")
        assertTrue(same.success)
        assertFalse(same.updateAvailable)

        assertTrue(UpdateChecker.isTrustedGitHubUrl("https://objects.githubusercontent.com/test.apk"))
        assertFalse(UpdateChecker.isTrustedGitHubUrl("http://github.com/test.apk"))
        assertFalse(UpdateChecker.isTrustedGitHubUrl("https://evil-github.com/test.apk"))
        assertNotNull(UpdateChecker.parseSha256Digest("sha256:" + "a".repeat(64)))
        assertNull(UpdateChecker.parseSha256Digest("sha256:short"))

        // Phase 6 strict SemVer & infinite-update-loop regression tests:
        assertFalse("v1.2.0 vs 1.2.0 must NOT prompt", UpdateChecker.isRemoteNewer("v1.2.0", "1.2.0"))
        assertFalse("V1.2.0+build99 vs 1.2.0 must NOT prompt", UpdateChecker.isRemoteNewer(" V1.2.0+build99 ", "1.2.0"))
        assertTrue("1.2.1 vs 1.2.0 MUST prompt", UpdateChecker.isRemoteNewer("1.2.1", "1.2.0"))
        assertFalse("1.1.9 vs 1.2.0 must NOT prompt", UpdateChecker.isRemoteNewer("1.1.9", "1.2.0"))
        assertFalse("1.2.0-beta.1 vs 1.2.0 must NOT prompt (pre-release < stable)", UpdateChecker.isRemoteNewer("1.2.0-beta.1", "1.2.0"))
        assertTrue("1.2.0 vs 1.2.0-beta.1 MUST prompt (stable > pre-release)", UpdateChecker.isRemoteNewer("1.2.0", "1.2.0-beta.1"))
        assertTrue("1.2.0-beta.2 vs 1.2.0-beta.1 MUST prompt", UpdateChecker.isRemoteNewer("1.2.0-beta.2", "1.2.0-beta.1"))

        // Exact real-world infinite loop scenario: v3.2.2 release tag shipping RyanDPI-Android-3.2.1.apk
        val mismatchedTagJson = """
        {
          "tag_name": "v3.2.2",
          "name": "RyanDPI v3.2.2",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "RyanDPI-Android-3.2.1.apk",
              "size": 8341834,
              "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-Android-3.2.1.apk"
            }
          ]
        }
        """.trimIndent()
        val noLoop = UpdateChecker.parseReleaseJson(mismatchedTagJson, "3.2.1")
        assertTrue(noLoop.success)
        assertFalse("Tag v3.2.2 with 3.2.1 APK must NOT trigger loop on installed 3.2.1!", noLoop.updateAvailable)

        // Dismissed version guard
        val dismissed = UpdateChecker.parseReleaseJson(sampleJson, "2.4.0", dismissedVersion = "3.0.0")
        assertTrue(dismissed.success)
        assertFalse("Dismissed version 3.0.0 must not re-prompt", dismissed.updateAvailable)

        // New unified naming convention RyanPrivacy-vX.Y.Z-android.apk
        val unifiedJson = """
        {
          "tag_name": "v4.4.0",
          "name": "RyanPrivacy v4.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "RyanPrivacy-v4.4.0-android.apk",
              "size": 34000000,
              "browser_download_url": "https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.4.0/RyanPrivacy-v4.4.0-android.apk"
            }
          ]
        }
        """.trimIndent()
        val unifiedNew = UpdateChecker.parseReleaseJson(unifiedJson, "4.1.1")
        assertTrue(unifiedNew.success)
        assertTrue(unifiedNew.updateAvailable)
        assertEquals("4.4.0", unifiedNew.latestVersion)
        assertEquals("RyanPrivacy-v4.4.0-android.apk", unifiedNew.assetName)

        val unifiedSame = UpdateChecker.parseReleaseJson(unifiedJson, "4.4.0")
        assertTrue(unifiedSame.success)
        assertFalse("Installed 4.4.0 must NEVER re-prompt on v4.4.0!", unifiedSame.updateAvailable)

        // Letter hotfix versioning (4.4.5 < 4.4.5a < 4.4.5b < 4.4.6)
        assertTrue("4.4.5a > 4.4.5", UpdateChecker.isRemoteNewer("v4.4.5a", "4.4.5"))
        assertTrue("4.4.5b > 4.4.5a", UpdateChecker.isRemoteNewer("v4.4.5b", "4.4.5a"))
        assertTrue("4.4.6 > 4.4.5z", UpdateChecker.isRemoteNewer("v4.4.6", "4.4.5z"))
        assertFalse("4.4.5a must NOT loop on 4.4.5a", UpdateChecker.isRemoteNewer("v4.4.5a", "4.4.5a"))
        assertFalse("4.4.5 must NOT downgrade 4.4.5a", UpdateChecker.isRemoteNewer("v4.4.5", "4.4.5a"))
        val hotfixJson = """
        {
          "tag_name": "v4.4.5a",
          "name": "RyanPrivacy v4.4.5a",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "RyanPrivacy-v4.4.5a-android.apk",
              "size": 34000000,
              "browser_download_url": "https://github.com/CallMeRyanYT/RyanPrivacy/releases/download/v4.4.5a/RyanPrivacy-v4.4.5a-android.apk"
            }
          ]
        }
        """.trimIndent()
        val hotfixUp = UpdateChecker.parseReleaseJson(hotfixJson, "4.4.5")
        assertTrue(hotfixUp.success)
        assertTrue(hotfixUp.updateAvailable)
        assertEquals("4.4.5a", hotfixUp.latestVersion)
        val hotfixNoLoop = UpdateChecker.parseReleaseJson(hotfixJson, "4.4.5a")
        assertTrue(hotfixNoLoop.success)
        assertFalse(hotfixNoLoop.updateAvailable)

        // Desktop-only release with zero APK assets -> graceful no-update (never an error loop!)
        val noApkJson = """{"tag_name":"v4.3.0","draft":false,"prerelease":false,"assets":[{"name":"RyanPrivacy-Setup-Windows-4.3.0.exe","browser_download_url":"https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.3.0/RyanPrivacy-Setup-Windows-4.3.0.exe"}]}"""
        val noApkRes = UpdateChecker.parseReleaseJson(noApkJson, "4.1.1")
        assertTrue(noApkRes.success)
        assertFalse(noApkRes.updateAvailable)
    }

    @Test
    fun androidVpnParserSupportsWireGuardAmneziaWgVlessAndHysteria2() {
        // 1. Standard WireGuard .conf -> enforces MTU=1280 & PersistentKeepalive=25 defaults + dual-stack
        val wgConf = """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
            Address = 10.2.0.2/32, 2a07:b944::2:2/128
            DNS = 10.2.0.1

            [Peer]
            # NL-FREE#16
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
            AllowedIPs = 0.0.0.0/0, ::/0
            Endpoint = 89.39.107.185:51820
        """.trimIndent()

        val wgParsed = VpnConfigParser.parseAny(wgConf, "nl_test.conf").getOrThrow()
        assertEquals(VpnProtocolType.WIREGUARD, wgParsed.protocol)
        assertEquals("NL", wgParsed.countryCode)
        assertTrue(wgParsed.hasDualStack)
        assertEquals(1280, wgParsed.wireGuard!!.mtu)
        assertEquals(25, wgParsed.wireGuard!!.persistentKeepalive)

        val wgJson = JSONObject(VpnConfigParser.buildSingBoxSocksConfigJson(wgParsed, 1089))
        val ep0 = wgJson.getJSONArray("endpoints").getJSONObject(0)
        assertEquals("wireguard", ep0.getString("type"))
        assertEquals(1280, ep0.getInt("mtu"))
        assertEquals(25, ep0.getJSONArray("peers").getJSONObject(0).getInt("persistent_keepalive_interval"))

        // 2. AmneziaWG .conf -> parses Jc/Jmin/Jmax/S1/S2/H1-H4 & routes peer through local UDP obfuscator
        val awgConf = """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
            Address = 10.8.1.2/32
            DNS = 1.1.1.1
            Jc = 4
            Jmin = 40
            Jmax = 80
            S1 = 24
            S2 = 36
            H1 = 123456789
            H2 = 223456789
            H3 = 323456789
            H4 = 423456789

            [Peer]
            # DE-AWG-RU
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 198.51.100.10:51820
        """.trimIndent()
        val awgParsed = VpnConfigParser.parseAny(awgConf, "de_awg.conf").getOrThrow()
        assertEquals(VpnProtocolType.AMNEZIA_WG, awgParsed.protocol)
        assertEquals("DE", awgParsed.countryCode)
        assertTrue(awgParsed.wireGuard!!.amneziaWg.isEnabled)
        assertEquals(4, awgParsed.wireGuard!!.amneziaWg.jc)
        assertEquals(123456789L, awgParsed.wireGuard!!.amneziaWg.h1)

        val awgJson = JSONObject(VpnConfigParser.buildSingBoxSocksConfigJson(awgParsed, 1089, awgLocalRelayPort = 41234))
        val awgPeer = awgJson.getJSONArray("endpoints").getJSONObject(0).getJSONArray("peers").getJSONObject(0)
        assertEquals("127.0.0.1", awgPeer.getString("address"))
        assertEquals(41234, awgPeer.getInt("port"))

        // 3. AmneziaWG wire packet outbound/inbound round-trip
        val awgParams = awgParsed.wireGuard!!.amneziaWg
        val wgInit = ByteArray(148) { (it and 0xFF).toByte() }
        AmneziaWgUdpObfuscatorProxy.writeUInt32LE(wgInit, 0, 1L)
        val (junk, obf) = AmneziaWgUdpObfuscatorProxy.transformOutboundPacket(wgInit, awgParams)
        assertEquals(4, junk.size)
        assertTrue(junk.all { it.size in 40..80 })
        assertEquals(148 + 24, obf.size)
        assertEquals(123456789L, AmneziaWgUdpObfuscatorProxy.readUInt32LE(obf, 24))
        val restored = AmneziaWgUdpObfuscatorProxy.tryTransformInboundPacket(obf, obf.size, awgParams)
        assertNotNull(restored)
        assertTrue(wgInit.contentEquals(restored!!))
        assertNull("Random server junk must be dropped cleanly", AmneziaWgUdpObfuscatorProxy.tryTransformInboundPacket(ByteArray(50), 50, awgParams))

        // 4. VLESS + Reality URI -> verified sing-box outbound JSON
        val vlessUri = "vless://11111111-2222-3333-4444-555555555555@nl.example.com:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.google.com&fp=chrome&pbk=PUBKEY123&sid=a1b2&type=tcp#NL-Reality"
        val vlessParsed = VpnConfigParser.parseAny(vlessUri).getOrThrow()
        assertEquals(VpnProtocolType.VLESS_REALITY, vlessParsed.protocol)
        assertEquals("NL", vlessParsed.countryCode)
        val vlessJson = JSONObject(VpnConfigParser.buildSingBoxSocksConfigJson(vlessParsed, 1089))
        val vlessOut = vlessJson.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("vless", vlessOut.getString("type"))
        assertTrue(vlessOut.getJSONObject("tls").getJSONObject("reality").getBoolean("enabled"))

        // 5. Hysteria2 URI -> verified sing-box outbound JSON
        val hy2Uri = "hy2://MySecretPass@de.example.org:8443?sni=cdn.example.org&obfs=salamander&obfs-password=obfpass&insecure=1#DE-Hy2"
        val hy2Parsed = VpnConfigParser.parseAny(hy2Uri).getOrThrow()
        assertEquals(VpnProtocolType.HYSTERIA2, hy2Parsed.protocol)
        assertEquals("DE", hy2Parsed.countryCode)
        val hy2Json = JSONObject(VpnConfigParser.buildSingBoxSocksConfigJson(hy2Parsed, 1089))
        val hy2Out = hy2Json.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("hysteria2", hy2Out.getString("type"))
        assertEquals("salamander", hy2Out.getJSONObject("obfs").getString("type"))
    }

    @Test
    fun dpiStrategyScannerMatrixCoversTurkeyRussiaAndGlobal() {
        val ruMatrix = DpiStrategyScanner.getStrategyMatrix(RegionPreset.RUSSIA)
        val trMatrix = DpiStrategyScanner.getStrategyMatrix(RegionPreset.TURKEY)
        val glMatrix = DpiStrategyScanner.getStrategyMatrix(RegionPreset.GLOBAL_UNIVERSAL)
        assertTrue(ruMatrix.size >= 6)
        assertTrue(trMatrix.size >= 4)
        assertTrue(glMatrix.size >= 4)
        assertTrue(ruMatrix.any { it.args.contains("googlevideo.com") })
        assertTrue(trMatrix.first().args.contains("--tlsrec 1+s"))
    }

    @Test
    fun discordStunPacketBuilderAndValidatorWork() {
        val req1200 = SelfTestEngine.buildStunBindingRequest(1200)
        assertEquals(1200, req1200.size)
        assertEquals(0x00.toByte(), req1200[0])
        assertEquals(0x01.toByte(), req1200[1])
        assertEquals(0x21.toByte(), req1200[4])
        assertEquals(0x12.toByte(), req1200[5])

        val fakeResp = req1200.copyOf(20)
        fakeResp[0] = 0x01
        fakeResp[1] = 0x01
        assertTrue(SelfTestEngine.isValidStunReply(fakeResp, 20, req1200))
        fakeResp[10] = (fakeResp[10].toInt() xor 0xFF).toByte()
        assertFalse(SelfTestEngine.isValidStunReply(fakeResp, 20, req1200))
    }

    @Test
    fun regionPresetsAndAllEightLanguagesWorkCleanly() {
        assertEquals(8, RyanDpiSettings.SUPPORTED_LANGUAGES.size)
        assertEquals(8, StringsRepository.allLanguages.size)
        for (lang in RyanDpiSettings.SUPPORTED_LANGUAGES) {
            val s = StringsRepository.forLanguage(lang)
            assertTrue("btnConnect blank for $lang", s.btnConnect.isNotBlank())
            assertTrue("languagePickerTitle blank for $lang", s.languagePickerTitle.isNotBlank())
            assertTrue("regionPickerTitle blank for $lang", s.regionPickerTitle.isNotBlank())
        }
        assertEquals("tr", RyanDpiSettings.normalizeLanguage("tr-TR"))
        assertEquals("pt", RyanDpiSettings.normalizeLanguage("pt-BR"))
        assertEquals("ru", RyanDpiSettings.normalizeLanguage("ru-RU"))
        assertEquals("fa", RyanDpiSettings.normalizeLanguage("fa-IR"))
        assertEquals("id", RyanDpiSettings.normalizeLanguage("id-ID"))
        assertEquals("zh", RyanDpiSettings.normalizeLanguage("zh-CN"))
        assertEquals("ar", RyanDpiSettings.normalizeLanguage("ar-EG"))
        assertEquals("en", RyanDpiSettings.normalizeLanguage("en-US"))

        val trPreset = RyanDpiSettings().withRegionPreset(RegionPreset.TURKEY)
        assertEquals(BypassProfile.TURKEY_BTK, trPreset.bypassProfile)
        assertFalse(trPreset.udpBypass)
        assertFalse(trPreset.showLiveTrafficNotification)
        assertTrue(trPreset.buildCiadpiArgList().contains("512"))
        assertTrue(trPreset.buildCiadpiArgList().contains("16384"))

        val ruPreset = RyanDpiSettings().withRegionPreset(RegionPreset.RUSSIA)
        assertEquals(BypassProfile.RUSSIA_TSPU, ruPreset.bypassProfile)
        assertTrue(ruPreset.udpBypass)
        assertTrue(ruPreset.buildCiadpiArgList().contains("--fake-sni"))
        // With Screen Share Safe Mode disabled, -a 1 appears after --auto=none
        val ruLegacyUdp = ruPreset.copy(discordScreenShareSafeMode = false).buildCiadpiArgList()
        assertTrue(ruLegacyUdp.contains("-a"))
        assertTrue(ruLegacyUdp.contains("1"))

        val brPreset = RyanDpiSettings().withRegionPreset(RegionPreset.BRAZIL)
        assertEquals(RegionPreset.BRAZIL, brPreset.region)
        assertEquals(BrazilTunnelMode.BUILTIN_WARP_MASQUE, brPreset.brazilTunnel)

        assertEquals("512 B/s", com.ryandpi.android.service.RyanDpiVpnService.formatSpeed(512L))
        assertEquals("2 KB/s", com.ryandpi.android.service.RyanDpiVpnService.formatSpeed(2048L))
        assertEquals("1.5 MB/s", com.ryandpi.android.service.RyanDpiVpnService.formatSpeed(1572864L))

        val ep = RyanDpiSettings.parseSocksEndpoint("socks5://1.2.3.4:1080")
        assertNotNull(ep)
        assertEquals("1.2.3.4", ep!!.host)
        assertEquals(1080, ep.port)
        assertNull(RyanDpiSettings.parseSocksEndpoint("bad-endpoint"))
    }

    @Test
    fun vpnRoutePlannerExcludesLanAndPreservesVirtualDnsAndPublicInternet() {
        val withDns = VpnRoutePlanner.computePublicIpv4Routes(includeVirtualDnsSubnet = true)
        val withoutDns = VpnRoutePlanner.computePublicIpv4Routes(includeVirtualDnsSubnet = false)

        // Compact non-empty CIDR set
        assertTrue("Expected compact public IPv4 route list, got ${withDns.size}", withDns.size in 15..50)

        // Private Wi-Fi LAN, link-local, loopback, mDNS/multicast, and broadcast MUST stay off tun0
        val mustExclude = listOf(
            "0.0.0.0", "10.0.0.1", "10.1.2.3", "127.0.0.1",
            "169.254.1.1", "172.16.0.1", "172.31.255.254",
            "192.168.0.1", "192.168.1.1", "192.168.43.128",
            "224.0.0.251", "239.255.255.250", "255.255.255.255"
        )
        for (ip in mustExclude) {
            assertFalse("LAN/local IP $ip must NOT be routed into tun0", VpnRoutePlanner.ipMatchesAnyRoute(ip, withDns))
            assertFalse("LAN/local IP $ip must NOT be routed into tun0 (public-only)", VpnRoutePlanner.ipMatchesAnyRoute(ip, withoutDns))
        }

        // Virtual Encrypted DoH DNS (10.10.10.1 / 10.10.10.2) MUST enter tun0 when DoH is active
        assertTrue(VpnRoutePlanner.ipMatchesAnyRoute(RyanDpiSettings.VIRTUAL_TUN_IPV4, withDns))
        assertTrue(VpnRoutePlanner.ipMatchesAnyRoute(RyanDpiSettings.VIRTUAL_DNS_IPV4, withDns))
        assertFalse(VpnRoutePlanner.ipMatchesAnyRoute(RyanDpiSettings.VIRTUAL_DNS_IPV4, withoutDns))

        // Public internet IPs (Cloudflare, Google, Discord, Roblox, YouTube) MUST enter tun0
        val mustInclude = listOf(
            "1.1.1.1", "8.8.8.8", "9.9.9.9", "162.159.128.233",
            "128.116.13.3", "142.250.185.78", "104.16.0.1", "89.39.107.185"
        )
        for (ip in mustInclude) {
            assertTrue("Public IP $ip MUST be routed into tun0", VpnRoutePlanner.ipMatchesAnyRoute(ip, withDns))
            assertTrue("Public IP $ip MUST be routed into tun0 (public-only)", VpnRoutePlanner.ipMatchesAnyRoute(ip, withoutDns))
        }

        // IPv6 route must only cover global unicast 2000::/3 (never ::/0 which swallows fe80:: Wi-Fi RA/NDP)
        assertEquals("2000::", VpnRoutePlanner.GLOBAL_UNICAST_IPV6_ROUTE.address)
        assertEquals(3, VpnRoutePlanner.GLOBAL_UNICAST_IPV6_ROUTE.prefixLength)
    }

    @Test
    fun tproxyConfigBuilderEnforcesSafeArm64FiberStackAndTimeouts() {
        val dpiYaml = TProxyConfigBuilder.buildYaml(
            settings = RyanDpiSettings(activeEngineMode = ActiveTunnelEngineMode.DPI_BYPASS),
            socksHost = "127.0.0.1",
            socksPort = 1080
        )
        assertTrue("DPI MTU must be 1400", dpiYaml.contains("mtu: 1400"))
        assertTrue("task-stack-size must be safe 86016 (regression guard against 24576 SIGSEGV!)", dpiYaml.contains("task-stack-size: 86016"))
        assertFalse("Never regress to 24576 fiber stack", dpiYaml.contains("task-stack-size: 24576"))
        assertTrue(dpiYaml.contains("tcp-buffer-size: 65536"))
        assertTrue(dpiYaml.contains("udp-recv-buffer-size: 65536"))
        assertTrue(dpiYaml.contains("connect-timeout: 10000"))
        assertTrue(dpiYaml.contains("udp-read-write-timeout: 60000"))

        val vpnYaml = TProxyConfigBuilder.buildYaml(
            settings = RyanDpiSettings(activeEngineMode = ActiveTunnelEngineMode.RYAN_VPN),
            socksHost = "127.0.0.1",
            socksPort = 1089
        )
        assertTrue("RyanVPN MTU must be 1280", vpnYaml.contains("mtu: 1280"))
        assertTrue(vpnYaml.contains("port: 1089"))
        assertTrue(vpnYaml.contains("task-stack-size: 86016"))
    }

    @Test
    fun crashRecoveryPolicyUsesBoundedBackoffResetsAfterStabilityAndClassifiesFatalErrors() {
        val policy = CrashRecoveryPolicy(stableResetMs = 60_000L)
        assertEquals(500L, policy.recordFailureAndNextBackoffMs(1_000L))
        assertEquals(1500L, policy.recordFailureAndNextBackoffMs(2_000L))
        assertEquals(3000L, policy.recordFailureAndNextBackoffMs(4_000L))
        assertEquals(8000L, policy.recordFailureAndNextBackoffMs(8_000L))
        assertEquals(15000L, policy.recordFailureAndNextBackoffMs(17_000L))
        assertEquals(30000L, policy.recordFailureAndNextBackoffMs(33_000L))
        assertEquals("Backoff must cap at 30s and never give up permanently", 30000L, policy.recordFailureAndNextBackoffMs(40_000L))

        // After >=60s without failure, backoff resets cleanly to 500ms
        policy.recordHealthy(105_000L)
        assertEquals(0, policy.getConsecutiveFailures())
        assertEquals(500L, policy.recordFailureAndNextBackoffMs(106_000L))

        // Fatal vs transient startup classification
        assertTrue(CrashRecoveryPolicy.isFatalStartupError("VPN permission not granted. Open RyanPrivacy."))
        assertTrue(CrashRecoveryPolicy.isFatalStartupError("Native DPI binary not found at /data/app/..."))
        assertTrue(CrashRecoveryPolicy.isFatalStartupError("No RyanVPN profile selected."))
        assertTrue(CrashRecoveryPolicy.isFatalStartupError("Invalid Custom SOCKS5 endpoint."))
        assertFalse(CrashRecoveryPolicy.isFatalStartupError("ciadpi failed to listen on 127.0.0.1:1081"))
        assertFalse(CrashRecoveryPolicy.isFatalStartupError("Encrypted DoH gateway failed to start: Address already in use"))
    }

    @Test
    fun dohResolverSuppressesAaaaWhenIpv6DisabledAndHandlesNetworkChange() {
        val resolver = DohDnsResolver(
            endpoints = listOf(DohProvider.CLOUDFLARE.endpointUrl),
            suppressAaaa = true
        )
        try {
            // Build an AAAA (qtype=28) query for discord.com
            val aQuery = SelfTestEngine.buildDnsAQuery("discord.com")
            val aaaaQuery = aQuery.copyOf()
            aaaaQuery[aaaaQuery.size - 4] = 0x00
            aaaaQuery[aaaaQuery.size - 3] = 28.toByte()
            aaaaQuery[0] = 0x3C
            aaaaQuery[1] = 0xC3.toByte()

            assertTrue(resolver.isAaaaQuery(aaaaQuery))
            val t0 = System.nanoTime()
            val resp = resolver.lookupCached(aaaaQuery)
            val elapsedMs = (System.nanoTime() - t0) / 1_000_000L
            assertNotNull("AAAA query must be answered inline with clean NODATA when IPv6 is disabled", resp)
            assertEquals(0x3C.toByte(), resp!![0])
            assertEquals(0xC3.toByte(), resp[1])
            assertEquals("RCODE must be 0 (NOERROR)", 0, resp[3].toInt() and 0x0F)
            assertEquals("ANCOUNT must be 0 (NODATA)", 0, ((resp[6].toInt() and 0xFF) shl 8) or (resp[7].toInt() and 0xFF))
            assertTrue("Inline AAAA NODATA must take <15ms, got ${elapsedMs}ms", elapsedMs < 15L)

            // onNetworkChanged must cleanly evict pools & clear in-flight state without throwing
            resolver.onNetworkChanged()
        } finally {
            resolver.close()
        }
    }

    @Test
    fun settingsCrossProcessJsonRoundTripPreservesAllFields() {
        val original = RyanDpiSettings(
            isDarkTheme = false,
            language = "tr",
            regionConfigured = true,
            region = RegionPreset.TURKEY,
            brazilTunnel = BrazilTunnelMode.CUSTOM_SOCKS5,
            brazilIncludeBrowsers = true,
            customSocksEndpoint = "1.2.3.4:1080",
            customSocksUsername = "user1",
            customSocksPassword = "pw1",
            dnsMode = DnsMode.ENCRYPTED_DOH,
            dohProvider = DohProvider.QUAD9,
            bypassProfile = BypassProfile.CUSTOM,
            customStrategyArgs = "--tlsrec 1+s --split 1",
            udpBypass = true,
            discordScreenShareSafeMode = true,
            ipv6Enabled = true,
            permanentAlwaysOn = true,
            showLiveTrafficNotification = true,
            autoStartOnBoot = true,
            autoCheckUpdates = false,
            splitTunnelMode = com.ryandpi.android.engine.SplitTunnelMode.ONLY_SELECTED,
            excludedPackages = setOf("com.bank.app", "com.game.fps"),
            selectedOnlyPackages = setOf("com.discord", "com.discord.phoenix"),
            activeEngineMode = ActiveTunnelEngineMode.RYAN_VPN,
            activeStrategyLabel = "TR Zero-Lag (24ms)"
        )
        val json = RyanDpiSettings.toJsonObject(original)
        val restored = RyanDpiSettings.fromJsonObject(JSONObject(json.toString()))
        assertEquals(original, restored)
    }

    @Test
    fun socksGatewayHealthAndNetworkChangeFlushWorkCleanly() {
        val mockUpstream = ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"))
        val mockThread = Thread {
            while (!mockUpstream.isClosed) {
                val s = try { mockUpstream.accept() } catch (_: Exception) { break }
                Thread {
                    s.use { sock ->
                        runCatching {
                            val inp = DataInputStream(sock.getInputStream())
                            val out = sock.getOutputStream()
                            inp.readUnsignedByte()
                            inp.readFully(ByteArray(inp.readUnsignedByte()))
                            out.write(byteArrayOf(0x05, 0x00)); out.flush()
                            inp.readUnsignedByte(); inp.readUnsignedByte(); inp.readUnsignedByte()
                            val atyp = inp.readUnsignedByte()
                            when (atyp) {
                                0x01 -> inp.readFully(ByteArray(4))
                                0x04 -> inp.readFully(ByteArray(16))
                                0x03 -> inp.readFully(ByteArray(inp.readUnsignedByte()))
                            }
                            inp.readUnsignedShort()
                            out.write(byteArrayOf(0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80)); out.flush()
                            val buf = ByteArray(1024)
                            while (true) {
                                val n = inp.read(buf)
                                if (n <= 0) break
                                out.write(buf, 0, n); out.flush()
                            }
                        }
                    }
                }.start()
            }
        }.apply { isDaemon = true; start() }

        val resolver = DohDnsResolver(listOf(DohProvider.CLOUDFLARE.endpointUrl))
        val gateway = RyanDpiSocksGateway(0, mockUpstream.localPort, resolver)
        assertFalse(gateway.isHealthy())
        gateway.start()
        try {
            assertTrue("Gateway must report healthy while running", gateway.isHealthy())
            gateway.onNetworkChanged()
            assertTrue("Gateway must remain healthy immediately after onNetworkChanged()", gateway.isHealthy())

            // Fresh TCP connection immediately after onNetworkChanged() must succeed cleanly
            Socket("127.0.0.1", gateway.boundPort).use { sock ->
                sock.soTimeout = 3000
                val out = sock.getOutputStream()
                val inp = DataInputStream(sock.getInputStream())
                out.write(byteArrayOf(0x05, 0x01, 0x00)); out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                out.write(byteArrayOf(0x05, 0x01, 0x00, 0x01, 1, 1, 1, 1, 0x01, 0xBB.toByte())); out.flush()
                assertEquals(0x05, inp.readUnsignedByte())
                assertEquals(0x00, inp.readUnsignedByte())
                inp.readFully(ByteArray(8))
                out.write("OK".toByteArray()); out.flush()
                val echo = ByteArray(2)
                inp.readFully(echo)
                assertEquals("OK", String(echo))
            }
        } finally {
            gateway.stop()
            assertFalse("Gateway must report unhealthy after stop()", gateway.isHealthy())
            runCatching { mockUpstream.close() }
        }
    }
}
