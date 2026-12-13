package com.ryandpi.android.ui

import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.size
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.sp

/**
 * Custom vector Black & Neon Red DPI Shield emblem matching RyanDPI's brand identity.
 * Zero-CPU idle design (v3.2.1): only animates during transient `pulsing` (connecting) state,
 * and caches all Path/Brush allocations via `drawWithCache` (0 FPS redraws when idle or connected).
 */
@Composable
fun DpiShieldLogo(
    size: Dp,
    active: Boolean = false,
    pulsing: Boolean = false,
    modifier: Modifier = Modifier
) {
    val glowAlpha: Float = if (pulsing) {
        val transition = rememberInfiniteTransition(label = "shield_glow")
        val animated by transition.animateFloat(
            initialValue = 0.22f,
            targetValue = 0.52f,
            animationSpec = infiniteRepeatable(
                animation = tween(750),
                repeatMode = RepeatMode.Reverse
            ),
            label = "glow_alpha"
        )
        animated
    } else {
        if (active) 0.28f else 0.18f
    }

    val ringColor = if (active) Color(0xFF00E676) else Color(0xFFFFFFFF)
    val accentMono = Color(0xFFFFFFFF)
    val innerStrokeColor = accentMono.copy(alpha = if (active) 0.40f else 0.55f)
    val textSizeSp = (size.value * 0.27f).sp

    Box(
        modifier = modifier.size(size),
        contentAlignment = Alignment.Center
    ) {
        Spacer(
            modifier = Modifier
                .size(size)
                .drawWithCache {
                    val w = this.size.width
                    val h = this.size.height

                    fun buildShieldPath(inset: Float): Path {
                        val left = w * (0.14f + inset)
                        val right = w * (0.86f - inset)
                        val top = h * (0.08f + inset)
                        val shoulderY = h * (0.23f + inset * 0.6f)
                        val midY = h * 0.54f
                        val bottom = h * (0.92f - inset)

                        return Path().apply {
                            moveTo(w * 0.5f, top)
                            lineTo(right, shoulderY)
                            lineTo(right, midY)
                            cubicTo(
                                right, h * 0.74f,
                                w * 0.71f, h * 0.85f,
                                w * 0.5f, bottom
                            )
                            cubicTo(
                                w * 0.29f, h * 0.85f,
                                left, h * 0.74f,
                                left, midY
                            )
                            lineTo(left, shoulderY)
                            close()
                        }
                    }

                    val shieldPath = buildShieldPath(0f)
                    val innerPath = buildShieldPath(0.065f)
                    val center = Offset(w / 2f, h / 2f)
                    val glowRadius = w * 0.52f
                    val bodyBrush = Brush.linearGradient(
                        colors = listOf(Color(0xFF141118), Color(0xFF07070A)),
                        start = Offset(0f, 0f),
                        end = Offset(w, h)
                    )
                    val outerStroke = Stroke(width = w * 0.055f, join = StrokeJoin.Round)
                    val innerStroke = Stroke(width = w * 0.018f, join = StrokeJoin.Round)
                    val glowBrush = Brush.radialGradient(
                        colors = listOf(ringColor.copy(alpha = glowAlpha), Color.Transparent),
                        center = center,
                        radius = glowRadius
                    )

                    onDrawBehind {
                        drawCircle(brush = glowBrush, radius = glowRadius, center = center)
                        drawPath(path = shieldPath, brush = bodyBrush)
                        drawPath(path = shieldPath, color = ringColor, style = outerStroke)
                        drawPath(path = innerPath, color = innerStrokeColor, style = innerStroke)
                    }
                }
        )

        Text(
            text = "DPI",
            color = if (active) Color(0xFF00E676) else Color(0xFFFFFFFF),
            fontSize = textSizeSp,
            fontWeight = FontWeight.Black,
            letterSpacing = (size.value * 0.02f).sp
        )
    }
}

/**
 * Monochrome Black & White RyanPrivacy ("RP") Shield emblem for the top brand lockup.
 * Pure pitch-black background with crisp white double-lined shield, "RP" letters, and white accent bar.
 */
@Composable
fun PrivacyShieldLogo(
    size: Dp,
    modifier: Modifier = Modifier
) {
    val textSizeSp = (size.value * 0.30f).sp

    Box(
        modifier = modifier.size(size),
        contentAlignment = Alignment.Center
    ) {
        Spacer(
            modifier = Modifier
                .size(size)
                .drawWithCache {
                    val w = this.size.width
                    val h = this.size.height

                    fun buildShieldPath(inset: Float): Path {
                        val left = w * (0.14f + inset)
                        val right = w * (0.86f - inset)
                        val top = h * (0.08f + inset)
                        val shoulderY = h * (0.23f + inset * 0.6f)
                        val midY = h * 0.54f
                        val bottom = h * (0.92f - inset)

                        return Path().apply {
                            moveTo(w * 0.5f, top)
                            lineTo(right, shoulderY)
                            lineTo(right, midY)
                            cubicTo(
                                right, h * 0.74f,
                                w * 0.71f, h * 0.85f,
                                w * 0.5f, bottom
                            )
                            cubicTo(
                                w * 0.29f, h * 0.85f,
                                left, h * 0.74f,
                                left, midY
                            )
                            lineTo(left, shoulderY)
                            close()
                        }
                    }

                    val shieldPath = buildShieldPath(0f)
                    val innerPath = buildShieldPath(0.065f)
                    val center = Offset(w / 2f, h / 2f)
                    val glowRadius = w * 0.52f
                    val bodyBrush = Brush.linearGradient(
                        colors = listOf(Color(0xFF121216), Color(0xFF040406)),
                        start = Offset(0f, 0f),
                        end = Offset(w, h)
                    )
                    val outerStroke = Stroke(width = w * 0.055f, join = StrokeJoin.Round)
                    val innerStroke = Stroke(width = w * 0.018f, join = StrokeJoin.Round)
                    val glowBrush = Brush.radialGradient(
                        colors = listOf(Color(0x30FFFFFF), Color.Transparent),
                        center = center,
                        radius = glowRadius
                    )

                    onDrawBehind {
                        drawCircle(brush = glowBrush, radius = glowRadius, center = center)
                        drawPath(path = shieldPath, brush = bodyBrush)
                        drawPath(path = shieldPath, color = Color.White, style = outerStroke)
                        drawPath(path = innerPath, color = Color(0x99FFFFFF), style = innerStroke)
                    }
                }
        )

        Text(
            text = "RP",
            color = Color.White,
            fontSize = textSizeSp,
            fontWeight = FontWeight.Black,
            letterSpacing = (size.value * 0.02f).sp
        )
    }
}
