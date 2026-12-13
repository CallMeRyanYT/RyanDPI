# RyanPrivacy v4.0.0 — Complete User & Technical Guide

**RyanPrivacy** unifies **RyanDPI** (zero-lag local DPI bypass for Discord, Roblox, YouTube, Instagram, and blocked sites worldwide) with **RyanVPN** (a public, zero-hardcoded-secrets multi-profile WireGuard VPN + `sing-box` engine, Backup Sub-Config Failover, VM LAN Proxy Share, and Fail-Closed Smart Firefox Bridge).

> **Public-Ready Security Guarantee:** RyanPrivacy ships with **zero** bundled accounts, private keys, or personal `.conf` files. Every user brings their own WireGuard `.conf` files stored locally outside the application repository (`%APPDATA%\RyanPrivacy\profiles\`).

---

## 1. Multi-Profile WireGuard Setup (`RyanVPN` Tab — Bring Your Own `.conf`)

1. Open **RyanPrivacy** and click the **RyanVPN** tab.
2. Obtain any standard WireGuard `.conf` file (supports dual-stack IPv4 + IPv6 `AllowedIPs = 0.0.0.0/0, ::/0` and `PersistentKeepalive`):
   - **Free Proton VPN example:** Sign in at `account.protonvpn.com` → **Downloads** → **WireGuard configuration** → pick a free country (e.g., Netherlands, Poland, Japan, US, Romania) → select **Windows / Router** → **Create** → download `.conf`.
   - Any other WireGuard provider (Mullvad, IVPN, or your own VPS) works identically.
3. Import into RyanVPN via **+ File**, **Paste**, **Folder**, or simply **Drag & Drop** `.conf` file(s) onto the RyanVPN window (files dropped manually into `%APPDATA%\RyanPrivacy\profiles\` are also auto-discovered).
4. RyanVPN parses `[Interface]` and `[Peer]` comments (e.g., `# NL-FREE#16`), caches Endpoint GeoIP lookups, and groups profiles by **Country + Flag**.
5. Click **Test All Profiles (Ping & Load)** to measure per-server latency, jitter, and estimated congestion (**Green** = Fast / Low Load, **Yellow** = Moderate, **Red** = High Latency / Offline), or click **Connect Fastest Server**.

---

## 2. Sub-Config / Backup VPN Failover & Auto-Failback

Attach one or more backup `.conf` profiles to any primary profile inside **Backup Sub-Config Failover & Auto-Failback**:

| Strategy | Best For | How It Works |
| :--- | :--- | :--- |
| **Single-Session Standby Failover** *(Default)* | **1-device free accounts** (e.g., Proton Free) | Keeps **only the active tunnel** handshaking so your provider never kicks a duplicate session. Continuously probes active latency/reachability; switches cleanly to **Backup #1** after 3 consecutive failed probes or sustained >250 ms spikes. Waits a **12-minute cooldown** (letting 10-minute WireGuard server sessions expire cleanly) before probing Primary again and auto-failing back only if Primary is faster by at least the **40 ms hysteresis** margin. |
| **Seamless Active Failover (`sing-box urltest`)** | Multi-device / multi-provider accounts | Runs a native `sing-box` `urltest` outbound group (`interrupt_exist_connections: false`, 60 s interval, 60 ms tolerance) that shifts traffic automatically to the lowest-latency backup without dropping active streams. |

Use **Switch Backup** / **Primary** anytime in the hero card to force a manual node switch, and review the **Last switch** reason and timestamp right beneath the live throughput graph.

---

## 3. Host `RyanDPI` + VM `RyanVPN` Harmony & Smart Firefox Bridge (`127.0.0.1:25344`)

### Safety & Mutual Exclusion Rules
- **VM / VPN Harmony Mode (ON by default in RyanDPI):** Automatically excludes WireGuard UDP port `51820`, every dynamic WireGuard endpoint port found in your local `%APPDATA%\RyanPrivacy\profiles\`, VM hypervisors (`vmware-vmx`, `vmnat`, `VirtualBoxVM`, `vmwp`, `qemu`), and `sing-box.exe` from ProxiFyre/DPI interference, while keeping `BypassLan = true`.
- **Smart Mutual Exclusion:** RyanPrivacy never allows **Host RyanDPI** and **TUN RyanVPN (Full Tunnel / Split Tunnel)** to run simultaneously on the **same** OS instance — starting one cleanly stops the other first.
- **Coexistence Exception:** The userspace **Smart Firefox Bridge (`127.0.0.1:25344`, zero Windows TUN adapter)** is explicitly allowed to run alongside **Host RyanDPI** when Harmony Mode is enabled!

### Architecture: Host DPI + VM Full-Tunnel + Seamless Host Firefox
1. **Inside your VM:**
   - Install/copy **RyanPrivacy** and your WireGuard `.conf` profiles into `%APPDATA%\RyanPrivacy\profiles\` inside the VM.
   - Open **RyanVPN**, select **Mode A: Full Tunnel**, enable **Inside VM: Allow LAN Clients (No-Auth SOCKS5)**, and optionally enter your Host PC's LAN IP to restrict access strictly to your Host (defaults to RFC1918 LAN only; **no SOCKS5 username/password** so Firefox's manual proxy UI works cleanly).
   - Connect RyanVPN and copy the displayed **`<VM_LAN_IP>:25344`** endpoint.
2. **On your Host PC:**
   - Keep **RyanDPI** running with **VM / VPN Harmony Mode** enabled for full-speed gaming & DPI bypass.
   - Open **RyanVPN → Mode C: Smart Firefox Bridge**, enter `<VM_LAN_IP>:25344`, select a **Local Fallback WireGuard Profile** (e.g., your local profile with its attached backup), and click **Start Firefox Bridge**.
   - **Automatic Switching & Fail-Closed Protection:**
     - **VM Proxy ONLINE:** `127.0.0.1:25344` forwards directly to `<VM_LAN_IP>:25344`, and the host's local WireGuard outbound stays **completely stopped** (never violating 1-device limits!).
     - **VM Proxy OFFLINE:** Automatically starts the local userspace WireGuard outbound behind `127.0.0.1:25344` so Firefox keeps exiting through your VPN seamlessly.
     - **VM Proxy BACK ONLINE:** Waits a 5-second debounce, stops local WireGuard cleanly, and switches back to the VM proxy.
     - **Both Unavailable (Fail-Closed):** Switches `127.0.0.1:25344` to `action: "reject"` — **never** falls back to `direct` so Firefox can never leak your real ISP IP!
3. **Configure Firefox Once (Never Edit Again):**
   - Open Firefox **Settings** → search **`proxy`** *(in Firefox 152+: Privacy & Security → Connection and software security → Advanced settings)* → **Manual proxy configuration**:
     - **SOCKS Host:** `127.0.0.1`
     - **Port:** `25344`
     - Select **SOCKS v5** (leave Username/Password empty)
     - Check **Proxy DNS when using SOCKS v5**
   - Click **Check Leaks** in RyanVPN to confirm your Direct IP vs. Tunnel/Bridge IP, Country, City, ISP, and IPv6 protection.

---

## 4. Discord Black Screen Share Fix & Discord Phoenix (Native Rust Client) Compatibility

### What Caused Black Screen Share (Outgoing & Incoming) & How v4.0.0 Fixes It
1. **Corrupted WebRTC Video UDP & Oversized MTU:** Previously, enabling UDP bypass injected `-a 1` fake UDP packets and routed high-bitrate Discord WebRTC DTLS-SRTP video streams (`UDP 50000–65535`) through `ciadpi`'s local UDP proxy (and used an `8500`-byte TUN MTU on Android), causing small voice packets to connect while large video keyframes dropped into a solid black screen.
2. **Blanket UDP/443 Block:** Blocking all outbound UDP/443 globally could break Discord's TURN/media UDP/443 fallback on ISPs that filter high UDP ports.
3. **Fixes in RyanPrivacy v4.0.0:**
   - **Discord Screen Share & Phoenix Safe Mode (ON by default on Windows & Android):** Keeps Discord WebRTC video UDP uncorrupted (`-a 1` disabled on media flows, MTU clamped to **1380–1400**), and scopes Windows QUIC UDP/443 fallback rules strictly to installed browser executables (`chrome.exe`, `msedge.exe`, `firefox.exe`, `brave.exe`, `opera.exe`, `vivaldi.exe`) so Discord TURN/media and WireGuard UDP are untouched.
   - **Full Discord Phoenix (Native Rust) Support:** Dynamically detects and matches `Discord.exe`, `DiscordPTB.exe`, `DiscordCanary.exe`, `DiscordDevelopment.exe`, `discord-phoenix.exe`, `DiscordPhoenix.exe`, `Vesktop.exe`, `Equibop.exe`, `Legcord.exe`, and `%LOCALAPPDATA%\Discord*` / Phoenix `Update.exe` on Windows, plus `com.discord` and `com.discord.phoenix` on Android — using standard RFC TLS ClientHello SNI parsing compatible with Rust (`rustls` / `boring` / Schannel) with zero Electron-only flags.
   - **Fallback Preset for Strict UDP-Filtering ISPs:** If your ISP drops raw WebRTC UDP even without DPI mangling, switch to **RyanVPN → Mode B: Per-App Split Tunnel → Load Discord + Phoenix Preset** to route only Discord/Phoenix TCP + UDP + IPv4/IPv6 over WireGuard (`MTU 1380`) while all games stay direct!
   - **Built-In Diagnostic:** Click **Test Discord & Phoenix** on the RyanDPI tab to test (a) Discord API/Gateway TLS, (b) `updates.discord.com` & Media CDN, (c) real RFC 5389 UDP STUN + **1200-byte DF video-keyframe MTU probe**, and (d) live process/rule matching.

---

## 5. Infinite Auto-Updater Loop Fix (Android & Desktop)

- **Root Cause Pinpointed:** GitHub Release `v3.2.2` bumped the tag for Windows while attaching `RyanDPI-Android-3.2.1.apk` (`versionName="3.2.1"`, `versionCode=321`). Android's `UpdateChecker` compared only `tag_name` (`3.2.2`) against `BuildConfig.VERSION_NAME` (`3.2.1`) without inspecting the APK asset filename version or the downloaded APK's manifest version, and had no dismissed-version persistence — reinstalling `3.2.1` in an infinite loop on every launch.
- **Permanent Fix:**
  1. **Single Source of Truth:** Root `VERSION` (`4.0.0`) drives Windows `RyanDPI.csproj`, `src/build.bat`, `src/RyanDPI-Setup.iss`, and Android `build.gradle.kts` (`versionName = "4.0.0"`, `versionCode = 40000`).
  2. **Strict SemVer 2.0.0 Comparator:** Strips `v`/`V`, whitespace, and `+build` metadata, orders pre-releases properly (`1.2.0-beta.1 < 1.2.0`), and prompts strictly on `effectiveRemote > installed`.
  3. **Asset Filename + Pre-Install APK Archive Verification:** Compares `min(releaseTagVersion, apkAssetFilenameVersion)` before prompting, purges stale cached APKs before downloading, verifies `PackageManager.getPackageArchiveInfo()` before launching the installer, and persists dismissed versions (`Later` button).

---

## 6. Android Background App Killing / RAM Pressure Fix

- **Root Cause Pinpointed:** `RyanDpiVpnService` previously ran inside the same OS process as the Jetpack Compose UI (`MainActivity`), pinning the full Compose/Material3/Skia UI heap (~150–250 MB) at foreground-service priority so Android's LMKD killed background apps like YouTube Shorts within ~10 seconds. Additionally, `libusque.so` had no Go heap cap (`GOMEMLIMIT`) and `hev-socks5-tunnel` used an oversized `8500` MTU.
- **Permanent Fix:**
  1. **Process Isolation (`android:process=":vpn"`):** `RyanDpiVpnService` now runs in a dedicated lean `:vpn` process communicating via lightweight `VpnProcessIpc` (active only while the UI is visible), allowing Android to reclaim the UI process freely whenever you switch away.
  2. **Memory Budgets & `onTrimMemory()`:** Reduced TUN MTU to `1400`, shrunk `hev-socks5-tunnel` native buffers (`tcp=16384`, `udp=32768`, `stack=24576`), capped Go runtime memory (`GOMEMLIMIT=32MiB`, `GOGC=25`), lowered DoH cache ceiling (`512` → `64` on trim), added `onTrimMemory()` handlers across Application, Service, DoH resolver, and NIO Gateway, and kept `setMetered(false)` on Android 10+.
  3. **In-App Mobile Health Diagnostics & 1-Tap YouTube Bypass:** Tools tab displays live **`:vpn` Service RAM (PSS / RSS MB)**, **UI Process RAM (PSS MB)**, **Tunnel Uptime**, and **Reconnect Count**, plus a 1-tap **Bypass YouTube & Heavy Media Apps** option in Split Tunnel.
- **Upgrade Note:** Android keeps `applicationId = "com.ryandpi.android"` so existing RyanDPI installs upgrade cleanly in-place to **RyanPrivacy** without losing settings.
