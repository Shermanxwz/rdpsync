package com.rdp.sync.storage

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import androidx.core.content.ContextCompat

enum class RdpAudioMode(val code: Int) {
    LOCAL(0),
    REMOTE(1),
    MUTE(2);

    companion object {
        fun fromCode(code: Int): RdpAudioMode = entries.firstOrNull { it.code == code } ?: LOCAL
    }
}

/**
 * Shared persistent experience preferences ("session_preferences"), used identically by
 * DeviceDetailScreen before connecting and RdpConnectionScreen / DisplaySettingsDialog in-session.
 */
object SessionExperiencePrefs {
    const val PREFS_NAME = "session_preferences"
    private const val KEY_CLIPBOARD_SYNC = "clipboard_sync_enabled"
    private const val KEY_AUDIO_MODE = "audio_mode"
    private const val KEY_MIC_REDIRECT = "mic_redirect_enabled"
    private const val KEY_CAMERA_REDIRECT = "camera_redirect_enabled"
    private const val KEY_HARDWARE_DECODE = "hardware_decode"
    private const val KEY_RDP_FULLSCREEN = "rdp_fullscreen_enabled"
    private const val KEY_SCRCPY_FULLSCREEN = "scrcpy_fullscreen_enabled"
    private const val KEY_SSH_FONT_SIZE_SP = "ssh_font_size_sp"

    const val CLIPBOARD_TEXT_CAP_BYTES = 512 * 1024
    const val SSH_FONT_MIN_SP = 10f
    const val SSH_FONT_MAX_SP = 20f

    private fun prefs(context: Context) =
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun isClipboardSyncEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_CLIPBOARD_SYNC, true)

    fun setClipboardSyncEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_CLIPBOARD_SYNC, enabled).apply()
    }

    fun getAudioMode(context: Context): RdpAudioMode =
        RdpAudioMode.fromCode(prefs(context).getInt(KEY_AUDIO_MODE, RdpAudioMode.LOCAL.code))

    fun setAudioMode(context: Context, mode: RdpAudioMode) {
        prefs(context).edit().putInt(KEY_AUDIO_MODE, mode.code).apply()
    }

    fun hasMicPermission(context: Context): Boolean =
        ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED

    fun isMicRedirectEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_MIC_REDIRECT, false)

    fun setMicRedirectEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_MIC_REDIRECT, enabled).apply()
    }

    fun shouldEnableMicOnConnect(context: Context): Boolean =
        isMicRedirectEnabled(context) && hasMicPermission(context)

    fun hasCameraPermission(context: Context): Boolean =
        ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED

    fun isCameraRedirectEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_CAMERA_REDIRECT, false)

    fun setCameraRedirectEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_CAMERA_REDIRECT, enabled).apply()
    }

    fun shouldEnableCameraOnConnect(context: Context): Boolean =
        isCameraRedirectEnabled(context) && hasCameraPermission(context)

    fun isHardwareDecodeEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_HARDWARE_DECODE, false)

    fun setHardwareDecodeEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_HARDWARE_DECODE, enabled).apply()
    }

    fun isRdpFullscreenEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_RDP_FULLSCREEN, com.rdp.sync.ui.rdp.SessionUiDefaults.FULLSCREEN)

    fun setRdpFullscreenEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_RDP_FULLSCREEN, enabled).apply()
    }

    fun isScrcpyFullscreenEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_SCRCPY_FULLSCREEN, false)

    fun setScrcpyFullscreenEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_SCRCPY_FULLSCREEN, enabled).apply()
    }

    fun getSshFontSizeSp(context: Context, fallback: Float): Float {
        val saved = prefs(context).getFloat(KEY_SSH_FONT_SIZE_SP, 0f)
        return if (saved in SSH_FONT_MIN_SP..SSH_FONT_MAX_SP) saved else fallback
    }

    fun setSshFontSizeSp(context: Context, value: Float) {
        prefs(context).edit().putFloat(KEY_SSH_FONT_SIZE_SP, value.coerceIn(SSH_FONT_MIN_SP, SSH_FONT_MAX_SP)).apply()
    }
}
