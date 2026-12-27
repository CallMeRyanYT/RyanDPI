package com.ryandpi.android.engine

import java.io.EOFException
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketAddress
import java.net.StandardSocketOptions
import java.nio.ByteBuffer
import java.nio.channels.DatagramChannel
import java.nio.channels.SelectionKey
import java.nio.channels.Selector
import java.nio.channels.ServerSocketChannel
import java.nio.channels.SocketChannel
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.ExecutorService
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * Ultra-low-CPU non-blocking NIO RFC 1928 SOCKS5 gateway on 127.0.0.1:1080 in front of ciadpi (127.0.0.1:1081).
 *
 * Performance architecture (v3.2.1):
 * - 1 single NIO Selector thread (`ryandpi-nio-tcp`) multiplexes ALL active TCP streams on the phone
 *   using a single reusable 32 KB DirectByteBuffer (zero per-connection threads, zero GC churn).
 * - 1 single NIO Selector thread (`ryandpi-nio-udp`) multiplexes ALL active UDP associations (including
 *   control-channel EOF monitoring and upstream ciadpi UDP relays) using a single reusable 8 KB DirectByteBuffer.
 * - DNS cache hits (UDP/53) resolve inline in <0.05ms with zero thread dispatch; cache misses run on a
 *   bounded 4-thread pool with in-flight deduplication.
 * - ISP-throttled QUIC UDP/443 packets are dropped in O(1) without creating upstream sockets or threads.
 * - Android Private DNS probes to 10.10.10.2:853 are refused in <1ms.
 */
class RyanDpiSocksGateway(
    private val listenPort: Int,
    private val upstreamCiadpiPort: Int,
    private val dohResolver: DohDnsResolver,
    private val blockQuicUdp443: Boolean = true
) {
    companion object {
        private const val TCP_DIRECT_BUF_SIZE = 32 * 1024
        private const val UDP_DIRECT_BUF_SIZE = 8 * 1024
        private const val TCP_IDLE_TIMEOUT_NS = 180_000_000_000L // 180s
        private const val UDP_IDLE_TIMEOUT_NS = 30_000_000_000L  // 30s
        private const val SWEEP_INTERVAL_NS = 10_000_000_000L    // 10s
        private const val VIRTUAL_DNS_IP = RyanDpiSettings.VIRTUAL_DNS_IPV4
    }

    private val running = AtomicBoolean(false)
    private var serverChannel: ServerSocketChannel? = null
    private var acceptThread: Thread? = null

    private var tcpSelector: Selector? = null
    private var tcpRelayThread: Thread? = null
    private val pendingTcpPairs = ConcurrentLinkedQueue<TcpRelayPair>()
    private val activeTcpPairs = ConcurrentHashMap.newKeySet<TcpRelayPair>()

    private var udpSelector: Selector? = null
    private var udpRelayThread: Thread? = null
    private val pendingUdpOps = ConcurrentLinkedQueue<() -> Unit>()
    private val activeUdpSessions = ConcurrentHashMap.newKeySet<UdpRelaySession>()

    // Transient short-lived handshake workers only (handshake takes <0.5ms on loopback, then hands off to NIO Selector)
    // CallerRunsPolicy prevents Dropped/RejectedExecution bursts when dozens of apps wake simultaneously on Wi-Fi reconnect.
    private val handshakeExecutor: ExecutorService = ThreadPoolExecutor(
        0, 32, 15L, TimeUnit.SECONDS, LinkedBlockingQueue(512),
        { r -> Thread(r, "ryandpi-hs").apply { isDaemon = true } },
        ThreadPoolExecutor.CallerRunsPolicy()
    ).apply { allowCoreThreadTimeOut(true) }

    // Bounded DoH network lookup pool (only hit on DNS cache misses)
    private val dnsExecutor: ExecutorService = ThreadPoolExecutor(
        0, 4, 20L, TimeUnit.SECONDS, ArrayBlockingQueue(64),
        { r -> Thread(r, "ryandpi-doh").apply { isDaemon = true } },
        ThreadPoolExecutor.DiscardOldestPolicy()
    ).apply { allowCoreThreadTimeOut(true) }

    val boundPort: Int
        get() = (serverChannel?.localAddress as? InetSocketAddress)?.port ?: listenPort

    fun start() {
        if (!running.compareAndSet(false, true)) return

        val tSel = Selector.open()
        val uSel = Selector.open()
        tcpSelector = tSel
        udpSelector = uSel

        val ssc = ServerSocketChannel.open().apply {
            setOption(StandardSocketOptions.SO_REUSEADDR, true)
            bind(InetSocketAddress(InetAddress.getByName("127.0.0.1"), listenPort), 256)
            configureBlocking(true)
        }
        serverChannel = ssc

        tcpRelayThread = Thread({ runTcpSelectorLoop(tSel) }, "ryandpi-nio-tcp").apply {
            isDaemon = true
            start()
        }
        udpRelayThread = Thread({ runUdpSelectorLoop(uSel) }, "ryandpi-nio-udp").apply {
            isDaemon = true
            start()
        }

        acceptThread = Thread({
            while (running.get() && ssc.isOpen) {
                val client = try {
                    ssc.accept()
                } catch (_: IOException) {
                    if (!running.get() || !ssc.isOpen) break
                    // Transient accept error (e.g. client reset or temporary EMFILE): NEVER kill the gateway!
                    runCatching { Thread.sleep(50) }
                    continue
                } catch (_: Throwable) {
                    if (!running.get() || !ssc.isOpen) break
                    runCatching { Thread.sleep(50) }
                    continue
                }
                if (client == null) continue
                configureTcpChannel(client, blocking = true)
                try {
                    handshakeExecutor.execute {
                        handleClientHandshake(client)
                    }
                } catch (_: Exception) {
                    runCatching { client.close() }
                }
            }
        }, "ryandpi-socks-accept").apply {
            isDaemon = true
            start()
        }

        LogRepository.info("Zero-Lag NIO DoH SOCKS5 Gateway listening on 127.0.0.1:$boundPort -> ciadpi:$upstreamCiadpiPort")
    }

    fun stop() {
        if (!running.compareAndSet(true, false)) return
        runCatching { serverChannel?.close() }
        serverChannel = null

        pendingTcpPairs.clear()
        for (pair in activeTcpPairs) pair.close()
        activeTcpPairs.clear()
        runCatching { tcpSelector?.wakeup() }
        runCatching { tcpSelector?.close() }
        tcpSelector = null

        pendingUdpOps.clear()
        for (sess in activeUdpSessions) sess.close()
        activeUdpSessions.clear()
        runCatching { udpSelector?.wakeup() }
        runCatching { udpSelector?.close() }
        udpSelector = null

        runCatching { handshakeExecutor.shutdownNow() }
        runCatching { dnsExecutor.shutdownNow() }
        runCatching { dohResolver.close() }
    }

    fun isHealthy(): Boolean {
        if (!running.get()) return false
        val ssc = serverChannel ?: return false
        if (!ssc.isOpen) return false
        if (acceptThread?.isAlive != true) return false
        if (tcpRelayThread?.isAlive != true) return false
        if (udpRelayThread?.isAlive != true) return false
        return true
    }

    /**
     * Called on physical Wi-Fi <-> Cellular handoff or Wi-Fi IP change.
     * Flushes stale TCP/UDP relay sockets bound to the previous dead interface so apps immediately
     * reconnect on the new interface instead of hanging for up to 180 seconds.
     */
    fun onNetworkChanged() {
        dohResolver.onNetworkChanged()
        for (pair in activeTcpPairs) {
            pair.close()
        }
        for (sess in activeUdpSessions) {
            // Drop stale upstream UDP relays bound to the old physical interface while keeping local DNS sessions responsive
            if (sess.upUdp != null || sess.upCtrl != null) {
                sess.close()
            }
        }
        runCatching { tcpSelector?.wakeup() }
        runCatching { udpSelector?.wakeup() }
    }

    /**
     * Aggressively sweeps idle TCP/UDP relay sessions when Android signals memory pressure (onTrimMemory).
     */
    fun trimMemory(aggressive: Boolean) {
        val nowNs = System.nanoTime()
        val tcpCutoff = if (aggressive) 20_000_000_000L else 60_000_000_000L
        val udpCutoff = if (aggressive) 8_000_000_000L else 15_000_000_000L
        for (pair in activeTcpPairs) {
            if (nowNs - pair.lastActivityNs > tcpCutoff) {
                pair.close()
            }
        }
        for (sess in activeUdpSessions) {
            if (nowNs - sess.lastActivityNs > udpCutoff) {
                sess.close()
            }
        }
        dohResolver.trimMemory(aggressive)
    }

    private fun configureTcpChannel(ch: SocketChannel, blocking: Boolean) {
        runCatching { ch.configureBlocking(blocking) }
        runCatching { ch.setOption(StandardSocketOptions.TCP_NODELAY, true) }
        runCatching { ch.setOption(StandardSocketOptions.SO_KEEPALIVE, true) }
        runCatching { ch.setOption(StandardSocketOptions.SO_RCVBUF, 65536) }
        runCatching { ch.setOption(StandardSocketOptions.SO_SNDBUF, 65536) }
        if (blocking) {
            runCatching { ch.socket().soTimeout = 5_000 }
        }
    }

    // --- Handshake Stage (exact byte reads, ZERO BufferedInputStream over-read!) ---

    private fun readExact(ch: SocketChannel, dst: ByteArray, offset: Int = 0, len: Int = dst.size) {
        val bb = ByteBuffer.wrap(dst, offset, len)
        while (bb.hasRemaining()) {
            val n = ch.read(bb)
            if (n < 0) throw EOFException("Unexpected EOF during SOCKS5 handshake")
        }
    }

    private fun writeFully(ch: SocketChannel, data: ByteArray) {
        val bb = ByteBuffer.wrap(data)
        while (bb.hasRemaining()) {
            ch.write(bb)
        }
    }

    private fun sendSocksReply(ch: SocketChannel, repCode: Int) {
        writeFully(ch, byteArrayOf(0x05, repCode.toByte(), 0x00, 0x01, 0, 0, 0, 0, 0, 0))
    }

    private fun handleClientHandshake(client: SocketChannel) {
        var handedOff = false
        try {
            val hdr2 = ByteArray(2)
            readExact(client, hdr2)
            if ((hdr2[0].toInt() and 0xFF) != 0x05) return
            val nMethods = hdr2[1].toInt() and 0xFF
            if (nMethods > 0) {
                readExact(client, ByteArray(nMethods))
            }
            writeFully(client, byteArrayOf(0x05, 0x00))

            // Request header: VER CMD RSV ATYP
            val reqHdr = ByteArray(4)
            readExact(client, reqHdr)
            if ((reqHdr[0].toInt() and 0xFF) != 0x05) return
            val cmd = reqHdr[1].toInt() and 0xFF
            val rsv = reqHdr[2].toInt() and 0xFF
            val atyp = reqHdr[3].toInt() and 0xFF

            val addrPayload: ByteArray
            val dstHost: String
            when (atyp) {
                0x01 -> {
                    addrPayload = ByteArray(4)
                    readExact(client, addrPayload)
                    dstHost = InetAddress.getByAddress(addrPayload).hostAddress ?: ""
                }
                0x03 -> {
                    val lenBuf = ByteArray(1)
                    readExact(client, lenBuf)
                    val len = lenBuf[0].toInt() and 0xFF
                    addrPayload = ByteArray(1 + len)
                    addrPayload[0] = len.toByte()
                    readExact(client, addrPayload, 1, len)
                    dstHost = String(addrPayload, 1, len, Charsets.US_ASCII)
                }
                0x04 -> {
                    addrPayload = ByteArray(16)
                    readExact(client, addrPayload)
                    dstHost = InetAddress.getByAddress(addrPayload).hostAddress ?: ""
                }
                else -> {
                    sendSocksReply(client, 0x08)
                    return
                }
            }

            val portBuf = ByteArray(2)
            readExact(client, portBuf)
            val portHi = portBuf[0].toInt() and 0xFF
            val portLo = portBuf[1].toInt() and 0xFF
            val dstPort = (portHi shl 8) or portLo

            when (cmd) {
                0x01 -> handedOff = handleTcpConnectHandshake(
                    client, rsv, atyp, addrPayload, portHi, portLo, dstHost, dstPort
                )
                0x03 -> handedOff = handleUdpAssociateHandshake(client)
                else -> sendSocksReply(client, 0x07)
            }
        } catch (_: Exception) {
            // Normal close / reset
        } finally {
            if (!handedOff) {
                runCatching { client.close() }
            }
        }
    }

    private fun handleTcpConnectHandshake(
        client: SocketChannel,
        rsv: Int,
        atyp: Int,
        addrPayload: ByteArray,
        portHi: Int,
        portLo: Int,
        dstHost: String,
        dstPort: Int
    ): Boolean {
        // Fast-refuse Android Private DNS probe on virtual DNS IP (10.10.10.2:853) in <1ms
        if (dstHost == VIRTUAL_DNS_IP && dstPort != 53) {
            sendSocksReply(client, 0x05)
            return false
        }

        // DNS-over-TCP (rare fallback for truncated DNS responses > 512 bytes)
        if (dstPort == 53) {
            sendSocksReply(client, 0x00)
            handleDnsOverTcp(client)
            return false
        }

        val upstream = SocketChannel.open()
        var handedOff = false
        try {
            configureTcpChannel(upstream, blocking = true)
            upstream.socket().connect(InetSocketAddress("127.0.0.1", upstreamCiadpiPort), 4000)

            // Upstream SOCKS5 greeting
            writeFully(upstream, byteArrayOf(0x05, 0x01, 0x00))
            val greet = ByteArray(2)
            readExact(upstream, greet)
            if ((greet[0].toInt() and 0xFF) != 0x05 || (greet[1].toInt() and 0xFF) != 0x00) {
                sendSocksReply(client, 0x01)
                return false
            }

            // Forward exact SOCKS5 CONNECT request to ciadpi
            val reqBuf = ByteArray(4 + addrPayload.size + 2)
            reqBuf[0] = 0x05
            reqBuf[1] = 0x01
            reqBuf[2] = rsv.toByte()
            reqBuf[3] = atyp.toByte()
            System.arraycopy(addrPayload, 0, reqBuf, 4, addrPayload.size)
            reqBuf[4 + addrPayload.size] = portHi.toByte()
            reqBuf[5 + addrPayload.size] = portLo.toByte()
            writeFully(upstream, reqBuf)

            // Read upstream reply header and mirror directly back to client
            val repHdr = ByteArray(4)
            readExact(upstream, repHdr)
            val repCode = repHdr[1].toInt() and 0xFF
            val repAtyp = repHdr[3].toInt() and 0xFF
            val repAddr: ByteArray = when (repAtyp) {
                0x01 -> ByteArray(4).also { readExact(upstream, it) }
                0x03 -> {
                    val lb = ByteArray(1)
                    readExact(upstream, lb)
                    val l = lb[0].toInt() and 0xFF
                    ByteArray(1 + l).also {
                        it[0] = l.toByte()
                        readExact(upstream, it, 1, l)
                    }
                }
                0x04 -> ByteArray(16).also { readExact(upstream, it) }
                else -> {
                    sendSocksReply(client, 0x01)
                    return false
                }
            }
            val repPort = ByteArray(2).also { readExact(upstream, it) }

            val replyOut = ByteArray(4 + repAddr.size + 2)
            System.arraycopy(repHdr, 0, replyOut, 0, 4)
            System.arraycopy(repAddr, 0, replyOut, 4, repAddr.size)
            replyOut[4 + repAddr.size] = repPort[0]
            replyOut[5 + repAddr.size] = repPort[1]
            writeFully(client, replyOut)

            if (repCode != 0x00) return false

            // Switch both sockets to non-blocking mode and hand off to the single NIO TCP Selector thread!
            client.socket().soTimeout = 0
            upstream.socket().soTimeout = 0
            client.configureBlocking(false)
            upstream.configureBlocking(false)

            val sel = tcpSelector ?: return false
            if (!running.get()) return false

            val pair = TcpRelayPair(client, upstream)
            activeTcpPairs.add(pair)
            pendingTcpPairs.add(pair)
            sel.wakeup()
            handedOff = true
            return true
        } catch (_: Exception) {
            runCatching { sendSocksReply(client, 0x05) }
            return false
        } finally {
            if (!handedOff) {
                runCatching { upstream.close() }
            }
        }
    }

    private fun handleDnsOverTcp(client: SocketChannel) {
        try {
            client.socket().soTimeout = 10_000
            val lenBuf = ByteArray(2)
            while (running.get()) {
                try {
                    readExact(client, lenBuf)
                } catch (_: EOFException) {
                    break
                }
                val len = ((lenBuf[0].toInt() and 0xFF) shl 8) or (lenBuf[1].toInt() and 0xFF)
                if (len <= 0 || len > 65535) break
                val query = ByteArray(len)
                readExact(client, query)
                val response = dohResolver.lookupCached(query) ?: dohResolver.resolveWireQuery(query)
                val framed = ByteArray(2 + response.size)
                framed[0] = ((response.size ushr 8) and 0xFF).toByte()
                framed[1] = (response.size and 0xFF).toByte()
                System.arraycopy(response, 0, framed, 2, response.size)
                writeFully(client, framed)
            }
        } catch (_: IOException) {
            // Client closed TCP DNS connection
        }
    }

    // --- Single-Thread Non-Blocking NIO TCP Selector Loop ---

    private inner class TcpRelayPair(
        val client: SocketChannel,
        val upstream: SocketChannel
    ) {
        var clientKey: SelectionKey? = null
        var upstreamKey: SelectionKey? = null
        var clientToUpPending: ByteBuffer? = null
        var upToClientPending: ByteBuffer? = null
        var clientEof: Boolean = false
        var upEof: Boolean = false
        var lastActivityNs: Long = System.nanoTime()
        private val closed = AtomicBoolean(false)

        fun isClosed(): Boolean = closed.get()

        fun close() {
            if (!closed.compareAndSet(false, true)) return
            activeTcpPairs.remove(this)
            runCatching { clientKey?.cancel() }
            runCatching { upstreamKey?.cancel() }
            runCatching { client.close() }
            runCatching { upstream.close() }
            clientToUpPending = null
            upToClientPending = null
        }
    }

    private class TcpEndpointTag(val pair: TcpRelayPair, val isClient: Boolean)

    private fun runTcpSelectorLoop(sel: Selector) {
        val sharedBuf = ByteBuffer.allocateDirect(TCP_DIRECT_BUF_SIZE)
        var lastSweepNs = System.nanoTime()

        while (running.get()) {
            // Register newly handed-off TCP pairs
            while (true) {
                val pair = pendingTcpPairs.poll() ?: break
                if (pair.isClosed()) continue
                try {
                    pair.clientKey = pair.client.register(sel, SelectionKey.OP_READ, TcpEndpointTag(pair, true))
                    pair.upstreamKey = pair.upstream.register(sel, SelectionKey.OP_READ, TcpEndpointTag(pair, false))
                } catch (_: Exception) {
                    pair.close()
                }
            }

            val readyCount = try {
                sel.select(5_000L)
            } catch (_: Throwable) {
                if (!running.get() || !sel.isOpen) break
                runCatching { Thread.sleep(25) }
                continue
            }

            if (readyCount > 0) {
                val it = sel.selectedKeys().iterator()
                while (it.hasNext()) {
                    val key = it.next()
                    it.remove()
                    if (!key.isValid) continue
                    val tag = key.attachment() as? TcpEndpointTag ?: continue
                    val pair = tag.pair
                    if (pair.isClosed()) continue

                    try {
                        val readyOps = key.readyOps()
                        if ((readyOps and SelectionKey.OP_READ) != 0) {
                            relayTcpRead(pair, tag.isClient, sharedBuf)
                        }
                        if (!pair.isClosed() && key.isValid && (readyOps and SelectionKey.OP_WRITE) != 0) {
                            relayTcpWrite(pair, tag.isClient)
                        }
                    } catch (_: Exception) {
                        pair.close()
                    }
                }
            }

            val nowNs = System.nanoTime()
            if (nowNs - lastSweepNs >= SWEEP_INTERVAL_NS) {
                lastSweepNs = nowNs
                for (pair in activeTcpPairs) {
                    if (nowNs - pair.lastActivityNs > TCP_IDLE_TIMEOUT_NS) {
                        pair.close()
                    }
                }
            }
        }
    }

    private fun relayTcpRead(pair: TcpRelayPair, fromClient: Boolean, sharedBuf: ByteBuffer) {
        val src = if (fromClient) pair.client else pair.upstream
        val dst = if (fromClient) pair.upstream else pair.client
        val srcKey = if (fromClient) pair.clientKey else pair.upstreamKey
        val dstKey = if (fromClient) pair.upstreamKey else pair.clientKey

        sharedBuf.clear()
        val n = src.read(sharedBuf)
        pair.lastActivityNs = System.nanoTime()

        if (n < 0) {
            if (fromClient) pair.clientEof = true else pair.upEof = true
            if (srcKey != null && srcKey.isValid) {
                srcKey.interestOps(srcKey.interestOps() and SelectionKey.OP_READ.inv())
            }
            val pendingToDst = if (fromClient) pair.clientToUpPending else pair.upToClientPending
            if (pendingToDst == null) {
                runCatching { dst.shutdownOutput() }
                if (pair.clientEof && pair.upEof && pair.clientToUpPending == null && pair.upToClientPending == null) {
                    pair.close()
                }
            }
            return
        }

        if (n == 0) return

        sharedBuf.flip()
        dst.write(sharedBuf)
        if (sharedBuf.hasRemaining()) {
            // Backpressure: pause OP_READ on src and wait for OP_WRITE on dst
            val rem = ByteBuffer.allocate(sharedBuf.remaining())
            rem.put(sharedBuf)
            rem.flip()
            if (fromClient) pair.clientToUpPending = rem else pair.upToClientPending = rem
            if (srcKey != null && srcKey.isValid) {
                srcKey.interestOps(srcKey.interestOps() and SelectionKey.OP_READ.inv())
            }
            if (dstKey != null && dstKey.isValid) {
                dstKey.interestOps(dstKey.interestOps() or SelectionKey.OP_WRITE)
            }
        }
    }

    private fun relayTcpWrite(pair: TcpRelayPair, toClient: Boolean) {
        val dst = if (toClient) pair.client else pair.upstream
        val srcKey = if (toClient) pair.upstreamKey else pair.clientKey
        val dstKey = if (toClient) pair.clientKey else pair.upstreamKey
        val pending = if (toClient) pair.upToClientPending else pair.clientToUpPending

        if (pending == null) {
            if (dstKey != null && dstKey.isValid) {
                dstKey.interestOps(dstKey.interestOps() and SelectionKey.OP_WRITE.inv())
            }
            return
        }

        dst.write(pending)
        pair.lastActivityNs = System.nanoTime()
        if (!pending.hasRemaining()) {
            if (toClient) pair.upToClientPending = null else pair.clientToUpPending = null
            if (dstKey != null && dstKey.isValid) {
                dstKey.interestOps(dstKey.interestOps() and SelectionKey.OP_WRITE.inv())
            }
            val srcEof = if (toClient) pair.upEof else pair.clientEof
            if (srcEof) {
                runCatching { dst.shutdownOutput() }
                if (pair.clientEof && pair.upEof && pair.clientToUpPending == null && pair.upToClientPending == null) {
                    pair.close()
                }
            } else if (srcKey != null && srcKey.isValid) {
                srcKey.interestOps(srcKey.interestOps() or SelectionKey.OP_READ)
            }
        }
    }

    // --- Single-Thread Non-Blocking NIO UDP Selector Loop ---

    private inner class UdpRelaySession(
        val controlChannel: SocketChannel,
        val localUdp: DatagramChannel
    ) {
        var controlKey: SelectionKey? = null
        var localUdpKey: SelectionKey? = null
        var upCtrl: SocketChannel? = null
        var upCtrlKey: SelectionKey? = null
        var upUdp: DatagramChannel? = null
        var upUdpKey: SelectionKey? = null
        @Volatile var upTarget: InetSocketAddress? = null
        val connectingUpstream = AtomicBoolean(false)
        val lastClientAddr = AtomicReference<SocketAddress?>(null)
        val queuedInitialPackets = ConcurrentLinkedQueue<ByteArray>()
        @Volatile var lastActivityNs: Long = System.nanoTime()
        private val closed = AtomicBoolean(false)

        fun isClosed(): Boolean = closed.get()

        fun close() {
            if (!closed.compareAndSet(false, true)) return
            activeUdpSessions.remove(this)
            queuedInitialPackets.clear()
            runCatching { controlKey?.cancel() }
            runCatching { localUdpKey?.cancel() }
            runCatching { upCtrlKey?.cancel() }
            runCatching { upUdpKey?.cancel() }
            runCatching { controlChannel.close() }
            runCatching { localUdp.close() }
            runCatching { upCtrl?.close() }
            runCatching { upUdp?.close() }
        }
    }

    private enum class UdpChannelRole { CONTROL, LOCAL_UDP, UPSTREAM_CTRL, UPSTREAM_UDP }
    private class UdpChannelTag(val session: UdpRelaySession, val role: UdpChannelRole)

    private fun handleUdpAssociateHandshake(client: SocketChannel): Boolean {
        val sel = udpSelector ?: return false
        if (!running.get()) return false

        val localUdp = DatagramChannel.open()
        try {
            localUdp.setOption(StandardSocketOptions.SO_RCVBUF, 32768)
            localUdp.setOption(StandardSocketOptions.SO_SNDBUF, 32768)
            localUdp.bind(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0))
            localUdp.configureBlocking(false)

            val relayPort = (localUdp.localAddress as InetSocketAddress).port
            writeFully(
                client,
                byteArrayOf(
                    0x05, 0x00, 0x00, 0x01,
                    127, 0, 0, 1,
                    ((relayPort ushr 8) and 0xFF).toByte(),
                    (relayPort and 0xFF).toByte()
                )
            )

            client.socket().soTimeout = 0
            client.configureBlocking(false)

            val sess = UdpRelaySession(client, localUdp)
            activeUdpSessions.add(sess)
            pendingUdpOps.add {
                if (!sess.isClosed()) {
                    try {
                        sess.controlKey = sess.controlChannel.register(
                            sel, SelectionKey.OP_READ, UdpChannelTag(sess, UdpChannelRole.CONTROL)
                        )
                        sess.localUdpKey = sess.localUdp.register(
                            sel, SelectionKey.OP_READ, UdpChannelTag(sess, UdpChannelRole.LOCAL_UDP)
                        )
                    } catch (_: Exception) {
                        sess.close()
                    }
                }
            }
            sel.wakeup()
            return true
        } catch (_: Exception) {
            runCatching { localUdp.close() }
            return false
        }
    }

    private fun runUdpSelectorLoop(sel: Selector) {
        val sharedBuf = ByteBuffer.allocateDirect(UDP_DIRECT_BUF_SIZE)
        val scratchCtrl = ByteBuffer.allocate(64)
        var lastSweepNs = System.nanoTime()

        while (running.get()) {
            while (true) {
                val op = pendingUdpOps.poll() ?: break
                runCatching { op() }
            }

            val readyCount = try {
                sel.select(5_000L)
            } catch (_: Throwable) {
                if (!running.get() || !sel.isOpen) break
                runCatching { Thread.sleep(25) }
                continue
            }

            if (readyCount > 0) {
                val it = sel.selectedKeys().iterator()
                while (it.hasNext()) {
                    val key = it.next()
                    it.remove()
                    if (!key.isValid) continue
                    val tag = key.attachment() as? UdpChannelTag ?: continue
                    val sess = tag.session
                    if (sess.isClosed()) continue

                    try {
                        when (tag.role) {
                            UdpChannelRole.CONTROL -> {
                                scratchCtrl.clear()
                                val n = sess.controlChannel.read(scratchCtrl)
                                if (n < 0) sess.close()
                            }
                            UdpChannelRole.UPSTREAM_CTRL -> {
                                scratchCtrl.clear()
                                val n = sess.upCtrl?.read(scratchCtrl) ?: -1
                                if (n < 0) sess.close()
                            }
                            UdpChannelRole.LOCAL_UDP -> {
                                handleLocalUdpReadable(sess, sharedBuf)
                            }
                            UdpChannelRole.UPSTREAM_UDP -> {
                                handleUpstreamUdpReadable(sess, sharedBuf)
                            }
                        }
                    } catch (_: Exception) {
                        sess.close()
                    }
                }
            }

            val nowNs = System.nanoTime()
            if (nowNs - lastSweepNs >= SWEEP_INTERVAL_NS) {
                lastSweepNs = nowNs
                for (sess in activeUdpSessions) {
                    if (nowNs - sess.lastActivityNs > UDP_IDLE_TIMEOUT_NS) {
                        sess.close()
                    }
                }
            }
        }
    }

    private fun handleLocalUdpReadable(sess: UdpRelaySession, sharedBuf: ByteBuffer) {
        sharedBuf.clear()
        val sender = sess.localUdp.receive(sharedBuf) ?: return
        sharedBuf.flip()
        val len = sharedBuf.remaining()
        if (len < 10) return

        sess.lastActivityNs = System.nanoTime()
        sess.lastClientAddr.set(sender)

        // Parse RFC 1928 UDP header directly out of DirectByteBuffer (zero copy!)
        val frag = sharedBuf.get(2).toInt() and 0xFF
        if (frag != 0) return
        val atyp = sharedBuf.get(3).toInt() and 0xFF
        val headerLen = when (atyp) {
            0x01 -> 4 + 4 + 2
            0x04 -> 4 + 16 + 2
            0x03 -> {
                val dLen = sharedBuf.get(4).toInt() and 0xFF
                4 + 1 + dLen + 2
            }
            else -> return
        }
        if (len < headerLen) return
        val dstPort = ((sharedBuf.get(headerLen - 2).toInt() and 0xFF) shl 8) or
            (sharedBuf.get(headerLen - 1).toInt() and 0xFF)

        if (dstPort == 53) {
            val headerCopy = ByteArray(headerLen)
            val queryCopy = ByteArray(len - headerLen)
            sharedBuf.get(headerCopy)
            sharedBuf.get(queryCopy)

            // Ultra-fast inline DNS cache hit (<0.05ms, zero thread dispatch!)
            val cachedReply = dohResolver.lookupCached(queryCopy)
            if (cachedReply != null) {
                sendUdpDnsResponse(sess, sender, headerCopy, cachedReply)
                return
            }

            // Cache miss: resolve asynchronously on bounded 4-thread DoH pool
            dnsExecutor.execute {
                if (sess.isClosed() || !running.get()) return@execute
                val dnsReply = dohResolver.resolveWireQuery(queryCopy)
                sendUdpDnsResponse(sess, sender, headerCopy, dnsReply)
            }
            return
        }

        if (blockQuicUdp443 && dstPort == 443) {
            // Drop ISP-throttled HTTP/3 QUIC UDP/443 in O(1) with zero socket/thread allocation
            return
        }

        // Non-DNS, non-QUIC UDP (Discord Voice, Roblox/Game UDP, STUN): forward to ciadpi
        val upSock = sess.upUdp
        val upTarget = sess.upTarget
        if (upSock != null && upTarget != null && upSock.isOpen) {
            runCatching { upSock.send(sharedBuf, upTarget) }
            return
        }

        // Queue packet (capped at 8) and lazily establish upstream ciadpi UDP associate off the selector thread
        if (sess.queuedInitialPackets.size < 8) {
            val pktCopy = ByteArray(len)
            sharedBuf.get(pktCopy)
            sess.queuedInitialPackets.offer(pktCopy)
        }
        if (sess.connectingUpstream.compareAndSet(false, true)) {
            runCatching {
                handshakeExecutor.execute {
                    establishUpstreamUdpRelay(sess)
                }
            }.onFailure {
                sess.connectingUpstream.set(false)
            }
        }
    }

    private fun sendUdpDnsResponse(
        sess: UdpRelaySession,
        sender: SocketAddress,
        headerCopy: ByteArray,
        dnsReply: ByteArray
    ) {
        if (sess.isClosed()) return
        val respPacket = ByteArray(headerCopy.size + dnsReply.size)
        System.arraycopy(headerCopy, 0, respPacket, 0, headerCopy.size)
        System.arraycopy(dnsReply, 0, respPacket, headerCopy.size, dnsReply.size)
        runCatching {
            if (sess.localUdp.isOpen) {
                sess.localUdp.send(ByteBuffer.wrap(respPacket), sender)
            }
        }
    }

    private fun handleUpstreamUdpReadable(sess: UdpRelaySession, sharedBuf: ByteBuffer) {
        val upSock = sess.upUdp ?: return
        sharedBuf.clear()
        upSock.receive(sharedBuf) ?: return
        sharedBuf.flip()
        if (!sharedBuf.hasRemaining()) return
        sess.lastActivityNs = System.nanoTime()
        val dest = sess.lastClientAddr.get() ?: return
        runCatching {
            if (sess.localUdp.isOpen) {
                sess.localUdp.send(sharedBuf, dest)
            }
        }
    }

    private fun establishUpstreamUdpRelay(sess: UdpRelaySession) {
        if (sess.isClosed() || !running.get()) return
        val ctrl = SocketChannel.open()
        var upUdp: DatagramChannel? = null
        var ok = false
        try {
            configureTcpChannel(ctrl, blocking = true)
            ctrl.socket().connect(InetSocketAddress("127.0.0.1", upstreamCiadpiPort), 4000)

            writeFully(ctrl, byteArrayOf(0x05, 0x01, 0x00))
            val greet = ByteArray(2)
            readExact(ctrl, greet)
            if ((greet[0].toInt() and 0xFF) != 0x05 || (greet[1].toInt() and 0xFF) != 0x00) return

            writeFully(ctrl, byteArrayOf(0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
            val repHdr = ByteArray(4)
            readExact(ctrl, repHdr)
            if ((repHdr[0].toInt() and 0xFF) != 0x05 || (repHdr[1].toInt() and 0xFF) != 0x00) return
            val atyp = repHdr[3].toInt() and 0xFF
            val bndIp: InetAddress = when (atyp) {
                0x01 -> InetAddress.getByAddress(ByteArray(4).also { readExact(ctrl, it) })
                0x04 -> InetAddress.getByAddress(ByteArray(16).also { readExact(ctrl, it) })
                0x03 -> {
                    val lb = ByteArray(1)
                    readExact(ctrl, lb)
                    val l = lb[0].toInt() and 0xFF
                    val db = ByteArray(l).also { readExact(ctrl, it) }
                    InetAddress.getByName(String(db, Charsets.US_ASCII))
                }
                else -> return
            }
            val portBuf = ByteArray(2).also { readExact(ctrl, it) }
            val bndPort = ((portBuf[0].toInt() and 0xFF) shl 8) or (portBuf[1].toInt() and 0xFF)
            if (bndPort <= 0) return

            val resolvedIp = if (bndIp.isAnyLocalAddress) InetAddress.getByName("127.0.0.1") else bndIp
            val target = InetSocketAddress(resolvedIp, bndPort)

            val udp = DatagramChannel.open().apply {
                setOption(StandardSocketOptions.SO_RCVBUF, 32768)
                setOption(StandardSocketOptions.SO_SNDBUF, 32768)
                bind(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0))
                configureBlocking(false)
            }
            upUdp = udp
            ctrl.socket().soTimeout = 0
            ctrl.configureBlocking(false)

            val sel = udpSelector ?: return
            if (sess.isClosed() || !running.get()) return

            sess.upCtrl = ctrl
            sess.upUdp = udp
            sess.upTarget = target

            pendingUdpOps.add {
                if (sess.isClosed()) {
                    runCatching { ctrl.close() }
                    runCatching { udp.close() }
                } else {
                    try {
                        sess.upCtrlKey = ctrl.register(sel, SelectionKey.OP_READ, UdpChannelTag(sess, UdpChannelRole.UPSTREAM_CTRL))
                        sess.upUdpKey = udp.register(sel, SelectionKey.OP_READ, UdpChannelTag(sess, UdpChannelRole.UPSTREAM_UDP))
                        while (true) {
                            val pkt = sess.queuedInitialPackets.poll() ?: break
                            runCatching { udp.send(ByteBuffer.wrap(pkt), target) }
                        }
                    } catch (_: Exception) {
                        sess.close()
                    }
                }
            }
            sel.wakeup()
            ok = true
        } catch (_: Exception) {
            // Upstream UDP relay unavailable
        } finally {
            if (!ok) {
                runCatching { ctrl.close() }
                runCatching { upUdp?.close() }
                sess.queuedInitialPackets.clear()
                sess.connectingUpstream.set(false)
            }
        }
    }
}
