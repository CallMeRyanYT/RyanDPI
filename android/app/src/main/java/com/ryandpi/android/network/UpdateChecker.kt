package com.ryandpi.android.network

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import androidx.core.content.FileProvider
import com.ryandpi.android.BuildConfig
import com.ryandpi.android.engine.LogRepository
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.net.URI
import java.security.MessageDigest
import java.util.Locale
import java.util.concurrent.TimeUnit

data class ParsedSemVer(
    val major: Int,
    val minor: Int,
    val patch: Int,
    val preRelease: String? = null,
    val hotfixLetter: Char? = null
) : Comparable<ParsedSemVer> {
    val hotfixRank: Int
        get() {
            val c = hotfixLetter?.lowercaseChar() ?: return 0
            return if (c in 'a'..'z') (c - 'a') + 1 else 0
        }

    override fun compareTo(other: ParsedSemVer): Int {
        if (major != other.major) return major.compareTo(other.major)
        if (minor != other.minor) return minor.compareTo(other.minor)
        if (patch != other.patch) return patch.compareTo(other.patch)
        if (hotfixRank != other.hotfixRank) return hotfixRank.compareTo(other.hotfixRank)

        val thisPre = !preRelease.isNullOrEmpty()
        val otherPre = !other.preRelease.isNullOrEmpty()
        if (!thisPre && !otherPre) return 0
        if (!thisPre && otherPre) return 1
        if (thisPre && !otherPre) return -1

        val aParts = preRelease!!.split('.')
        val bParts = other.preRelease!!.split('.')
        val n = minOf(aParts.size, bParts.size)
        for (i in 0 until n) {
            val aNum = aParts[i].toIntOrNull()
            val bNum = bParts[i].toIntOrNull()
            when {
                aNum != null && bNum != null -> if (aNum != bNum) return aNum.compareTo(bNum)
                aNum != null -> return -1
                bNum != null -> return 1
                else -> {
                    val c = aParts[i].compareTo(bParts[i])
                    if (c != 0) return c
                }
            }
        }
        return aParts.size.compareTo(bParts.size)
    }

    override fun toString(): String {
        val letter = hotfixLetter?.lowercaseChar()?.toString().orEmpty()
        val base = "$major.$minor.$patch$letter"
        return if (preRelease.isNullOrEmpty()) base else "$base-$preRelease"
    }
}

data class AndroidUpdateInfo(
    val success: Boolean,
    val updateAvailable: Boolean,
    val currentVersion: String,
    val latestVersion: String = "",
    val releaseName: String = "",
    val releaseUrl: String = UpdateChecker.RELEASES_PAGE_URL,
    val assetName: String = "",
    val downloadUrl: String = "",
    val expectedSize: Long = 0L,
    val expectedSha256: String? = null,
    val errorMessage: String? = null
)

object UpdateChecker {
    const val GITHUB_OWNER = "CallMeRyanYT"
    const val GITHUB_REPO = "RyanPrivacy"
    const val LATEST_RELEASE_API_URL = "https://api.github.com/repos/$GITHUB_OWNER/$GITHUB_REPO/releases/latest"
    const val RELEASES_PAGE_URL = "https://github.com/$GITHUB_OWNER/$GITHUB_REPO/releases"

    private const val PREFS_UPDATE = "ryanprivacy_updater"
    private const val KEY_DISMISSED_VERSION = "dismissed_update_version"

    // Match SemVer x.y.z + optional letter hotfix (e.g. 4.4.5a) + optional pre-release without swallowing -android/-arm64!
    private val ASSET_VERSION_REGEX = Regex(
        """(?:^|[-_vV])(\d+\.\d+\.\d+[a-zA-Z]?(?:-(?:alpha|beta|rc|pre|dev|preview)[0-9A-Za-z.-]*)?)(?=\.apk$|[-_.])""",
        RegexOption.IGNORE_CASE
    )

    private val TRUSTED_HOSTS = setOf(
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    )

    private val httpClient: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(25, TimeUnit.SECONDS)
            .followRedirects(true)
            .build()
    }

    fun getDismissedVersion(context: Context): String {
        return context.getSharedPreferences(PREFS_UPDATE, Context.MODE_PRIVATE)
            .getString(KEY_DISMISSED_VERSION, "")
            .orEmpty()
    }

    fun setDismissedVersion(context: Context, version: String) {
        context.getSharedPreferences(PREFS_UPDATE, Context.MODE_PRIVATE)
            .edit()
            .putString(KEY_DISMISSED_VERSION, version.trim())
            .apply()
    }

    fun getInstalledVersionName(context: Context): String {
        return runCatching {
            val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.packageManager.getPackageInfo(context.packageName, PackageManager.PackageInfoFlags.of(0))
            } else {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, 0)
            }
            info.versionName?.takeIf { it.isNotBlank() } ?: BuildConfig.VERSION_NAME
        }.getOrDefault(BuildConfig.VERSION_NAME)
    }

    fun getInstalledVersionCode(context: Context): Long {
        return runCatching {
            val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.packageManager.getPackageInfo(context.packageName, PackageManager.PackageInfoFlags.of(0))
            } else {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, 0)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) info.longVersionCode else {
                @Suppress("DEPRECATION")
                info.versionCode.toLong()
            }
        }.getOrDefault(BuildConfig.VERSION_CODE.toLong())
    }

    suspend fun checkForUpdate(
        currentVersion: String = BuildConfig.VERSION_NAME,
        dismissedVersion: String? = null
    ): AndroidUpdateInfo = withContext(Dispatchers.IO) {
        try {
            val req = Request.Builder()
                .url(LATEST_RELEASE_API_URL)
                .header("Accept", "application/vnd.github+json")
                .header("X-GitHub-Api-Version", "2022-11-28")
                .header("User-Agent", "RyanPrivacy-Android/$currentVersion")
                .build()

            httpClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) {
                    return@withContext AndroidUpdateInfo(
                        success = false,
                        updateAvailable = false,
                        currentVersion = currentVersion,
                        errorMessage = "GitHub API returned HTTP ${resp.code}"
                    )
                }
                val body = resp.body?.string().orEmpty()
                parseReleaseJson(body, currentVersion, dismissedVersion)
            }
        } catch (e: Exception) {
            AndroidUpdateInfo(
                success = false,
                updateAvailable = false,
                currentVersion = currentVersion,
                errorMessage = e.message ?: "Update check failed"
            )
        }
    }

    fun parseReleaseJson(
        json: String,
        currentVersion: String,
        dismissedVersion: String? = null
    ): AndroidUpdateInfo {
        return try {
            val root = JSONObject(json)
            val tagName = root.optString("tag_name", "").trim()
            if (tagName.isEmpty()) {
                return AndroidUpdateInfo(false, false, currentVersion, errorMessage = "Invalid GitHub release payload.")
            }
            if (root.optBoolean("draft", false) || root.optBoolean("prerelease", false)) {
                return AndroidUpdateInfo(true, false, currentVersion)
            }

            val tagSemVer = parseSemVer(tagName)
                ?: return AndroidUpdateInfo(false, false, currentVersion, errorMessage = "Invalid version tag: $tagName")
            val currentSemVer = parseSemVer(currentVersion) ?: ParsedSemVer(0, 0, 0)

            val releaseName = root.optString("name", "").ifBlank { "RyanPrivacy v$tagSemVer" }
            val releaseUrl = root.optString("html_url", RELEASES_PAGE_URL).ifBlank { RELEASES_PAGE_URL }

            // Strict SemVer > check (NEVER !=)
            if (tagSemVer <= currentSemVer) {
                return AndroidUpdateInfo(
                    success = true,
                    updateAvailable = false,
                    currentVersion = currentSemVer.toString(),
                    latestVersion = tagSemVer.toString(),
                    releaseName = releaseName,
                    releaseUrl = releaseUrl
                )
            }

            val assets = root.optJSONArray("assets")
            var chosenName = ""
            var chosenUrl = ""
            var chosenSize = 0L
            var chosenSha256: String? = null

            if (assets != null) {
                var fallbackApkIdx = -1
                var legacyApkIdx = -1
                var preferredApkIdx = -1
                for (i in 0 until assets.length()) {
                    val item = assets.optJSONObject(i) ?: continue
                    val name = item.optString("name", "")
                    val url = item.optString("browser_download_url", "")
                    if (!name.lowercase(Locale.ROOT).endsWith(".apk")) continue
                    if (!isTrustedGitHubUrl(url)) continue
                    if (fallbackApkIdx == -1) fallbackApkIdx = i
                    if (name.contains("RyanPrivacy", ignoreCase = true) && name.contains("Android", ignoreCase = true)) {
                        preferredApkIdx = i
                        break
                    }
                    if (legacyApkIdx == -1 && (name.contains("Android", ignoreCase = true) || name.contains("RyanDPI", ignoreCase = true))) {
                        legacyApkIdx = i
                    }
                }
                val idx = when {
                    preferredApkIdx >= 0 -> preferredApkIdx
                    legacyApkIdx >= 0 -> legacyApkIdx
                    else -> fallbackApkIdx
                }
                if (idx >= 0) {
                    val asset = assets.getJSONObject(idx)
                    chosenName = asset.optString("name", "RyanPrivacy-Android-$tagSemVer.apk")
                    chosenUrl = asset.optString("browser_download_url", "")
                    chosenSize = asset.optLong("size", 0L)
                    chosenSha256 = parseSha256Digest(asset.optString("digest", ""))
                }
            }

            if (chosenUrl.isBlank()) {
                // Graceful handling if a desktop-only release lacks an APK: never trigger false update prompts or errors
                return AndroidUpdateInfo(
                    success = true,
                    updateAvailable = false,
                    currentVersion = currentSemVer.toString(),
                    latestVersion = currentSemVer.toString(),
                    releaseName = releaseName,
                    releaseUrl = releaseUrl
                )
            }

            // INFINITE-LOOP KILLER: If the release tag was bumped for desktop-only (e.g. v3.2.2)
            // while shipping an older Android APK (e.g. RyanDPI-Android-3.2.1.apk), compare the
            // APK asset's own version so Android NEVER loops installing the same APK forever!
            val assetSemVer = extractVersionFromAssetName(chosenName)
            val effectiveSemVer = if (assetSemVer != null && assetSemVer < tagSemVer) assetSemVer else tagSemVer
            if (effectiveSemVer <= currentSemVer) {
                return AndroidUpdateInfo(
                    success = true,
                    updateAvailable = false,
                    currentVersion = currentSemVer.toString(),
                    latestVersion = effectiveSemVer.toString(),
                    releaseName = releaseName,
                    releaseUrl = releaseUrl,
                    assetName = chosenName
                )
            }

            // Respect user-dismissed version during automatic startup checks
            if (!dismissedVersion.isNullOrBlank()) {
                val dismissedSv = parseSemVer(dismissedVersion)
                if (dismissedSv != null && effectiveSemVer <= dismissedSv) {
                    return AndroidUpdateInfo(
                        success = true,
                        updateAvailable = false,
                        currentVersion = currentSemVer.toString(),
                        latestVersion = effectiveSemVer.toString(),
                        releaseName = releaseName,
                        releaseUrl = releaseUrl,
                        assetName = chosenName
                    )
                }
            }

            AndroidUpdateInfo(
                success = true,
                updateAvailable = true,
                currentVersion = currentSemVer.toString(),
                latestVersion = effectiveSemVer.toString(),
                releaseName = releaseName,
                releaseUrl = releaseUrl,
                assetName = chosenName,
                downloadUrl = chosenUrl,
                expectedSize = chosenSize,
                expectedSha256 = chosenSha256
            )
        } catch (e: Exception) {
            AndroidUpdateInfo(false, false, currentVersion, errorMessage = e.message ?: "Parse error")
        }
    }

    suspend fun downloadAndVerifyApk(
        context: Context,
        update: AndroidUpdateInfo,
        onProgress: (Int) -> Unit
    ): Result<File> = withContext(Dispatchers.IO) {
        if (!update.updateAvailable || !isTrustedGitHubUrl(update.downloadUrl)) {
            return@withContext Result.failure(IllegalArgumentException("Untrusted or invalid update URL"))
        }

        val updatesDir = File(context.cacheDir, "updates").apply { mkdirs() }
        // ALWAYS purge stale cached APKs and .part files before downloading
        updatesDir.listFiles()?.forEach { runCatching { it.delete() } }

        val safeName = File(update.assetName.ifBlank { "RyanPrivacy-Android-${update.latestVersion}.apk" }).name
        val partFile = File(updatesDir, "$safeName.part")
        val finalFile = File(updatesDir, safeName)

        try {
            val req = Request.Builder()
                .url(update.downloadUrl)
                .header("User-Agent", "RyanPrivacy-Android/${BuildConfig.VERSION_NAME}")
                .build()

            httpClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) {
                    return@withContext Result.failure(IllegalStateException("Download failed: HTTP ${resp.code}"))
                }
                val finalUrl = resp.request.url.toString()
                if (!isTrustedGitHubUrl(finalUrl)) {
                    return@withContext Result.failure(SecurityException("Redirected to untrusted host"))
                }

                val body = resp.body ?: return@withContext Result.failure(IllegalStateException("Empty download body"))
                val totalBytes = body.contentLength().takeIf { it > 0 } ?: update.expectedSize
                val digest = MessageDigest.getInstance("SHA-256")
                var received = 0L
                var lastPct = -1

                body.byteStream().use { input ->
                    FileOutputStream(partFile).use { output ->
                        val buf = ByteArray(32 * 1024)
                        while (true) {
                            val n = input.read(buf)
                            if (n <= 0) break
                            output.write(buf, 0, n)
                            digest.update(buf, 0, n)
                            received += n
                            if (totalBytes > 0) {
                                val pct = ((received * 100L) / totalBytes).toInt().coerceIn(0, 100)
                                if (pct != lastPct) {
                                    lastPct = pct
                                    onProgress(pct)
                                }
                            }
                        }
                    }
                }

                if (partFile.length() < 500_000L) {
                    partFile.delete()
                    return@withContext Result.failure(IllegalStateException("Downloaded APK is unexpectedly small"))
                }
                if (update.expectedSize > 0 && partFile.length() != update.expectedSize) {
                    partFile.delete()
                    return@withContext Result.failure(IllegalStateException("Downloaded APK size mismatch"))
                }

                val magic = ByteArray(2)
                partFile.inputStream().use { it.read(magic) }
                if (magic[0] != 0x50.toByte() || magic[1] != 0x4B.toByte()) {
                    partFile.delete()
                    return@withContext Result.failure(IllegalStateException("Downloaded file is not a valid APK"))
                }

                val expectedHash = update.expectedSha256
                if (!expectedHash.isNullOrBlank()) {
                    val actualHash = digest.digest().joinToString("") { "%02x".format(it) }
                    if (!actualHash.equals(expectedHash, ignoreCase = true)) {
                        partFile.delete()
                        return@withContext Result.failure(SecurityException("SHA-256 checksum verification failed"))
                    }
                    LogRepository.info("Android update SHA-256 verified: $actualHash")
                }

                if (finalFile.exists()) finalFile.delete()
                if (!partFile.renameTo(finalFile)) {
                    partFile.copyTo(finalFile, overwrite = true)
                    partFile.delete()
                }

                // Pre-install APK manifest check: refuse to re-install same or older APK!
                val archiveCheck = verifyDownloadedApkIsNewer(context, finalFile)
                if (archiveCheck.isFailure) {
                    runCatching { finalFile.delete() }
                    return@withContext Result.failure(archiveCheck.exceptionOrNull()!!)
                }

                onProgress(100)
                Result.success(finalFile)
            }
        } catch (e: Exception) {
            runCatching { partFile.delete() }
            Result.failure(e)
        }
    }

    private fun verifyDownloadedApkIsNewer(context: Context, apkFile: File): Result<Unit> {
        return runCatching {
            val pm = context.packageManager
            val info: PackageInfo = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                pm.getPackageArchiveInfo(apkFile.absolutePath, PackageManager.PackageInfoFlags.of(0))
            } else {
                @Suppress("DEPRECATION")
                pm.getPackageArchiveInfo(apkFile.absolutePath, 0)
            } ?: return Result.failure(IllegalStateException("Downloaded APK could not be parsed by PackageManager."))

            val apkVerName = info.versionName.orEmpty()
            val apkVerCode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) info.longVersionCode else {
                @Suppress("DEPRECATION")
                info.versionCode.toLong()
            }

            val installedVerName = getInstalledVersionName(context)
            val installedVerCode = getInstalledVersionCode(context)
            val isNewerBySemVer = isRemoteNewer(apkVerName, installedVerName)
            val isNewerByCode = apkVerCode > installedVerCode

            if (!isNewerBySemVer && !isNewerByCode) {
                return Result.failure(
                    IllegalStateException(
                        "Downloaded APK (v$apkVerName / code $apkVerCode) is not newer than installed v$installedVerName (code $installedVerCode)."
                    )
                )
            }
        }
    }

    fun buildInstallIntent(context: Context, apkFile: File): Intent {
        val uri: Uri = FileProvider.getUriForFile(
            context,
            "${context.packageName}.fileprovider",
            apkFile
        )
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }

    fun isTrustedGitHubUrl(url: String?): Boolean {
        if (url.isNullOrBlank()) return false
        return try {
            val uri = URI(url)
            if (!uri.scheme.equals("https", ignoreCase = true)) return false
            val host = (uri.host ?: return false).lowercase(Locale.ROOT)
            TRUSTED_HOSTS.any { trusted -> host == trusted || host.endsWith(".$trusted") }
        } catch (_: Exception) {
            false
        }
    }

    fun parseSha256Digest(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val cleaned = raw.trim().removePrefix("sha256:").removePrefix("SHA256:").trim()
        if (cleaned.length != 64) return null
        if (!cleaned.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }) return null
        return cleaned.lowercase(Locale.ROOT)
    }

    fun parseSemVer(raw: String?): ParsedSemVer? {
        if (raw.isNullOrBlank()) return null
        var s = raw.trim()
        if (s.startsWith("v", ignoreCase = true)) {
            s = s.substring(1).trim()
        }
        // Strip SemVer build metadata (+...)
        val plusIdx = s.indexOf('+')
        if (plusIdx >= 0) {
            s = s.substring(0, plusIdx)
        }

        var preRelease: String? = null
        val dashIdx = s.indexOf('-')
        if (dashIdx >= 0) {
            preRelease = s.substring(dashIdx + 1).trim()
            if (preRelease.isEmpty()) return null
            s = s.substring(0, dashIdx)
        }

        val parts = s.split('.')
        if (parts.isEmpty() || parts.size > 4) return null

        val major = parts[0].toIntOrNull() ?: return null
        val minor = if (parts.size >= 2) (parts[1].toIntOrNull() ?: return null) else 0
        var patch = 0
        var hotfixLetter: Char? = null

        if (parts.size >= 3) {
            var p3 = parts[2]
            if (p3.length >= 2 && p3.last().lowercaseChar() in 'a'..'z') {
                hotfixLetter = p3.last().lowercaseChar()
                p3 = p3.dropLast(1)
            }
            patch = p3.toIntOrNull() ?: return null
        }

        if (parts.size == 4) {
            val rev = parts[3].toIntOrNull() ?: return null
            if (rev < 0) return null
            if (hotfixLetter == null && rev in 1..26) {
                hotfixLetter = 'a' + (rev - 1)
            }
        }

        if (major < 0 || minor < 0 || patch < 0) return null
        return ParsedSemVer(major, minor, patch, preRelease, hotfixLetter)
    }

    fun extractVersionFromAssetName(assetName: String?): ParsedSemVer? {
        if (assetName.isNullOrBlank()) return null
        val match = ASSET_VERSION_REGEX.find(assetName.trim()) ?: return null
        return parseSemVer(match.groupValues[1])
    }

    fun cleanVersion(raw: String?): String? = parseSemVer(raw)?.toString()

    fun compareVersions(a: String, b: String): Int {
        val pa = parseSemVer(a) ?: ParsedSemVer(0, 0, 0)
        val pb = parseSemVer(b) ?: ParsedSemVer(0, 0, 0)
        return pa.compareTo(pb)
    }

    fun isRemoteNewer(remoteVersion: String?, installedVersion: String?): Boolean {
        val r = parseSemVer(remoteVersion) ?: return false
        val i = parseSemVer(installedVersion) ?: return false
        return r > i
    }
}
