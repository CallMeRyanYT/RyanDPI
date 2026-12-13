package com.ryandpi.android.ui

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color

data class RyanDpiColors(
    val bgCanvas: Color,
    val bgCard: Color,
    val bgCardAlt: Color,
    val bgInput: Color,
    val borderSubtle: Color,
    val borderActive: Color,
    val textPrimary: Color,
    val textSecondary: Color,
    val textMuted: Color,
    val accentRed: Color,
    val accentRedDeep: Color,
    val onAccent: Color,
    val success: Color,
    val successBg: Color,
    val warning: Color,
    val warningBg: Color,
    val danger: Color,
    val dangerBg: Color,
    val isDark: Boolean
)

// Exact match to Windows src/RyanDPI/Themes/DarkTheme.xaml (Pure Monochrome Black & White)
val NeonRedDarkPalette = RyanDpiColors(
    bgCanvas = Color(0xFF050507),
    bgCard = Color(0xFF0C0C10),
    bgCardAlt = Color(0xFF15151B),
    bgInput = Color(0xFF08080C),
    borderSubtle = Color(0xFF26262E),
    borderActive = Color(0xFFFFFFFF),
    textPrimary = Color(0xFFFAFAFC),
    textSecondary = Color(0xFFA8A8B3),
    textMuted = Color(0xFF6E6E7A),
    accentRed = Color(0xFFFFFFFF),
    accentRedDeep = Color(0xFFDCDCE6),
    onAccent = Color(0xFF07070A),
    success = Color(0xFF00E676),
    successBg = Color(0xFF082417),
    warning = Color(0xFFFFB020),
    warningBg = Color(0xFF261A08),
    danger = Color(0xFFFF4D5E),
    dangerBg = Color(0xFF240C10),
    isDark = true
)

// Exact match to Windows src/RyanDPI/Themes/LightTheme.xaml (Crisp White & Pitch-Black)
val CrimsonLightPalette = RyanDpiColors(
    bgCanvas = Color(0xFFF4F4F6),
    bgCard = Color(0xFFFFFFFF),
    bgCardAlt = Color(0xFFEFEFF4),
    bgInput = Color(0xFFEAEAF0),
    borderSubtle = Color(0xFFD8D8E0),
    borderActive = Color(0xFF111116),
    textPrimary = Color(0xFF0E0E12),
    textSecondary = Color(0xFF4E4E58),
    textMuted = Color(0xFF767682),
    accentRed = Color(0xFF111116),
    accentRedDeep = Color(0xFF2C2C36),
    onAccent = Color(0xFFFFFFFF),
    success = Color(0xFF059669),
    successBg = Color(0xFFDCFCE7),
    warning = Color(0xFFD97706),
    warningBg = Color(0xFFFEF3C7),
    danger = Color(0xFFDC2626),
    dangerBg = Color(0xFFFEE2E2),
    isDark = false
)

val LocalRyanDpiColors = staticCompositionLocalOf { NeonRedDarkPalette }

@Composable
fun RyanDpiTheme(
    darkTheme: Boolean,
    content: @Composable () -> Unit
) {
    val palette = if (darkTheme) NeonRedDarkPalette else CrimsonLightPalette
    val materialScheme = if (darkTheme) {
        darkColorScheme(
            primary = palette.accentRed,
            onPrimary = palette.onAccent,
            secondary = palette.accentRedDeep,
            background = palette.bgCanvas,
            surface = palette.bgCard,
            surfaceVariant = palette.bgCardAlt,
            onBackground = palette.textPrimary,
            onSurface = palette.textPrimary,
            onSurfaceVariant = palette.textSecondary,
            outline = palette.borderSubtle,
            error = palette.danger
        )
    } else {
        lightColorScheme(
            primary = palette.accentRed,
            onPrimary = palette.onAccent,
            secondary = palette.accentRedDeep,
            background = palette.bgCanvas,
            surface = palette.bgCard,
            surfaceVariant = palette.bgCardAlt,
            onBackground = palette.textPrimary,
            onSurface = palette.textPrimary,
            onSurfaceVariant = palette.textSecondary,
            outline = palette.borderSubtle,
            error = palette.danger
        )
    }

    CompositionLocalProvider(LocalRyanDpiColors provides palette) {
        MaterialTheme(
            colorScheme = materialScheme,
            content = content
        )
    }
}
