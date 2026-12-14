// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.sqrt

/**
 * Parsed output of `wm size` and `wm density` from the remote Android device.
 */
data class DisplayMetricsProbe(
    val physicalWidth: Int,
    val physicalHeight: Int,
    val overrideWidth: Int? = null,
    val overrideHeight: Int? = null,
    val physicalDensity: Int,
    val overrideDensity: Int? = null,
) {
    val hasOverrideSize: Boolean get() = overrideWidth != null && overrideHeight != null
    val hasOverrideDensity: Boolean get() = overrideDensity != null
}

/**
 * Planned remote display resolution and DPI aligned to 16px boundaries for hardware/software encoders.
 */
data class PlannedResolution(
    val width: Int,
    val height: Int,
    val densityDpi: Int,
) {
    fun toNewDisplaySpec(): String = "${width}x${height}/${densityDpi}"
    fun toWmSizeSpec(): String = "${width}x${height}"
}

/**
 * RDP-like client viewport resolution planner for scrcpy native virtual displays (`new_display + flex_display`).
 *
 * Matches the client viewport aspect ratio while respecting software-encoder pixel budgets,
 * hardware-encoder max edge caps, 16-pixel macroblock alignment, and proportional DPI scaling.
 */
object ScrcpyResolutionPlanner {
    const val MIN_EDGE = 480
    const val MAX_EDGE = 2560
    const val HW_MAX_LONG_EDGE = 1920
    const val SW_CONSTRAINED_PIXEL_BUDGET = 680_000
    const val MIN_DPI = 200
    const val MAX_DPI = 480
    const val DEFAULT_PHYS_DPI = 420
    const val DEFAULT_PHYS_SHORT_EDGE = 1080

    private val physicalSizeRegex = Regex("""Physical\s+size:\s*(\d+)\s*x\s*(\d+)""", RegexOption.IGNORE_CASE)
    private val overrideSizeRegex = Regex("""Override\s+size:\s*(\d+)\s*x\s*(\d+)""", RegexOption.IGNORE_CASE)
    private val physicalDensityRegex = Regex("""Physical\s+density:\s*(\d+)""", RegexOption.IGNORE_CASE)
    private val overrideDensityRegex = Regex("""Override\s+density:\s*(\d+)""", RegexOption.IGNORE_CASE)

    fun parseWmOutput(raw: String): DisplayMetricsProbe? {
        if (raw.isBlank()) return null
        val physSize = physicalSizeRegex.find(raw)
        val ovrSize = overrideSizeRegex.find(raw)
        val physDens = physicalDensityRegex.find(raw)
        val ovrDens = overrideDensityRegex.find(raw)

        val physW = physSize?.groupValues?.getOrNull(1)?.toIntOrNull() ?: return null
        val physH = physSize.groupValues.getOrNull(2)?.toIntOrNull() ?: return null
        if (physW <= 0 || physH <= 0) return null

        val ovrW = ovrSize?.groupValues?.getOrNull(1)?.toIntOrNull()?.takeIf { it > 0 }
        val ovrH = ovrSize?.groupValues?.getOrNull(2)?.toIntOrNull()?.takeIf { it > 0 }
        val pDpi = physDens?.groupValues?.getOrNull(1)?.toIntOrNull()?.takeIf { it > 0 } ?: DEFAULT_PHYS_DPI
        val oDpi = ovrDens?.groupValues?.getOrNull(1)?.toIntOrNull()?.takeIf { it > 0 }

        return DisplayMetricsProbe(
            physicalWidth = physW,
            physicalHeight = physH,
            overrideWidth = if (ovrW != null && ovrH != null) ovrW else null,
            overrideHeight = if (ovrW != null && ovrH != null) ovrH else null,
            physicalDensity = pDpi,
            overrideDensity = oDpi,
        )
    }

    /**
     * Computes an encoder-friendly, 16px-aligned target resolution & DPI preserving the exact
     * aspect ratio of [clientWidthPx] x [clientHeightPx].
     */
    fun plan(
        clientWidthPx: Int,
        clientHeightPx: Int,
        isSoftwareOnly: Boolean,
        cpuCores: Int,
        tierMaxSize: Int,
        physMetrics: DisplayMetricsProbe? = null,
    ): PlannedResolution? {
        if (clientWidthPx <= 0 || clientHeightPx <= 0) return null

        val ratio = clientWidthPx.toDouble() / clientHeightPx.toDouble()
        var targetW: Double
        var targetH: Double

        if (isSoftwareOnly && cpuCores <= 2) {
            // Software-only constrained devices (e.g., 1-2 core cloud Android) use a strict pixel budget.
            val pixelBudget = when {
                tierMaxSize in 1..720 -> 360_000.0
                tierMaxSize in 721..960 -> 520_000.0
                else -> SW_CONSTRAINED_PIXEL_BUDGET.toDouble()
            }
            targetW = sqrt(pixelBudget * ratio)
            targetH = targetW / ratio
        } else {
            val capLong = if (tierMaxSize > 0) {
                min(tierMaxSize, HW_MAX_LONG_EDGE)
            } else {
                HW_MAX_LONG_EDGE
            }.coerceIn(MIN_EDGE, MAX_EDGE)

            if (clientWidthPx >= clientHeightPx) {
                targetW = capLong.toDouble()
                targetH = targetW / ratio
            } else {
                targetH = capLong.toDouble()
                targetW = targetH * ratio
            }
        }

        // Align down to 16px boundaries to stay strictly within budget/cap, then clamp to [480, 2560].
        var w = alignDown16(targetW).coerceIn(alignUp16(MIN_EDGE), alignDown16(MAX_EDGE.toDouble()))
        var h = alignDown16(targetH).coerceIn(alignUp16(MIN_EDGE), alignDown16(MAX_EDGE.toDouble()))

        // Final safety check for SW-constrained pixel budget after clamping.
        if (isSoftwareOnly && cpuCores <= 2) {
            val budget = when {
                tierMaxSize in 1..720 -> 360_000
                tierMaxSize in 721..960 -> 520_000
                else -> SW_CONSTRAINED_PIXEL_BUDGET
            }
            while (w.toLong() * h.toLong() > budget.toLong() && (w > alignUp16(MIN_EDGE) || h > alignUp16(MIN_EDGE))) {
                if (w >= h && w > alignUp16(MIN_EDGE)) {
                    w -= 16
                    h = alignDown16(w / ratio).coerceAtLeast(alignUp16(MIN_EDGE))
                } else if (h > alignUp16(MIN_EDGE)) {
                    h -= 16
                    w = alignDown16(h * ratio).coerceAtLeast(alignUp16(MIN_EDGE))
                } else {
                    break
                }
            }
        }

        val physDpi = physMetrics?.physicalDensity?.takeIf { it > 0 } ?: DEFAULT_PHYS_DPI
        val physShort = physMetrics?.let { min(it.physicalWidth, it.physicalHeight) }?.takeIf { it > 0 }
            ?: DEFAULT_PHYS_SHORT_EDGE
        val targetShort = min(w, h)
        val dpi = (physDpi.toDouble() * targetShort.toDouble() / physShort.toDouble())
            .roundToInt()
            .coerceIn(MIN_DPI, MAX_DPI)

        return PlannedResolution(width = w, height = h, densityDpi = dpi)
    }

    /**
     * Builds the shell command to restore the remote display to its pre-session state.
     */
    fun buildRestoreCommand(original: DisplayMetricsProbe?): String {
        val sizeCmd = if (original?.overrideWidth != null && original.overrideHeight != null) {
            "wm size ${original.overrideWidth}x${original.overrideHeight}"
        } else {
            "wm size reset"
        }
        val densityCmd = if (original?.overrideDensity != null) {
            "wm density ${original.overrideDensity}"
        } else {
            "wm density reset"
        }
        return "$sizeCmd; $densityCmd"
    }

    private fun alignDown16(value: Double): Int = (value.toInt() / 16) * 16

    private fun alignUp16(value: Int): Int = ((value + 15) / 16) * 16
}
