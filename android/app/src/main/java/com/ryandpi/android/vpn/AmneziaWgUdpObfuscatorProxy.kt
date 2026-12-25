package com.ryandpi.android.vpn

import com.ryandpi.android.engine.LogRepository
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Wire-compatible AmneziaWG 1.0 local UDP obfuscation relay for Android.
 * Lets official upstream sing-box 1.14+ (libsingbox.so speaking standard WireGuard to 127.0.0.1:localPort)
 * connect seamlessly to AmneziaWG servers bypassing Russian TSPU WireGuard handshake blocks:
 *   - Sends Jc random junk packets ([Jmin..Jmax] bytes) before every Handshake Initiation (type=1).
 *   - Prepends S1/S2 random padding bytes to Handshake Initiation / Response.
 *   - Rewrites WireGuard message type headers (1..4) <-> custom H1..H4 uint32 LE magic values.
 */
class AmneziaWgUdpObfuscatorProxy(
    remoteHost: String,
    remotePort: Int,
    private val params: AmneziaWgParams
) {
    companion object {
        private val rng = SecureRandom()

        fun readUInt32LE(data: ByteArray, offset: Int): Long {
            return ByteBuffer.wrap(data, offset, 4)
                .order(ByteOrder.LITTLE_ENDIAN)
                .int.toLong() and 0xFFFFFFFFL
        }

        fun writeUInt32LE(data: ByteArray, offset: Int, value: Long) {
            val v = (value and 0xFFFFFFFFL).toInt()
            data[offset] = (v and 0xFF).toByte()
            data[offset + 1] = ((v ushr 8) and 0xFF).toByte()
            data[offset + 2] = ((v ushr 16) and 0xFF).toByte()
            data[offset + 3] = ((v ushr 24) and 0xFF).toByte()
        }

        /**
         * Pure, unit-testable AmneziaWG 1.0 outbound packet transformation.
         * Returns (junkPacketsBefore, obfuscatedPacket).
         */
        fun transformOutboundPacket(wgPacket: ByteArray, p: AmneziaWgParams): Pair<List<ByteArray>, ByteArray> {
            val junk = mutableListOf<ByteArray>()
            if (wgPacket.size < 4) return junk to wgPacket.copyOf()

            val msgType = readUInt32LE(wgPacket, 0)
            return when {
                msgType == 1L && wgPacket.size == 148 -> {
                    for (i in 0 until p.jc) {
                        val len = if (p.jmax > p.jmin) {
                            p.jmin + rng.nextInt(p.jmax - p.jmin + 1)
                        } else {
                            p.jmin
                        }.coerceAtLeast(16)
                        val j = ByteArray(len)
                        rng.nextBytes(j)
                        junk.add(j)
                    }
                    val out = ByteArray(p.s1 + wgPacket.size)
                    if (p.s1 > 0) {
                        val pad = ByteArray(p.s1)
                        rng.nextBytes(pad)
                        System.arraycopy(pad, 0, out, 0, p.s1)
                    }
                    System.arraycopy(wgPacket, 0, out, p.s1, wgPacket.size)
                    writeUInt32LE(out, p.s1, p.h1)
                    junk to out
                }
                msgType == 2L && wgPacket.size == 92 -> {
                    val out = ByteArray(p.s2 + wgPacket.size)
                    if (p.s2 > 0) {
                        val pad = ByteArray(p.s2)
                        rng.nextBytes(pad)
                        System.arraycopy(pad, 0, out, 0, p.s2)
                    }
                    System.arraycopy(wgPacket, 0, out, p.s2, wgPacket.size)
                    writeUInt32LE(out, p.s2, p.h2)
                    junk to out
                }
                msgType == 3L && wgPacket.size == 64 -> {
                    val out = wgPacket.copyOf()
                    writeUInt32LE(out, 0, p.h3)
                    junk to out
                }
                msgType == 4L && wgPacket.size >= 32 -> {
                    val out = wgPacket.copyOf()
                    writeUInt32LE(out, 0, p.h4)
                    junk to out
                }
                else -> junk to wgPacket.copyOf()
            }
        }

        /**
         * Pure, unit-testable AmneziaWG 1.0 inbound packet transformation.
         * Returns null for server junk packets so they are dropped cleanly.
         */
        fun tryTransformInboundPacket(awgPacket: ByteArray, length: Int, p: AmneziaWgParams): ByteArray? {
            if (length < 32 || length > awgPacket.size) return null

            if (length == 148 + p.s1 && readUInt32LE(awgPacket, p.s1) == p.h1) {
                val out = awgPacket.copyOfRange(p.s1, length)
                writeUInt32LE(out, 0, 1L)
                return out
            }
            if (length == 92 + p.s2 && readUInt32LE(awgPacket, p.s2) == p.h2) {
                val out = awgPacket.copyOfRange(p.s2, length)
                writeUInt32LE(out, 0, 2L)
                return out
            }
            if (length == 64 && readUInt32LE(awgPacket, 0) == p.h3) {
                val out = awgPacket.copyOfRange(0, length)
                writeUInt32LE(out, 0, 3L)
                return out
            }
            if (length >= 32 && readUInt32LE(awgPacket, 0) == p.h4) {
                val out = awgPacket.copyOfRange(0, length)
                writeUInt32LE(out, 0, 4L)
                return out
            }
            return null
        }
    }

    private val running = AtomicBoolean(true)
    private val localSocket = DatagramSocket(0, InetAddress.getByName("127.0.0.1"))
    private val remoteAddr = InetSocketAddress(InetAddress.getByName(remoteHost), remotePort)
    private val remoteSocket = DatagramSocket().apply { connect(remoteAddr) }

    @Volatile
    private var lastClientAddr: InetSocketAddress? = null

    val localPort: Int = localSocket.localPort

    private val localToRemoteThread = Thread({
        val buf = ByteArray(2048)
        while (running.get()) {
            try {
                val pkt = DatagramPacket(buf, buf.size)
                localSocket.receive(pkt)
                lastClientAddr = InetSocketAddress(pkt.address, pkt.port)
                val raw = buf.copyOfRange(0, pkt.length)
                val (junkList, transformed) = transformOutboundPacket(raw, params)
                for (j in junkList) {
                    remoteSocket.send(DatagramPacket(j, j.size))
                }
                remoteSocket.send(DatagramPacket(transformed, transformed.size))
            } catch (_: Exception) {
                if (!running.get()) break
            }
        }
    }, "awg-out").apply { isDaemon = true; start() }

    private val remoteToLocalThread = Thread({
        val buf = ByteArray(4096)
        while (running.get()) {
            try {
                val pkt = DatagramPacket(buf, buf.size)
                remoteSocket.receive(pkt)
                val target = lastClientAddr ?: continue
                val wg = tryTransformInboundPacket(buf, pkt.length, params) ?: continue
                localSocket.send(DatagramPacket(wg, wg.size, target))
            } catch (_: Exception) {
                if (!running.get()) break
            }
        }
    }, "awg-in").apply { isDaemon = true; start() }

    init {
        LogRepository.info("[AmneziaWG] Local UDP obfuscator 127.0.0.1:$localPort -> $remoteHost:$remotePort (Jc=${params.jc}, S1=${params.s1}, S2=${params.s2}, H1=${params.h1})")
    }

    fun stop() {
        if (!running.compareAndSet(true, false)) return
        runCatching { localSocket.close() }
        runCatching { remoteSocket.close() }
        runCatching { localToRemoteThread.interrupt() }
        runCatching { remoteToLocalThread.interrupt() }
    }
}
