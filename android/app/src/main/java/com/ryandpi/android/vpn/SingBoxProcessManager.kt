package com.ryandpi.android.vpn

import android.content.Context
import com.ryandpi.android.engine.LogRepository
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Runs official SagerNet sing-box (packaged as jniLibs/<abi>/libsingbox.so) with strict mobile memory caps
 * (GOMEMLIMIT=32MiB, GOGC=50) and transparent AmneziaWG 1.0 UDP obfuscation relay support.
 */
class SingBoxProcessManager(private val context: Context) {
    private val running = AtomicBoolean(false)

    @Volatile
    private var process: Process? = null
    @Volatile
    private var lastListenPort: Int = -1
    private var awgProxy: AmneziaWgUdpObfuscatorProxy? = null
    private var monitorThread: Thread? = null
    private var tempConfigFile: File? = null

    fun resolveBinaryFile(): File {
        val nativeDir = context.applicationInfo.nativeLibraryDir
        return File(nativeDir, "libsingbox.so")
    }

    fun start(
        profile: AndroidVpnProfile,
        listenPort: Int,
        configFileName: String = "ryanvpn-singbox.json",
        logOutput: Boolean = true,
        onUnexpectedExit: (() -> Unit)? = null
    ): Result<Unit> {
        stop()

        val binary = resolveBinaryFile()
        if (!binary.exists()) {
            val msg = "sing-box native binary (libsingbox.so) not found for this device ABI (${binary.absolutePath})."
            if (logOutput) LogRepository.error(msg)
            return Result.failure(IllegalStateException(msg))
        }
        if (!binary.canExecute()) {
            runCatching { binary.setExecutable(true, false) }
        }

        val parsed = VpnConfigParser.parseAny(profile.rawConfig, profile.displayName)
            .getOrElse { return Result.failure(it) }

        var awgLocalPort: Int? = null
        val wg = parsed.wireGuard
        if (wg != null && wg.amneziaWg.isEnabled) {
            try {
                val proxy = AmneziaWgUdpObfuscatorProxy(wg.endpointHost, wg.endpointPort, wg.amneziaWg)
                awgProxy = proxy
                awgLocalPort = proxy.localPort
            } catch (e: Exception) {
                stop()
                return Result.failure(IllegalStateException("AmneziaWG obfuscator failed: ${e.message}"))
            }
        }

        val cfgJson = VpnConfigParser.buildSingBoxSocksConfigJson(parsed, listenPort, awgLocalPort)
        val cfgFile = File(context.cacheDir, configFileName)
        cfgFile.writeText(cfgJson, Charsets.UTF_8)
        tempConfigFile = cfgFile

        if (logOutput) {
            LogRepository.info("Starting sing-box [${profile.protocol.shortTag}] '${profile.displayName}' on 127.0.0.1:$listenPort...")
        }

        return try {
            val pb = ProcessBuilder(binary.absolutePath, "run", "-c", cfgFile.absolutePath)
                .directory(context.cacheDir)
                .redirectErrorStream(true)
            // Strict mobile RAM budget prevents Android LMKD from killing background apps (YouTube, etc.)
            pb.environment()["GOMEMLIMIT"] = "32MiB"
            pb.environment()["GOGC"] = "50"

            val proc = pb.start()
            process = proc
            lastListenPort = listenPort
            running.set(true)

            monitorThread = Thread({
                try {
                    BufferedReader(InputStreamReader(proc.inputStream)).use { reader ->
                        var line: String?
                        while (reader.readLine().also { line = it } != null) {
                            val text = line?.trim().orEmpty()
                            if (logOutput && text.isNotEmpty() &&
                                (text.contains("ERROR", true) || text.contains("FATAL", true) || text.contains("started", true))
                            ) {
                                LogRepository.info("[sing-box] $text")
                            }
                        }
                    }
                    runCatching { proc.waitFor() }
                } catch (_: Exception) {
                } finally {
                    if (running.get() && process === proc) {
                        onUnexpectedExit?.invoke()
                    }
                }
            }, "ryanvpn-singbox-log").apply {
                isDaemon = true
                start()
            }

            if (!waitUntilPortListening(listenPort, timeoutMs = 4500L)) {
                val exited = !isAlive(proc)
                val codeMsg = if (exited) " (exit ${runCatching { proc.exitValue() }.getOrDefault(-1)})" else ""
                stop()
                val err = "sing-box failed to open SOCKS5 127.0.0.1:$listenPort$codeMsg"
                if (logOutput) LogRepository.error(err)
                return Result.failure(IllegalStateException(err))
            }

            if (logOutput) LogRepository.info("sing-box ready on 127.0.0.1:$listenPort.")
            Result.success(Unit)
        } catch (e: Exception) {
            stop()
            if (logOutput) LogRepository.error("Failed to launch sing-box: ${e.message}")
            Result.failure(e)
        }
    }

    fun isRunning(): Boolean {
        val p = process ?: return false
        return running.get() && isAlive(p)
    }

    fun isHealthy(port: Int = lastListenPort): Boolean {
        if (!isRunning()) return false
        if (port <= 0) return true
        return isPortListening(port, 250)
    }

    fun stop() {
        running.set(false)
        val p = process
        val port = lastListenPort
        process = null
        if (p != null) {
            runCatching { p.destroy() }
            runCatching {
                if (!p.waitFor(900, TimeUnit.MILLISECONDS)) {
                    p.destroyForcibly()
                    p.waitFor(500, TimeUnit.MILLISECONDS)
                }
            }
        }
        runCatching { awgProxy?.stop() }
        awgProxy = null
        runCatching { tempConfigFile?.delete() }
        tempConfigFile = null
        if (port > 0) {
            waitUntilPortReleased(port, timeoutMs = 1200L)
        }
        monitorThread = null
    }

    private fun isPortListening(port: Int, timeoutMs: Int): Boolean {
        return try {
            Socket().use { s ->
                s.connect(InetSocketAddress("127.0.0.1", port), timeoutMs)
                true
            }
        } catch (_: Exception) {
            false
        }
    }

    private fun waitUntilPortReleased(port: Int, timeoutMs: Long) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (!isPortListening(port, 120)) return
            runCatching { Thread.sleep(50) }
        }
    }

    private fun isAlive(p: Process): Boolean {
        return try {
            p.exitValue()
            false
        } catch (_: IllegalThreadStateException) {
            true
        }
    }

    private fun waitUntilPortListening(port: Int, timeoutMs: Long): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            val p = process ?: return false
            if (!isAlive(p)) return false
            try {
                Socket().use { s ->
                    s.connect(InetSocketAddress("127.0.0.1", port), 180)
                    return true
                }
            } catch (_: Exception) {
                try {
                    Thread.sleep(60)
                } catch (_: InterruptedException) {
                    return false
                }
            }
        }
        return false
    }
}
