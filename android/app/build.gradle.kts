import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

val signingPropsFile = rootProject.file("signing.properties")
val signingProps = Properties().apply {
    if (signingPropsFile.exists()) {
        signingPropsFile.inputStream().use { load(it) }
    }
}

fun signingValue(envKey: String, propKey: String): String? {
    return System.getenv(envKey)?.takeIf { it.isNotBlank() }
        ?: signingProps.getProperty(propKey)?.takeIf { it.isNotBlank() }
}

val releaseStoreFilePath = signingValue("RYANDPI_KEYSTORE_PATH", "storeFile")
val releaseStorePassword = signingValue("RYANDPI_KEYSTORE_PASSWORD", "storePassword")
val releaseKeyAlias = signingValue("RYANDPI_KEY_ALIAS", "keyAlias")
val releaseKeyPassword = signingValue("RYANDPI_KEY_PASSWORD", "keyPassword")
val hasReleaseSigning = !releaseStoreFilePath.isNullOrBlank() &&
    !releaseStorePassword.isNullOrBlank() &&
    !releaseKeyAlias.isNullOrBlank() &&
    !releaseKeyPassword.isNullOrBlank() &&
    file(releaseStoreFilePath).exists()

val versionFile = rootProject.file("../VERSION")
val appVersionName = if (versionFile.exists()) versionFile.readText().trim() else "4.0.0"
val verMatch = Regex("""^(\d+)\.(\d+)\.(\d+)([a-zA-Z])?""").find(appVersionName)
val verMajor = verMatch?.groupValues?.getOrNull(1)?.toIntOrNull() ?: 4
val verMinor = verMatch?.groupValues?.getOrNull(2)?.toIntOrNull() ?: 0
val verPatch = verMatch?.groupValues?.getOrNull(3)?.toIntOrNull() ?: 0
val verLetter = verMatch?.groupValues?.getOrNull(4)?.lowercase()?.firstOrNull()
val verLetterOffset = if (verLetter != null && verLetter in 'a'..'z') (verLetter - 'a') + 1 else 0
// Monotonic versionCode supporting both feature bumps (4.4.6 -> 4040600) and letter hotfixes (4.4.5a -> 4040501 > 40405)
val computedVersionCode = (verMajor * 1_000_000) + (verMinor * 10_000) + (verPatch * 100) + verLetterOffset

android {
    namespace = "com.ryandpi.android"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.ryandpi.android"
        minSdk = 29
        targetSdk = 35
        versionCode = computedVersionCode
        versionName = appVersionName

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        vectorDrawables {
            useSupportLibrary = true
        }
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                storeFile = file(releaseStoreFilePath!!)
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
                enableV1Signing = true
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
            // Always produce a signed, directly installable Release APK:
            // Uses dedicated release keystore from env vars / signing.properties when configured,
            // falling back cleanly to the deterministic local Android keystore so users can install
            // directly on-device without ADB (and never receive an unusable unsigned APK).
            signingConfig = if (hasReleaseSigning) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
            }
        }
        debug {
            isMinifyEnabled = false
            applicationIdSuffix = ".debug"
            versionNameSuffix = "-debug"
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    packaging {
        jniLibs {
            // Required so Android extracts libciadpi.so into nativeLibraryDir where SELinux permits exec()
            useLegacyPackaging = true
        }
        resources {
            excludes += "/META-INF/{AL2.0,LGPL2.1}"
        }
    }
}

dependencies {
    // Official prebuilt native TUN <-> SOCKS5 tunnel (all 4 ABIs, 16KB page aligned)
    implementation(files("libs/hev-socks5-tunnel.aar"))

    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")
    implementation("androidx.activity:activity-compose:1.10.0")

    val composeBom = platform("androidx.compose:compose-bom:2025.01.01")
    implementation(composeBom)
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.ui:ui-tooling-preview")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")

    // HTTP/2 connection pooling for Encrypted DoH DNS, Self-Test, and GitHub Auto-Updater
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.9.0")
}
