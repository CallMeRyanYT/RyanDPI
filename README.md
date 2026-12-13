# RyanPrivacy v4.0.0 — Global Zero-Lag DPI Bypass (RyanDPI) & Multi-Profile WireGuard VPN (RyanVPN)

**English** | [Full RyanPrivacy Guide](RYANPRIVACY_GUIDE.md) | [Türkçe](README.tr.md) | [Português (Brasil)](README.pt-BR.md) | [Русский](README.ru.md) | [فارسی](README.fa.md) | [Bahasa Indonesia](README.id.md) | [简体中文](README.zh.md) | [العربية](README.ar.md)

**RyanPrivacy** (formerly **RyanDPI — Unbound**) is a unified, one-click **Windows, Android & iOS** zero-lag privacy suite combining:
- **`RyanDPI`** — Full-speed local DPI bypass & split-tunnel unblocker for **Discord, Discord Phoenix (Native Rust), Discord Go Live Screen Share, Roblox, Roblox Studio, YouTube (Web + HD Video), Instagram, Wattpad, and blocked sites worldwide** with **0ms gaming ping impact**.
- **`RyanVPN`** — A public, bring-your-own-`.conf` **multi-profile WireGuard VPN (`sing-box`)** with **automatic country/flag detection**, **Backup Sub-Config Failover & Auto-Failback** (Single-Session Standby for 1-device free accounts + Seamless `urltest`), **VM LAN Proxy Share**, **Fail-Closed Smart Firefox Bridge (`127.0.0.1:25344`)**, live throughput graphs, server load/ping health checks, and IP/DNS/IPv6 leak diagnostics.

> **Zero Hardcoded Secrets:** RyanPrivacy ships with ZERO bundled accounts, private keys, or personal `.conf` files. Import any WireGuard `.conf` (Proton VPN Free/Paid, Mullvad, or self-hosted VPS) at runtime — configs live locally in `%APPDATA%\RyanPrivacy\profiles\`.

See **[RYANPRIVACY_GUIDE.md](RYANPRIVACY_GUIDE.md)** for step-by-step guides covering Multi-Profile `.conf` setup, Sub-Config Backup Failover, Host `RyanDPI` + VM `RyanVPN` Harmony, Smart Firefox Bridge (`127.0.0.1:25344`), Discord Black Screen Share & **Discord Phoenix (Rust)** compatibility, and Android `:vpn` RAM isolation.

---

## What's New in `v4.0.0` (RyanPrivacy Upgrade)

- **Multi-Profile `RyanVPN` Tab (`sing-box` Unified Engine):** Import/drag-drop/paste/folder WireGuard `.conf` files (full dual-stack IPv4+IPv6 & `PersistentKeepalive`), country-grouped server picker, **Single-Session Standby** (1-device Proton Free safe, 12m failback cooldown + hysteresis) & **Seamless `urltest`** backup failover, Mode A Full Tunnel (+ Kill Switch + IPv6 Leak Protection), Mode B Per-App Split Tunnel (+ 1-click **Discord & Phoenix Only** preset), Mode C **VM LAN Proxy Share** + **Fail-Closed Smart Firefox Bridge (`127.0.0.1:25344`)**, live throughput graph, and IP/IPv6 leak checker.
- **Host RyanDPI + VM RyanVPN Harmony:** Default-ON **VM / VPN Harmony Mode** dynamically excludes WireGuard UDP (`51820` + user profile ports), VM hypervisors, and `sing-box` from DPI interference, with smart mutual exclusion between RyanDPI and TUN RyanVPN while allowing the zero-TUN Smart Firefox Bridge to coexist cleanly alongside Host RyanDPI.
- **Discord Black Screen Share Fix & Full Discord Phoenix (Native Rust) Support:** Default-ON **Discord Screen Share & Phoenix Safe Mode** protects WebRTC video UDP (`50000–65535`), scopes browser QUIC UDP/443 rules strictly to browser executables, clamps safe MTU (`1380` Windows / `1400` Android), recognizes `discord-phoenix.exe` / `DiscordPhoenix.exe` / `com.discord.phoenix`, and adds a built-in **Test Discord & Phoenix** diagnostic with a 1200-byte DF UDP MTU probe.
- **Infinite Auto-Updater Loop Permanently Fixed (Windows & Android):** Unified `VERSION` single source of truth (`4.0.0` / `versionCode 40000`), strict SemVer 2.0.0 comparison, APK asset filename + `PackageManager` archive version validation before install, stale cache cleanup, and dismissed-version persistence.
- **Android Background App Killing / RAM Pressure Fixed:** Isolated `RyanDpiVpnService` in `android:process=":vpn"` with foreground-only IPC (`VpnProcessIpc`), `onTrimMemory()` handlers, Go `GOMEMLIMIT=32MiB`/`GOGC=25` caps, lean `1400` MTU native buffers, live `:vpn` RAM (PSS/RSS MB) diagnostics, and 1-tap YouTube/heavy media exclusion. Existing `com.ryandpi.android` installs upgrade smoothly in-place!

---

## Download & Quick Start (`v4.0.0 — RyanPrivacy`)

[![Download Windows Setup](https://img.shields.io/badge/Download-Windows%20Setup%20(.exe)-FF1E3C?style=for-the-badge&logo=windows)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.0.0/RyanPrivacy-Setup-Windows-4.0.0.exe)
[![Download Portable ZIP](https://img.shields.io/badge/Download-Windows%20Portable%20(.zip)-111116?style=for-the-badge&logo=windows)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.0.0/RyanPrivacy-Portable-Windows-4.0.0.zip)
[![Download Android APK](https://img.shields.io/badge/Download-Android%20APK%20(v4.0.0)-00C853?style=for-the-badge&logo=android&logoColor=white)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v4.0.0/RyanPrivacy-Android-4.0.0.apk)

[![Download iOS Full VPN IPA](https://img.shields.io/badge/Download-iOS%20Full%20VPN%20(.ipa)-007AFF?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-3.2.0.ipa)
[![Download iOS Free Apple ID IPA](https://img.shields.io/badge/Download-iOS%20Free%20Apple%20ID%20(.ipa)-5856D6?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-FreeAppleID-3.2.0.ipa)
[![Download iOS Encrypted DNS Profile](https://img.shields.io/badge/Download-iOS%20Encrypted%20DNS%20(.mobileconfig)-00B8D4?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-EncryptedDNS.mobileconfig)

---

## Country & Global Bypass Modes

On first startup (or anytime via the top-bar **Region Pill**), choose the mode that matches your country:

| Mode | Designed For | How It Works (Zero Gaming Lag) |
| :--- | :--- | :--- |
| **Universal Global** *(Recommended)* | Turkey, Russia, Iran, Indonesia, Egypt/MENA & any DPI-censored ISP worldwide | Dedicated `googlevideo.com` YouTube video fast-track + zero-retransmit Stage 1 (`--tlsrec 1+s`) auto-escalating across strict ISPs with 24h per-IP caching + Encrypted DNS + IPv4/IPv6 routing. **Not a remote VPN — full native speed!** |
| **Turkey — BTK Zero-Lag** | Discord, Roblox, Roblox Studio, Wattpad & all BTK-blocked sites | Zero-retransmit TLS splitting + Encrypted DNS (defeats Türk Telekom / Superonline / Vodafone / Turkcell UDP/53 blocks). Gaming UDP stays 100% direct at 0ms added ping. |
| **Russia — TSPU Full Unblock** | YouTube (**Web + HD Videos `googlevideo.com`**), Discord (+ Voice), Instagram & Roblox | Dedicated `--hosts :googlevideo.com` double TLS-record split (`1+s` + `-5+se` right through `google\|video.com`) + **2-rule ProxiFyre** (Discord TCP+UDP, all other apps TCP-only to prevent UDP FD exhaustion on app reopen) + **IPv4-locked Encrypted DNS** + zero-TTL-drop Stage 1 auto-escalating on blocked IPs! |
| **Brazil — Discord Screen Share & Video** | Restoring Discord **Go Live / Screen Sharing & Camera** restricted under Brazil's ANPD Geo-IP order | **Discord-Only US WARP MASQUE over Psiphon (0ms lag in games!):** Routes **ONLY Discord (`TCP + UDP + IPv4 + IPv6`)** (Discord, PTB, Canary, Vesktop, Equibop, Legcord, `Discord\Update.exe`) through a built-in zero-login **US WARP MASQUE tunnel bridged over Psiphon US (`US → CA/GB/NL/DE`)** so Discord's API, QUIC `UDP/443`, Voice & 1080p60 Video all exit cleanly in the **United States** while **100% of games stay direct** — OR use your own Custom SOCKS5 Proxy. |

> **Important Note for Brazil Users:** Discord disables Video & Screen Share in Brazil based on your **public Geo-IP** (ANPD `2026-08-video-guard`), not ISP DPI. On Windows, **v3.2.2** chains **Cloudflare WARP MASQUE (`usque --http2`) inside Psiphon US** via a pure headless Windows Service host, tunneling **100% of Discord's TCP + UDP + IPv4 + IPv6** (closing HTTP/3 QUIC `UDP/443`, IPv6, and WebRTC `BR` leaks) out of a guaranteed **United States** IP while leaving **all games (`Valorant`, `CS2`, `Roblox`, etc.) and browsers 100% direct with 0ms added lag**. If Discord was already open in your tray, click **Yes** when RyanDPI offers to restart Discord cleanly so the cached `BR` flag clears immediately.

---

## Key Features

- **Windows, Android & iOS Support:** Native desktop app for Windows 10/11 (x64), zero-root **Android APK** (Android 10–16, Universal 4-ABI), AND native **iOS / iPhone** builds (Full System-Wide VPN `.ipa`, Free Apple ID `.ipa`, and Zero-Sideload `.mobileconfig`).
- **8 Built-In Languages (1-Click Picker):** Instant in-app switching across **English (`EN`)**, **Türkçe (`TR`)**, **Português Brasil (`PT`)**, **Русский (`RU`)**, **فارسی (`FA`)**, **Bahasa Indonesia (`ID`)**, **简体中文 (`ZH`)**, and **العربية (`AR`)** on Windows, Android, and iOS.
- **Zero Speed Loss & 0ms Gaming Ping:** Local DPI mode never routes traffic through remote VPN servers. Brazil mode strictly isolates Discord so games stay 100% direct.
- **Built-In Encrypted DNS + IPv4/IPv6 Protection:** Automatically defeats ISP DNS poisoning and plain UDP/53 blocks using **DNSCrypt-Proxy** on Windows and fast **Encrypted DoH Gateways** on Android & iOS, with full IPv4+IPv6 traffic interception so YouTube video servers never leak past the DPI engine.
- **Region-Aware Live Self-Test:** Tests Discord API, Discord Media, Roblox App, Roblox Studio, YouTube Web, **YouTube Video (GGC `googlevideo.com`)**, Instagram, Wattpad, Encrypted DNS, Direct Game Baseline Ping, and (in Brazil mode) live Discord Tunnel Exit IP & Country.
- **Automatic Wi-Fi / Network Recovery & SHA-256 Auto-Updater:** Automatically heals when switching Wi-Fi/Ethernet on Windows and verifies SHA-256 hashes before upgrading on both Windows and Android.

---

## Quick Start

### Windows (10 & 11 x64)
1. Download and run **[RyanDPI-Setup-Windows-3.2.2.exe](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-Setup-Windows-3.2.2.exe)** (or extract [RyanDPI-Portable-Windows-3.2.2.zip](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-Portable-Windows-3.2.2.zip) and run `RyanDPI.exe`).
2. Pick your country mode (**Universal Global**, **Turkey**, **Russia**, or **Brazil**) on first launch — or change it anytime from the top bar.
3. Click the **Language button (`EN`)** in the top bar to switch to any of the 8 supported languages in 1 click.
4. Click **"Install & Enable RyanDPI"** and then **"Run Test"** to verify unlocked services and live ping.

### Android (Android 10–16, No Root Required)
1. Download **[RyanDPI-Android-3.2.1.apk](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-Android-3.2.1.apk)** on your phone and tap to install *(allow "Install unknown apps" if prompted)*.
2. Pick your region (**Universal Global**, **Turkey**, **Russia**, or **Brazil**), tap **"Connect & Unlock"**, and approve Android's local VPN prompt.
3. Tap **"Run Test"** to verify unlocked services, exit country, and ping. Add the **RyanDPI Quick Settings Tile** for 1-tap toggling anywhere.

### iOS / iPhone & iPad (iOS 15+, 3 Options)
Pick the option that fits your iPhone:

1. **Option 1 — Full System-Wide VPN (`RyanDPI-iOS-3.2.0.ipa`)** *(Best — unlocks Discord, YouTube, Roblox & ALL apps on Wi-Fi + 5G)*
   - Download **[RyanDPI-iOS-3.2.0.ipa](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-3.2.0.ipa)** and install via **TrollStore**, **ESign / Feather / KravaSign / MapleSign**, or **Xcode / Sideloadly** with an Apple Developer certificate (which supports Apple's `NetworkExtension` entitlement).
   - Open **RyanDPI**, select your region, tap the power orb, and approve the local VPN prompt.
2. **Option 2 — Free Apple ID Sideload (`RyanDPI-iOS-FreeAppleID-3.2.0.ipa`)** *(Works with ANY Free Apple ID via AltStore / SideStore / Sideloadly!)*
   - Apple blocks `NetworkExtension` on free 7-day signing certificates, so this edition runs the exact same native `ciadpi` + Encrypted DoH engine as a local HTTP/HTTPS & SOCKS5 proxy inside the app.
   - Install **[RyanDPI-iOS-FreeAppleID-3.2.0.ipa](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-FreeAppleID-3.2.0.ipa)** with AltStore, SideStore, or Sideloadly.
   - Open **RyanDPI**, tap **Connect**, then set **Settings → Wi-Fi → (i) → Configure Proxy → Manual → Server: `127.0.0.1`, Port: `8080`**.
3. **Option 3 — 10-Second Zero-Sideload Encrypted DNS (`RyanDPI-iOS-EncryptedDNS.mobileconfig`)** *(No PC, no sideloading, works on every iPhone!)*
   - Open **[RyanDPI-iOS-EncryptedDNS.mobileconfig](https://github.com/CallMeRyanYT/RyanDPI/releases/download/v3.2.2/RyanDPI-iOS-EncryptedDNS.mobileconfig)** directly in Safari on your iPhone, tap **Allow**, then go to **Settings → General → VPN & Device Management → RyanDPI Encrypted DNS → Install**.

---

## Building from Source

### Windows (Requires .NET 8 SDK + optional Inno Setup 6)
```bat
git clone https://github.com/CallMeRyanYT/RyanDPI.git
cd RyanDPI
src\build.bat
```

### Android (Requires JDK 17–21 + Android SDK API 36)
```bat
cd android
gradlew.bat assembleRelease
```

### iOS (Requires macOS + Xcode 16 + XcodeGen)
```bash
brew install xcodegen
./ios/scripts/build_native_libs.sh
cd ios && xcodegen generate --spec project.yml
```

---

## Complete Removal

Click **Uninstall** inside RyanDPI (or uninstall normally via Windows *Settings > Apps* / Android Settings / iOS Home Screen) to cleanly remove all services, firewall rules, and restore automatic DHCP DNS.

---

## Open-Source Components

- **[ByeDPI (`ciadpi`)](https://github.com/hufrea/byedpi)** by hufrea
- **[usque](https://github.com/Diniboy1123/usque)** by Diniboy1123 (Cloudflare WARP HTTP/3 MASQUE engine)
- **[hev-socks5-tunnel](https://github.com/heiher/hev-socks5-tunnel)** by heiher (Android & iOS native TUN engine)
- **[ProxiFyre](https://github.com/wiresock/proxifyre)** & **Windows Packet Filter (`NDISRD`)** by NT Kernel / Vadim Smirnov
- **[dnscrypt-proxy](https://github.com/DNSCrypt/dnscrypt-proxy)** by Frank Denis

---

## License

MIT License — see [LICENSE](LICENSE).
