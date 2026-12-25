package com.ryandpi.android.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.ContentPaste
import androidx.compose.material.icons.rounded.DeleteOutline
import androidx.compose.material.icons.rounded.PowerSettingsNew
import androidx.compose.material.icons.rounded.Speed
import androidx.compose.material.icons.rounded.VpnKey
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import com.ryandpi.android.engine.VpnStatus
import com.ryandpi.android.engine.VpnUiState
import com.ryandpi.android.service.RyanDpiVpnService
import com.ryandpi.android.vpn.ActiveTunnelEngineMode
import com.ryandpi.android.vpn.AndroidVpnProfile
import com.ryandpi.android.vpn.VpnProfileRepository

@Composable
fun RyanVpnTab(
    profileStore: VpnProfileRepository.ProfileStoreState,
    vpnState: VpnUiState,
    testingProfileIds: Set<String>,
    isTestingAll: Boolean,
    onToggleVpnConnect: (String) -> Unit,
    onSelectProfile: (String) -> Unit,
    onDeleteProfile: (String) -> Unit,
    onImportFileClick: () -> Unit,
    onImportPastedConfig: (String, String) -> Unit,
    onTestProfile: (AndroidVpnProfile) -> Unit,
    onTestAllProfiles: () -> Unit
) {
    val c = LocalRyanDpiColors.current
    var showPasteDialog by remember { mutableStateOf(false) }

    val selectedProfile = profileStore.profiles.firstOrNull { it.id == profileStore.selectedProfileId }
        ?: profileStore.profiles.firstOrNull()
    val isVpnActive = vpnState.status == VpnStatus.CONNECTED && vpnState.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN
    val isVpnConnecting = vpnState.status == VpnStatus.CONNECTING && vpnState.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 16.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // Hero RyanVPN Status & Connect Card
        Surface(
            shape = RoundedCornerShape(16.dp),
            color = c.bgCard,
            border = BorderStroke(1.2.dp, if (isVpnActive) c.success else c.borderSubtle),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.padding(16.dp)) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Box(
                        modifier = Modifier
                            .size(50.dp)
                            .clip(RoundedCornerShape(14.dp))
                            .background(if (isVpnActive) c.successBg else c.bgCardAlt)
                            .border(1.2.dp, if (isVpnActive) c.success else c.borderActive, RoundedCornerShape(14.dp)),
                        contentAlignment = Alignment.Center
                    ) {
                        Icon(
                            imageVector = Icons.Rounded.VpnKey,
                            contentDescription = "RyanVPN",
                            tint = if (isVpnActive) c.success else c.textPrimary,
                            modifier = Modifier.size(26.dp)
                        )
                    }
                    Spacer(Modifier.width(12.dp))
                    Column(modifier = Modifier.weight(1f)) {
                        Text(
                            text = when {
                                isVpnActive -> "RyanVPN Connected"
                                isVpnConnecting -> "Connecting RyanVPN..."
                                else -> "RyanVPN (sing-box)"
                            },
                            color = c.textPrimary,
                            fontSize = 16.sp,
                            fontWeight = FontWeight.Bold
                        )
                        Text(
                            text = when {
                                isVpnActive -> vpnState.activeVpnProfileName.ifBlank { selectedProfile?.displayName ?: "Active Tunnel" }
                                selectedProfile != null -> "${selectedProfile.flagEmoji} ${selectedProfile.displayName} [${selectedProfile.protocol.shortTag}]"
                                else -> "WireGuard • AmneziaWG • VLESS+Reality • Hysteria2"
                            },
                            color = if (isVpnActive) c.success else c.textSecondary,
                            fontSize = 12.sp,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                }

                if (isVpnActive) {
                    Spacer(Modifier.height(12.dp))
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(10.dp))
                            .background(c.bgCardAlt)
                            .padding(horizontal = 12.dp, vertical = 9.dp),
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text(
                            text = "↓ ${RyanDpiVpnService.formatSpeed(vpnState.rxBytesPerSec)} (${RyanDpiVpnService.formatCompactBytes(vpnState.rxBytes)})",
                            color = c.success,
                            fontSize = 11.5.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                        Text(
                            text = "↑ ${RyanDpiVpnService.formatSpeed(vpnState.txBytesPerSec)} (${RyanDpiVpnService.formatCompactBytes(vpnState.txBytes)})",
                            color = c.textSecondary,
                            fontSize = 11.5.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                    }
                }

                if (!vpnState.errorMessage.isNullOrBlank() && vpnState.activeEngineMode == ActiveTunnelEngineMode.RYAN_VPN) {
                    Spacer(Modifier.height(8.dp))
                    Text(
                        text = vpnState.errorMessage,
                        color = c.danger,
                        fontSize = 11.5.sp
                    )
                }

                Spacer(Modifier.height(14.dp))
                Button(
                    onClick = {
                        if (isVpnActive || isVpnConnecting) {
                            onToggleVpnConnect(selectedProfile?.id.orEmpty())
                        } else if (selectedProfile != null) {
                            onToggleVpnConnect(selectedProfile.id)
                        }
                    },
                    enabled = isVpnActive || isVpnConnecting || selectedProfile != null,
                    shape = RoundedCornerShape(12.dp),
                    colors = ButtonDefaults.buttonColors(
                        containerColor = if (isVpnActive) c.success else c.accentRed,
                        contentColor = if (isVpnActive) Color(0xFF04140B) else c.onAccent
                    ),
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(46.dp)
                ) {
                    if (isVpnConnecting) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(18.dp),
                            strokeWidth = 2.dp,
                            color = c.onAccent
                        )
                        Spacer(Modifier.width(8.dp))
                    } else {
                        Icon(Icons.Rounded.PowerSettingsNew, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(8.dp))
                    }
                    Text(
                        text = when {
                            isVpnActive -> "Disconnect RyanVPN"
                            isVpnConnecting -> "Connecting..."
                            selectedProfile != null -> "Connect ${selectedProfile.displayName}"
                            else -> "Import a Profile to Connect"
                        },
                        fontWeight = FontWeight.Bold,
                        fontSize = 14.sp,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
        }

        // Import & Real Handshake Test Toolbar
        Surface(
            shape = RoundedCornerShape(14.dp),
            color = c.bgCard,
            border = BorderStroke(1.dp, c.borderSubtle),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    text = "VPN Profiles (${profileStore.profiles.size})",
                    color = c.textPrimary,
                    fontWeight = FontWeight.Bold,
                    fontSize = 14.sp
                )
                Text(
                    text = "Supports WireGuard (.conf, MTU=1280, Keepalive=25), AmneziaWG (Jc/S1/S2/H1-H4 for RU TSPU), VLESS+Reality (vless://), and Hysteria2 (hy2://).",
                    color = c.textSecondary,
                    fontSize = 11.5.sp
                )
                Row(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    OutlinedButton(
                        onClick = onImportFileClick,
                        shape = RoundedCornerShape(10.dp),
                        border = BorderStroke(1.dp, c.borderSubtle),
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp),
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Rounded.Add, contentDescription = null, tint = c.textPrimary, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("Import File", color = c.textPrimary, fontSize = 12.sp, maxLines = 1)
                    }
                    OutlinedButton(
                        onClick = { showPasteDialog = true },
                        shape = RoundedCornerShape(10.dp),
                        border = BorderStroke(1.dp, c.borderSubtle),
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp),
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Rounded.ContentPaste, contentDescription = null, tint = c.textPrimary, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("Paste URI/Conf", color = c.textPrimary, fontSize = 12.sp, maxLines = 1)
                    }
                }
                if (profileStore.profiles.isNotEmpty()) {
                    OutlinedButton(
                        onClick = onTestAllProfiles,
                        enabled = !isTestingAll,
                        shape = RoundedCornerShape(10.dp),
                        border = BorderStroke(1.dp, c.borderSubtle),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        if (isTestingAll) {
                            CircularProgressIndicator(modifier = Modifier.size(15.dp), strokeWidth = 2.dp, color = c.textPrimary)
                            Spacer(Modifier.width(8.dp))
                            Text("Testing Real In-Tunnel Handshakes...", color = c.textPrimary, fontSize = 12.sp)
                        } else {
                            Icon(Icons.Rounded.Speed, contentDescription = null, tint = c.textPrimary, modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(6.dp))
                            Text("Test All Profiles (Real Handshake & Exit IP)", color = c.textPrimary, fontSize = 12.sp)
                        }
                    }
                }
            }
        }

        // Empty State Onboarding
        if (profileStore.profiles.isEmpty()) {
            Surface(
                shape = RoundedCornerShape(14.dp),
                color = c.bgCardAlt,
                border = BorderStroke(1.dp, c.borderSubtle),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text(
                        text = "Bring Your Own Config (Zero Hardcoded Accounts)",
                        color = c.textPrimary,
                        fontWeight = FontWeight.Bold,
                        fontSize = 13.sp
                    )
                    Text(
                        text = "• Free Proton VPN WireGuard: download a .conf at account.protonvpn.com and tap Import File.\n• Russia TSPU: paste an AmneziaWG .conf (Jc/S1/S2/H1-H4), vless:// (Reality), or hysteria2:// link.",
                        color = c.textSecondary,
                        fontSize = 11.5.sp,
                        lineHeight = 16.sp
                    )
                }
            }
        } else {
            // Profile Cards
            profileStore.profiles.forEach { profile ->
                val isSelected = profile.id == selectedProfile?.id
                val isTestingThis = profile.id in testingProfileIds
                Surface(
                    shape = RoundedCornerShape(14.dp),
                    color = c.bgCard,
                    border = BorderStroke(if (isSelected) 1.5.dp else 1.dp, if (isSelected) c.borderActive else c.borderSubtle),
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable { onSelectProfile(profile.id) }
                ) {
                    Column(modifier = Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                            Box(
                                modifier = Modifier
                                    .size(9.dp)
                                    .clip(CircleShape)
                                    .background(
                                        when {
                                            profile.handshakeVerified -> c.success
                                            profile.lastHealthError.isNotBlank() -> c.danger
                                            else -> c.textMuted
                                        }
                                    )
                            )
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = "${profile.flagEmoji} ${profile.displayName}",
                                color = c.textPrimary,
                                fontWeight = FontWeight.Bold,
                                fontSize = 13.5.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f)
                            )
                            Surface(
                                shape = RoundedCornerShape(6.dp),
                                color = c.bgCardAlt,
                                border = BorderStroke(1.dp, c.borderSubtle)
                            ) {
                                Text(
                                    text = profile.protocol.shortTag,
                                    color = c.textPrimary,
                                    fontSize = 10.sp,
                                    fontWeight = FontWeight.Bold,
                                    modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                                )
                            }
                            IconButton(
                                onClick = { onTestProfile(profile) },
                                enabled = !isTestingThis,
                                modifier = Modifier.size(32.dp)
                            ) {
                                if (isTestingThis) {
                                    CircularProgressIndicator(modifier = Modifier.size(14.dp), strokeWidth = 2.dp, color = c.textPrimary)
                                } else {
                                    Icon(Icons.Rounded.Speed, contentDescription = "Test", tint = c.textSecondary, modifier = Modifier.size(18.dp))
                                }
                            }
                            IconButton(
                                onClick = { onDeleteProfile(profile.id) },
                                modifier = Modifier.size(32.dp)
                            ) {
                                Icon(Icons.Rounded.DeleteOutline, contentDescription = "Delete", tint = c.danger, modifier = Modifier.size(18.dp))
                            }
                        }

                        Text(
                            text = "${profile.protocol.displayLabel} • ${profile.endpointDisplay}" +
                                if (isSelected) " • SELECTED" else "",
                            color = c.textSecondary,
                            fontSize = 11.sp,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )

                        if (profile.handshakeVerified) {
                            Text(
                                text = "✓ Verified Handshake • ${profile.lastPingMs} ms • Exit ${profile.lastExitCountry} (${profile.lastExitIp})",
                                color = c.success,
                                fontSize = 11.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                        } else if (profile.lastHealthError.isNotBlank()) {
                            Text(
                                text = "⚠ ${profile.lastHealthError}",
                                color = c.warning,
                                fontSize = 11.sp
                            )
                        }
                    }
                }
            }
        }
        Spacer(Modifier.height(16.dp))
    }

    if (showPasteDialog) {
        PasteVpnConfigDialog(
            onDismiss = { showPasteDialog = false },
            onImport = { name, raw ->
                onImportPastedConfig(name, raw)
                showPasteDialog = false
            }
        )
    }
}

@Composable
private fun PasteVpnConfigDialog(
    onDismiss: () -> Unit,
    onImport: (String, String) -> Unit
) {
    val c = LocalRyanDpiColors.current
    var nameInput by remember { mutableStateOf("") }
    var rawInput by remember { mutableStateOf("") }

    Dialog(onDismissRequest = onDismiss) {
        Surface(
            shape = RoundedCornerShape(16.dp),
            color = c.bgCard,
            border = BorderStroke(1.dp, c.borderSubtle),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text(
                    text = "Paste VPN Config or URI",
                    color = c.textPrimary,
                    fontWeight = FontWeight.Bold,
                    fontSize = 15.sp
                )
                Text(
                    text = "Paste a WireGuard/AmneziaWG .conf, vless:// Reality link, hysteria2:// / hy2:// link, or sing-box JSON.",
                    color = c.textSecondary,
                    fontSize = 11.5.sp
                )
                OutlinedTextField(
                    value = nameInput,
                    onValueChange = { nameInput = it },
                    label = { Text("Optional Name (auto-detected if empty)", fontSize = 11.sp) },
                    singleLine = true,
                    colors = OutlinedTextFieldDefaults.colors(
                        focusedBorderColor = c.borderActive,
                        unfocusedBorderColor = c.borderSubtle,
                        focusedTextColor = c.textPrimary,
                        unfocusedTextColor = c.textPrimary
                    ),
                    modifier = Modifier.fillMaxWidth()
                )
                OutlinedTextField(
                    value = rawInput,
                    onValueChange = { rawInput = it },
                    label = { Text("Config / URI", fontSize = 11.sp) },
                    minLines = 5,
                    maxLines = 8,
                    textStyle = androidx.compose.ui.text.TextStyle(fontFamily = FontFamily.Monospace, fontSize = 11.sp),
                    colors = OutlinedTextFieldDefaults.colors(
                        focusedBorderColor = c.borderActive,
                        unfocusedBorderColor = c.borderSubtle,
                        focusedTextColor = c.textPrimary,
                        unfocusedTextColor = c.textPrimary
                    ),
                    modifier = Modifier.fillMaxWidth()
                )
                Row(horizontalArrangement = Arrangement.End, modifier = Modifier.fillMaxWidth()) {
                    OutlinedButton(onClick = onDismiss, shape = RoundedCornerShape(10.dp)) {
                        Text("Cancel", color = c.textSecondary)
                    }
                    Spacer(Modifier.width(8.dp))
                    Button(
                        onClick = { onImport(nameInput.trim(), rawInput.trim()) },
                        enabled = rawInput.isNotBlank(),
                        shape = RoundedCornerShape(10.dp),
                        colors = ButtonDefaults.buttonColors(containerColor = c.accentRed, contentColor = c.onAccent)
                    ) {
                        Text("Import", fontWeight = FontWeight.Bold)
                    }
                }
            }
        }
    }
}
