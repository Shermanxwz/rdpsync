package com.rdp.sync

import android.content.res.Configuration
import android.graphics.Bitmap
import android.os.Build
import android.os.ParcelFileDescriptor
import androidx.activity.compose.LocalActivityResultRegistryOwner
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asAndroidBitmap
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowInsetsControllerCompat
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.platform.graphics.HardwareRendererCompat
import com.rdp.sync.data.Device
import com.rdp.sync.display.SessionDisplaySettings
import com.rdp.sync.manager.SyncDirection
import com.rdp.sync.network.RdpInputDispatcher
import com.rdp.sync.network.SharedDriveMode
import com.rdp.sync.network.SharedDriveState
import com.rdp.sync.network.SharedDriveStatus
import com.rdp.sync.network.ssh.PtyHandle
import com.rdp.sync.network.ssh.SftpItem
import com.rdp.sync.network.ssh.SftpListing
import com.rdp.sync.network.ssh.SftpPath
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.network.ssh.SshTerminalSession
import com.rdp.sync.security.*
import java.io.ByteArrayOutputStream
import java.io.PipedInputStream
import java.io.PipedOutputStream
import com.rdp.sync.ui.MainActivity
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.scrcpy.adb.AdbDirEntry
import com.rdp.sync.ui.scrcpy.ScrcpyDetailScreen
import com.rdp.sync.ui.scrcpy.ScrcpyEditScreen
import com.rdp.sync.ui.scrcpy.ScrcpyFileManagerContent
import com.rdp.sync.ui.scrcpy.ScrcpyListScreen
import com.rdp.sync.ui.scrcpy.ScrcpySessionPreviewScreen
import com.rdp.sync.ui.screens.*
import com.rdp.sync.ui.sharedspace.SharedDriveStatusDialog
import com.rdp.sync.ui.theme.RdpSyncTheme
import com.rdp.sync.viewmodel.UiState
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.security.MessageDigest
import java.util.Locale

/** UI-only evidence. Synthetic profiles, no network, real credentials, pins, or filesystem sharing. */
@RunWith(AndroidJUnit4::class)
class ProductUiInstrumentedTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()
    private val instrumentation get() = InstrumentationRegistry.getInstrumentation()
    private val evidence by lazy { File(instrumentation.targetContext.getExternalFilesDir(null), "product-ui-evidence").apply { mkdirs() } }
    private val capturedFiles = mutableListOf<JSONObject>()
    private var activePrefix = ""
    private var activeStateTag = ""
    private var capturePlan: Set<String> = emptySet()
    private val profile = Device(id = 900081, name = "Design studio · 设计工作室", host = "workstation-long-name.example.test", username = "example-user-with-long-name", password = "")

    @Test fun englishLight() = matrix("en", false, 1f)
    @Test fun englishDark() = matrix("en", true, 1f)
    @Test fun chineseLight() = matrix("zh", false, 1f)
    @Test fun chineseDark() = matrix("zh", true, 1f)
    @Test fun homeEnglishLight() = matrix("en", false, 1.3f, 320, "homeEnglishLight")
    @Test fun homeEnglishDark() = matrix("en", true, 1.3f, 320, "homeEnglishDark")
    @Test fun homeChineseLight() = matrix("zh", false, 1.3f, 320, "homeChineseLight")
    @Test fun homeChineseDark() = matrix("zh", true, 1.3f, 320, "homeChineseDark")
    @Test fun narrowLargeText() = matrix("en", false, 1.5f, 320)
    @Test fun expandedWidth() {
        val actual = instrumentation.targetContext.resources.configuration.screenWidthDp
        assumeTrue("Run on an emulator window at least 600dp wide; not evidence of physical foldable behavior", actual >= 600)
        matrix("zh", false, 1.5f, 600)
    }

    private fun checkHome(label: (Int) -> String, withProfiles: Boolean) {
        fun singleLine(text: String): Rect {
            val node = compose.onNodeWithText(text, useUnmergedTree = true).assertIsDisplayed()
            val bounds = node.fetchSemanticsNode().boundsInRoot
            node.performSemanticsAction(SemanticsActions.GetTextLayoutResult) { getLayout ->
                val layouts = mutableListOf<TextLayoutResult>()
                assertTrue(getLayout(layouts))
                val layout = layouts.single()
                assertEquals(1, layout.lineCount)
                assertEquals(text.length, layout.getLineEnd(0, visibleEnd = true))
                assertFalse(layout.isLineEllipsized(0))
                // Compare the complete line to the visible node. The semantics paragraph can
                // span the parent's available width even when the label wraps its content.
                val width = layout.getLineRight(0) - layout.getLineLeft(0)
                val height = layout.getLineBottom(0) - layout.getLineTop(0)
                assertTrue("Clipped $text ($width × $height in $bounds)",
                    width <= bounds.width + 1 && height <= bounds.height + 1)
            }
            return bounds
        }
        val appTitle = singleLine(label(R.string.app_name))
        val actions = listOfNotNull(R.string.reorder_devices.takeIf { withProfiles }, R.string.sync, R.string.settings)
        var actionEdge = appTitle.right
        for (action in actions) {
            val bounds = compose.onNodeWithContentDescription(label(action)).assertIsDisplayed()
                .assertHasClickAction().assertHeightIsAtLeast(48.dp).fetchSemanticsNode().boundsInRoot
            assertTrue("Header overlap with ${label(action)}", bounds.left >= actionEdge)
            actionEdge = bounds.right
        }
        val tabs = listOf("RDP" to "RDP", "SSH" to label(R.string.ssh_hosts_title),
            "VNC" to label(R.string.vnc_hosts), label(R.string.protocol_phone) to label(R.string.scrcpy_hosts_title))
        var right = 0f
        for ((title, description) in tabs) {
            val tab = compose.onNodeWithContentDescription(description)
                .assertIsDisplayed().assertHasClickAction().assertHeightIsAtLeast(48.dp)
            if (title == "RDP") tab.assertIsSelected() else tab.assertIsNotSelected()
            if (title == "VNC") tab.assert(hasTestTag("open_vnc"))
            val bounds = tab.fetchSemanticsNode().boundsInRoot
            assertTrue("Protocol order or overlap: $title", bounds.left >= right - 1)
            right = bounds.right
            val labelBounds = singleLine(title)
            assertTrue("Label outside protocol tab: $title", bounds.contains(labelBounds.center) &&
                labelBounds.left >= bounds.left && labelBounds.right <= bounds.right)
        }
    }

    private fun matrix(language: String, dark: Boolean, fontScale: Float, constrainedWidth: Int? = null,
                       homeMethod: String? = null) {
        val base = compose.activity
        val originalResourcesConfiguration = Configuration(base.resources.configuration)
        val config = Configuration(base.resources.configuration).apply {
            setLocale(Locale.forLanguageTag(language)); this.fontScale = fontScale
            uiMode = (uiMode and Configuration.UI_MODE_NIGHT_MASK.inv()) or if (dark) Configuration.UI_MODE_NIGHT_YES else Configuration.UI_MODE_NIGHT_NO
            constrainedWidth?.let { screenWidthDp = it }
        }
        val localized = base.createConfigurationContext(config)
        val label: (Int) -> String = { localized.getString(it) }
        val screen = mutableStateOf("profiles")
        val detailProfile = mutableStateOf(profile)
        val webDavCompletion = mutableLongStateOf(0)
        val syntheticInput = RdpInputDispatcher({ _, _, _, _ -> true }, { _, _, _ -> 1 }, { _, _, _ -> 1 }, { _, _, _ -> 1 })
        val syntheticSshHosts = listOf(
            SshProfileWire(id = "00000000-0000-0000-0000-000000000001", name = "greencloud-sg", host = "sg.example.test", port = 22, username = "root", group = "Prod", tags = emptyList(), icon = "", color = "", sortOrder = 0),
            SshProfileWire(id = "00000000-0000-0000-0000-000000000002", name = "tokyo-edge", host = "jp.example.test", port = 22, username = "ops", group = "Edge", tags = emptyList(), icon = "", color = "", sortOrder = 1),
            SshProfileWire(id = "00000000-0000-0000-0000-000000000003", name = "ubuntu-lab", host = "lab.example.test", port = 2222, username = "dev", group = "Lab", tags = emptyList(), icon = "", color = "", sortOrder = 2),
        )
        val syntheticTerminalPipe = PipedOutputStream()
        val syntheticTerminalSession = SshTerminalSession { _, _ ->
            val input = PipedInputStream(syntheticTerminalPipe, 16384)
            val motd = buildString {
                append("\u001b[1;32mWelcome to Ubuntu 24.04.2 LTS\u001b[0m (GNU/Linux 6.8.0-55-generic x86_64)\r\n")
                append("\u001b[36mSystem load:\u001b[0m 0.14   \u001b[36mMemory:\u001b[0m 28%   \u001b[36mDisk /:\u001b[0m 41.2% of 78.4GB\r\n\r\n")
                append("\u001b[1;32mroot@greencloud-sg\u001b[0m:\u001b[1;34m~/deployments\u001b[0m# ls -la\r\n")
                append("drwxr-xr-x  4 root root  4096 Dec 13 14:02 \u001b[1;34mnginx\u001b[0m\r\n")
                append("-rw-r--r--  1 root root  2480 Dec 13 13:55 \u001b[33mdocker-compose.yml\u001b[0m\r\n")
                append("-rwxr-xr-x  1 root root  1024 Dec 12 22:10 \u001b[1;32mdeploy.sh\u001b[0m\r\n\r\n")
                append("\u001b[1;32mroot@greencloud-sg\u001b[0m:\u001b[1;34m~/deployments\u001b[0m# ")
            }
            syntheticTerminalPipe.write(motd.toByteArray(Charsets.UTF_8))
            syntheticTerminalPipe.flush()
            PtyHandle(
                input = input,
                output = ByteArrayOutputStream(),
                resize = { _, _ -> },
                shutdown = { runCatching { syntheticTerminalPipe.close() } },
            )
        }
        val syntheticSftpActions = SftpActions(
            list = { path ->
                SftpListing(
                    path = path,
                    items = listOf(
                        SftpItem(".ssh", folder = true, link = false, byteSize = null, permissions = 0x1c0),
                        SftpItem("deployments", folder = true, link = false, byteSize = null, permissions = 0x1ed),
                        SftpItem("nginx", folder = true, link = false, byteSize = null, permissions = 0x1ed),
                        SftpItem("docker-compose.yml", folder = false, link = false, byteSize = 2480L, permissions = 0x1a4),
                        SftpItem("deploy.sh", folder = false, link = false, byteSize = 1024L, permissions = 0x1ed),
                        SftpItem("backup-2026.tar.gz", folder = false, link = false, byteSize = 14_680_064L, permissions = 0x1a0),
                    ),
                    limited = false,
                )
            },
            readText = { _, name -> "# Preview of $name\n" },
            writeText = { _, _, _ -> },
            download = { _, _, _ -> },
            upload = { _, _, _ -> },
            createFolder = { _, _ -> },
            rename = { _, _, _ -> },
            chmod = { _, _, _ -> },
            delete = { _, _ -> },
        )
        val syntheticScrcpyProfiles = listOf(
            ScrcpyProfile(
                id = "10000000-0000-0000-0000-000000000001",
                name = "Cloud Android · 云手机",
                connectionMode = ScrcpyConnectionMode.SSH_TUNNEL,
                adbHost = "127.0.0.1",
                adbPort = 5555,
                linkedSshProfileId = syntheticSshHosts[0].id,
                sshHost = "sg.example.test",
                sshPort = 22,
                sshUsername = "root",
                qualityPreset = ScrcpyQualityPreset.AUTO,
            ),
            ScrcpyProfile(
                id = "10000000-0000-0000-0000-000000000002",
                name = "Pixel Lab · 无线调试",
                connectionMode = ScrcpyConnectionMode.TCP,
                adbHost = "android-lab.example.test",
                adbPort = 5555,
                qualityPreset = ScrcpyQualityPreset.FAST_720P,
            ),
        )
        val syntheticScrcpyFiles = listOf(
            AdbDirEntry("Download", mode = 0x41ed, size = 4096L, mtimeSeconds = 1_765_600_000L),
            AdbDirEntry("DCIM", mode = 0x41ed, size = 4096L, mtimeSeconds = 1_765_590_000L),
            AdbDirEntry("rdpsync-v1.6.0-arm64.apk", mode = 0x81a4, size = 18_432_000L, mtimeSeconds = 1_765_610_000L),
            AdbDirEntry("demo-capture.mp4", mode = 0x81a4, size = 9_216_000L, mtimeSeconds = 1_765_605_000L),
        )
        var driveStops = 0
        var approved = 0
        var deleted = 0
        var saved = 0
        var webDavTests = 0
        var webDavSaves = 0
        val endpoint = requireNotNull(CertificateEndpoint.of(profile.id, profile.host, 3389, ""))
        val challenge = CertificateChallengeSnapshot(1, "a1".repeat(32), "CN=synthetic.example.test", "CN=Isolated UI fixture", endpoint.host, endpoint.port, endpoint.effectiveServerName, "untrusted")
        val firstTrust = requireNotNull(CertificateTrustPolicy.propose(endpoint, "ui-fixture", challenge, null))
        val changedTrust = requireNotNull(CertificateTrustPolicy.propose(endpoint, "ui-fixture", challenge.copy(reason = "changed"), "b2".repeat(32)))
        val prefix = "$language-${if (dark) "dark" else "light"}-${constrainedWidth ?: config.screenWidthDp}dp-${fontScale}x"
        activePrefix = prefix
        capturePlan = when {
            homeMethod != null -> setOf("profiles", "empty", "loading")
            constrainedWidth == 320 -> setOf("profiles", "editor-validation", "error", "save-busy-action", "settings-options", "session-menu-open", "session-menu-shortcuts", "locked", "drive-stop-confirmation", "plaintext-warning", "previous-fingerprint", "scrcpy-add", "scrcpy-edit", "scrcpy-detail")
            constrainedWidth == 600 -> setOf("profiles", "editor", "detail", "settings-options", "changed", "session-menu-open", "ssh-terminal", "sftp-browser", "scrcpy-list", "scrcpy-add", "scrcpy-edit", "scrcpy-detail", "scrcpy-session", "scrcpy-files")
            language == "en" && !dark -> setOf("profiles", "empty", "editor", "detail", "webdav", "plaintext-warning", "trust", "changed", "drive_off", "drive_requested", "drive_accepted", "drive_accepted_rw", "drive_unsupported", "drive_revoked", "delete-confirmation", "ssh-terminal", "sftp-browser", "scrcpy-list", "scrcpy-add", "scrcpy-edit", "scrcpy-detail", "scrcpy-session", "scrcpy-files")
            language == "en" -> setOf("profiles", "editor", "detail", "webdav", "changed", "settings", "session-menu-open", "ssh-terminal", "ssh-terminal-selection", "sftp-browser", "scrcpy-list", "scrcpy-add", "scrcpy-edit", "scrcpy-detail", "scrcpy-session", "scrcpy-files")
            !dark -> setOf("profiles", "empty", "editor", "detail", "webdav", "trust", "drive_accepted", "ssh-terminal", "sftp-browser", "scrcpy-list", "scrcpy-add", "scrcpy-edit", "scrcpy-detail", "scrcpy-session", "scrcpy-files")
            else -> setOf("profiles", "editor", "plaintext-warning", "webdav", "changed", "settings", "session-menu-open", "ssh-terminal", "ssh-terminal-selection", "sftp-browser", "scrcpy-list", "scrcpy-add", "scrcpy-edit", "scrcpy-detail", "scrcpy-session", "scrcpy-files")
        }
        val methodName = homeMethod ?: when {
            constrainedWidth == 320 -> "narrowLargeText"
            constrainedWidth == 600 -> "expandedWidth"
            language == "en" && !dark -> "englishLight"
            language == "en" -> "englishDark"
            !dark -> "chineseLight"
            else -> "chineseDark"
        }
        val report = JSONObject().put("method", methodName).put("started_at_epoch_ms", System.currentTimeMillis()).put("locale", language).put("dark", dark).put("font_scale", fontScale)
            .put("constrained_width_dp", constrainedWidth ?: JSONObject.NULL).put("device_width_dp", base.resources.configuration.screenWidthDp)
            .put("physical_foldable_test", false).put("synthetic_ui_only", true).put("credential_screenshots", false)
            .put("device_ui_mode", base.resources.configuration.uiMode).put("test_ui_mode", config.uiMode)
            .put("sdk", Build.VERSION.SDK_INT).put("build_fingerprint", Build.FINGERPRINT)
            .put("device_density_dpi", base.resources.displayMetrics.densityDpi)
            .put("source_commit", InstrumentationRegistry.getArguments().getString("sourceCommit") ?: "not supplied")
            .put("package", instrumentation.targetContext.packageName)
            .put("expected_files", JSONArray(capturePlan.sorted().map { "$prefix-$it.png" }))
        var originalBarAppearance: Pair<Boolean, Boolean>? = null
        var primaryFailure: Throwable? = null
        try {
            compose.runOnUiThread {
                val activityConfiguration = Configuration(originalResourcesConfiguration).apply {
                    setLocale(Locale.forLanguageTag(language))
                    this.fontScale = fontScale
                    uiMode = config.uiMode
                }
                @Suppress("DEPRECATION")
                base.resources.updateConfiguration(activityConfiguration, base.resources.displayMetrics)
                assertEquals(language, base.resources.configuration.locales[0].language)
                report.put("activity_locale", base.resources.configuration.locales[0].toLanguageTag())
                    .put("activity_font_scale", base.resources.configuration.fontScale)
                val bars = WindowInsetsControllerCompat(compose.activity.window, compose.activity.window.decorView)
                originalBarAppearance = bars.isAppearanceLightStatusBars to bars.isAppearanceLightNavigationBars
                bars.isAppearanceLightStatusBars = !dark
                bars.isAppearanceLightNavigationBars = !dark
                report.put("appearance_light_status_bars", bars.isAppearanceLightStatusBars)
                    .put("appearance_light_navigation_bars", bars.isAppearanceLightNavigationBars)
                compose.activity.setContent {
                    val actualDensity = LocalDensity.current.density
                    CompositionLocalProvider(LocalContext provides localized, LocalConfiguration provides config,
                        LocalDensity provides Density(actualDensity, fontScale),
                        LocalActivityResultRegistryOwner provides base) {
                        RdpSyncTheme(darkTheme = dark) {
                            val isTerminalScreen = screen.value == "ssh_terminal" || screen.value == "scrcpy_session"
                            Surface(
                                Modifier.fillMaxSize(),
                                color = when (screen.value) { "ssh_terminal" -> Color(0xFF0E1320); "scrcpy_session" -> Color(0xFF080C0E); else -> MaterialTheme.colorScheme.background },
                            ) {
                                Box(Modifier.fillMaxSize().testTag("product-ui-${screen.value}"), contentAlignment = Alignment.TopCenter) {
                                    Box(if (constrainedWidth == null || isTerminalScreen) Modifier.fillMaxSize() else Modifier.width(constrainedWidth.dp).fillMaxHeight()) {
                                        when (screen.value) {
                                            "profiles", "empty", "loading" -> DeviceListScreen(
                                                UiState(devices = if (screen.value == "profiles") listOf(profile, Device(id = 900082, name = "Lab / 实验室", host = "lab.example.test", username = "example", password = "").also { it.credentialUnavailable = true }) else emptyList(),
                                                    isLoading = screen.value == "loading", webDavSettingsLoaded = true), {}, {}, {}, { _, _, _ -> }, { _, _, _ -> }, {}, onSshHosts = {}, onVncHosts = {}, onScrcpyHosts = {})
                                            "detail" -> DeviceDetailScreen(detailProfile.value, {}, {}, {}, { deleted++ })
                                            "editor" -> DeviceEditScreen(null, { saved++ }, {})
                                            "saving" -> DeviceEditScreen(profile, { saved++ }, {}, isSaving = true)
                                            "error" -> DeviceEditScreen(profile, { saved++ }, {}, errorMessage = label(R.string.credential_locked_help))
                                            "settings" -> DisplaySettingsDialog(SessionDisplaySettings(), profile, "1280 × 720 · 60 fps", label(R.string.waiting_measurement), "", false,
                                                {}, {}, {}, {})
                                            "menu" -> Box(Modifier.fillMaxSize().safeDrawingPadding(), contentAlignment = Alignment.BottomEnd) {
                                                SessionFloatingControls(syntheticInput, true, false, false, true, {}, {}, {}, {}, {}, {})
                                            }
                                            "locked" -> DeviceEditScreen(profile.copy(credentialUnavailable = true), { saved++ }, {})
                                            "drive_off", "drive_requested", "drive_capable", "drive_accepted", "drive_accepted_rw", "drive_used", "drive_unsupported", "drive_rejected", "drive_revoked", "drive_transport_unavailable", "drive_protocol_failed", "drive_unknown" -> {
                                                val status = SharedDriveStatus.valueOf(screen.value.removePrefix("drive_").removeSuffix("_rw").uppercase(Locale.ROOT))
                                                SharedDriveStatusDialog(SharedDriveState(generation = if (status == SharedDriveStatus.OFF || status == SharedDriveStatus.UNKNOWN) 0 else 5,
                                                    mode = if (status == SharedDriveStatus.OFF || status == SharedDriveStatus.UNKNOWN) SharedDriveMode.OFF else if (screen.value.endsWith("_rw")) SharedDriveMode.READ_WRITE else SharedDriveMode.READ_ONLY, status = status),
                                                    {}, { driveStops++ }, {}, {})
                                            }
                                            "webdav", "webdav_busy" -> WebDavSettingsDialog("https://example.test/dav/", "example", "", false, resultMessage = if (webDavCompletion.longValue > 0) label(R.string.status_connected) else null, onDismiss = {}, onSave = { _, _, _ -> webDavSaves++ }, onTest = { _, _, _ -> webDavTests++ }, isTesting = screen.value == "webdav_busy", completionId = webDavCompletion.longValue)
                                            "sync" -> SyncModeDialog(SyncDirection.UPLOAD, {}, {})
                                            "ssh_sync" -> ProfileSyncDialog(SyncDirection.MERGE, true, {}, {})
                                            "trust", "changed" -> CertificateTrustDialog(if (screen.value == "trust") firstTrust else changedTrust, false, "", {}, { approved++ })
                                            "ssh_terminal" -> SshTerminalPreview(
                                                session = syntheticTerminalSession,
                                                hostLabel = syntheticSshHosts[0].name,
                                                endpoint = "root@sg.example.test:22",
                                                activeHostId = syntheticSshHosts[0].id,
                                                savedHosts = syntheticSshHosts,
                                                onSwitchHost = {},
                                                onOpenSftp = {},
                                                onReconnect = {},
                                                onAddHost = {},
                                                onBack = {},
                                            )
                                            "sftp_browser" -> SftpDirectoryBrowser(
                                                host = syntheticSshHosts[0],
                                                actions = syntheticSftpActions,
                                                initialPath = SftpPath.Root,
                                                onPinRequired = { _, _ -> },
                                                onCredentialRequired = {},
                                                onClose = {},
                                            )
                                            "scrcpy_list" -> ScrcpyListScreen(
                                                profiles = syntheticScrcpyProfiles,
                                                usbDeviceCount = 1,
                                                onBack = {},
                                                onAddDevice = {},
                                                onOpenDevice = {},
                                                onEditDevice = {},
                                                onOpenSync = {},
                                                onOpenWirelessPair = {},
                                            )
                                            "scrcpy_add" -> ScrcpyEditScreen(
                                                initial = null,
                                                sshHosts = syntheticSshHosts,
                                                onBack = {},
                                                onSave = { _, _ -> },
                                            )
                                            "scrcpy_edit" -> ScrcpyEditScreen(
                                                initial = syntheticScrcpyProfiles[0],
                                                sshHosts = syntheticSshHosts,
                                                onBack = {},
                                                onSave = { _, _ -> },
                                                onDelete = {},
                                            )
                                            "scrcpy_detail" -> ScrcpyDetailScreen(
                                                profile = syntheticScrcpyProfiles[0],
                                                onBack = {},
                                                onEdit = {},
                                                onConnect = {},
                                                onUpdateProfile = {},
                                            )
                                            "scrcpy_session" -> ScrcpySessionPreviewScreen(
                                                deviceName = syntheticScrcpyProfiles[0].name,
                                                hudExpanded = true,
                                                showStats = true,
                                                isRecording = true,
                                            )
                                            "scrcpy_files" -> ScrcpyFileManagerContent(
                                                currentPath = "/sdcard",
                                                entries = syntheticScrcpyFiles,
                                                modifier = Modifier.fillMaxSize().safeDrawingPadding().padding(16.dp),
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            fun expectedState(name: String): SemanticsMatcher {
                val resource = when (name) {
                    "empty" -> R.string.empty_title
                    "loading" -> R.string.loading_profiles
                    "detail" -> R.string.connection_title
                    "editor" -> R.string.add_device
                    "saving" -> R.string.saving
                    "error", "locked" -> R.string.credential_locked_help
                    "settings" -> R.string.display_network
                    "drive_off" -> R.string.drive_status_off
                    "drive_requested" -> R.string.drive_status_requested
                    "drive_capable" -> R.string.drive_status_capable
                    "drive_accepted", "drive_accepted_rw" -> R.string.drive_status_accepted
                    "drive_used" -> R.string.drive_status_used
                    "drive_unsupported" -> R.string.drive_status_unsupported
                    "drive_rejected" -> R.string.drive_status_rejected
                    "drive_revoked" -> R.string.drive_status_revoked
                    "drive_transport_unavailable" -> R.string.drive_status_transport
                    "drive_protocol_failed" -> R.string.drive_status_failed
                    "drive_unknown" -> R.string.drive_status_unknown
                    "webdav" -> R.string.webdav_title
                    "webdav_busy" -> R.string.testing_connection
                    "sync", "ssh_sync" -> R.string.sync_file_title
                    "trust" -> R.string.certificate_confirm
                    "changed" -> R.string.certificate_changed
                    else -> null
                }
                return when (name) {
                    "profiles" -> hasText(profile.name)
                    "menu" -> hasContentDescription(label(R.string.session_menu))
                    "ssh_terminal" -> hasTestTag("ssh_select_toggle")
                    "sftp_browser" -> hasText("docker-compose.yml")
                    "scrcpy_list" -> hasText(syntheticScrcpyProfiles[0].name)
                    "scrcpy_add" -> hasText(label(R.string.scrcpy_new_device))
                    "scrcpy_edit" -> hasText(label(R.string.scrcpy_edit_device))
                    "scrcpy_detail" -> hasText(label(R.string.scrcpy_card_av_control))
                    "scrcpy_session" -> hasText(label(R.string.scrcpy_hud_files))
                    "scrcpy_files" -> hasText("rdpsync-v1.6.0-arm64.apk")
                    else -> hasText(label(requireNotNull(resource) { name }))
                }
            }
            fun show(name: String, capture: Boolean = true) {
                compose.runOnIdle { screen.value = name }
                activeStateTag = "product-ui-$name"
                val expected = expectedState(name)
                compose.waitUntil(5_000) {
                    compose.onAllNodesWithTag(activeStateTag, useUnmergedTree = true).fetchSemanticsNodes().size == 1 &&
                        compose.onAllNodes(expected, useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty()
                }
                compose.waitForIdle()
                if (capture) screenshot("$prefix-$name")
            }
            fun addAction(): SemanticsNodeInteraction = compose.onNode(
                hasClickAction() and hasAnyDescendant(hasText(label(R.string.add_device))), useUnmergedTree = true)
            fun completeEvidence() {
                assertEquals("Every planned image must be captured exactly once", capturePlan.map { "$prefix-$it.png" }.toSet(), capturedFiles.map { it.getString("filename") }.toSet())
                assertEquals("No duplicate evidence files", capturePlan.size, capturedFiles.size)
                report.put("success", true)
            }
            show("profiles")
            checkHome(label, withProfiles = true)
            addAction().assertIsDisplayed().assertIsEnabled().assertHasClickAction().assertHeightIsAtLeast(48.dp)
            report.put("initial_merged_semantics", compose.onRoot().printToString().take(32768))
            show("empty")
            checkHome(label, withProfiles = false)
            addAction().performScrollTo().assertIsDisplayed().assertIsEnabled().assertHasClickAction().assertHeightIsAtLeast(48.dp)
            show("loading")
            checkHome(label, withProfiles = false)
            compose.onNodeWithText(label(R.string.loading_profiles)).assertExists()
            if (homeMethod != null) {
                completeEvidence()
                return
            }
            show("detail")
            compose.onNodeWithText(label(R.string.connection_info)).assertDoesNotExist()
            compose.onNodeWithText(label(R.string.experience_section_title)).performScrollTo().assertIsDisplayed()
            compose.onNodeWithText(label(R.string.phone_storage_share_title)).performScrollTo().assertIsDisplayed()
            compose.onNodeWithText(label(R.string.clipboard_sync_title)).performScrollTo().assertIsDisplayed()
            compose.onNodeWithText(label(R.string.remote_audio_local)).performScrollTo().assertIsDisplayed()
            compose.onNodeWithText(label(R.string.delete_confirm)).performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.delete_title)).assertIsDisplayed()
            screenshot("$prefix-delete-confirmation")
            compose.onNodeWithText(label(R.string.cancel)).performClick()
            assertEquals("Cancel must not delete a saved profile", 0, deleted)
            compose.runOnIdle { detailProfile.value = detailProfile.value.copy(credentialUnavailable = true) }
            compose.onNodeWithText(label(R.string.phone_storage_share_title)).assertDoesNotExist()
            compose.runOnIdle { detailProfile.value = profile }
            show("editor")
            compose.onNodeWithText(label(R.string.save_connection)).performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.validation_required)).performScrollTo().assertIsDisplayed()
            assertEquals("Invalid fields must not save", 0, saved)
            screenshot("$prefix-editor-validation")
            show("error")
            compose.onNodeWithText(label(R.string.credential_locked_help)).assertExists()
            show("saving")
            compose.onNodeWithText(label(R.string.saving)).performScrollTo().assertIsNotEnabled()
            screenshot("$prefix-save-busy-action")
            show("settings")
            compose.onNodeWithText(label(R.string.done)).assertIsDisplayed()
            compose.onNodeWithText(label(R.string.adaptive_quality)).performScrollTo().assertExists()
            screenshot("$prefix-settings-options")
            show("menu")
            compose.onNodeWithContentDescription(label(R.string.session_menu)).assertHeightIsAtLeast(48.dp).performClick()
            compose.onNodeWithText(label(R.string.toggle_keyboard)).assertIsDisplayed()
            screenshot("$prefix-session-menu-open")
            compose.onNodeWithText("Ctrl+Alt+Del").performScrollTo().assertIsDisplayed()
            screenshot("$prefix-session-menu-shortcuts")
            show("locked")
            compose.onNodeWithText(label(R.string.save_connection)).performScrollTo().assertIsNotEnabled()
            mapOf("off" to R.string.drive_status_off, "requested" to R.string.drive_status_requested, "capable" to R.string.drive_status_capable,
                "accepted" to R.string.drive_status_accepted, "used" to R.string.drive_status_used, "unsupported" to R.string.drive_status_unsupported,
                "rejected" to R.string.drive_status_rejected, "revoked" to R.string.drive_status_revoked, "transport_unavailable" to R.string.drive_status_transport,
                "protocol_failed" to R.string.drive_status_failed, "unknown" to R.string.drive_status_unknown).forEach { (name, resource) ->
                show("drive_$name")
                compose.onNodeWithText(label(resource)).assertExists()
                if (name in setOf("requested", "capable")) compose.onNodeWithText(label(R.string.drive_status_accepted)).assertDoesNotExist()
            }
            show("drive_accepted_rw")
            compose.onNodeWithText(label(R.string.drive_mode_rw)).assertExists()
            show("drive_accepted", capture = false)
            compose.onNodeWithText(label(R.string.stop_sharing)).performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.drive_stop_title)).assertIsDisplayed()
            screenshot("$prefix-drive-stop-confirmation")
            compose.onNodeWithText(label(R.string.cancel)).performClick()
            assertEquals("Canceling revoke confirmation must keep the grant unchanged", 0, driveStops)
            show("webdav")
            compose.onNodeWithContentDescription(label(R.string.show_password)).assertHasClickAction().performClick()
            compose.onNodeWithContentDescription(label(R.string.hide_password)).assertExists()
            val secret = compose.onNodeWithTag("webdav-password")
            fun replaceField(tag: String, text: String) {
                compose.onNodeWithTag(tag).performSemanticsAction(SemanticsActions.SetText) {
                    assertTrue(it(androidx.compose.ui.text.AnnotatedString(text)))
                }
                compose.waitForIdle()
            }
            fun passwordLength() = secret.fetchSemanticsNode().config[SemanticsProperties.EditableText].length
            replaceField("webdav-password", "sample")
            assertEquals(6, passwordLength())
            replaceField("webdav-url", "https://changed.example.test/dav/")
            assertEquals("Changing servers must clear the old login", 0, passwordLength())
            compose.onNodeWithContentDescription(label(R.string.show_password)).assertExists()
            replaceField("webdav-password", "sample")
            assertEquals(6, passwordLength())
            replaceField("webdav-username", "second-user")
            assertEquals("Changing usernames must clear the old login", 0, passwordLength())
            val testAction = requireNotNull(compose.onNodeWithText(label(R.string.test_connection)).performScrollTo().fetchSemanticsNode().config[SemanticsActions.OnClick].action)
            val saveAction = requireNotNull(compose.onNodeWithText(label(R.string.save)).fetchSemanticsNode().config[SemanticsActions.OnClick].action)
            compose.runOnUiThread { assertTrue(testAction()); assertTrue(testAction()); assertTrue(saveAction()) }
            assertEquals("Same-frame repeated callback starts only one test", 1, webDavTests)
            assertEquals("Stale Save callback cannot save during connection test", 0, webDavSaves)
            compose.runOnIdle { webDavCompletion.longValue = 1 }; compose.waitForIdle()
            compose.onNodeWithText(label(R.string.test_connection)).performScrollTo().assertIsEnabled().performClick()
            assertEquals(2, webDavTests)
            compose.runOnIdle { webDavCompletion.longValue = 2 }; compose.waitForIdle()
            compose.onNodeWithText(label(R.string.test_connection)).performScrollTo().assertIsEnabled()
            val completedSave = requireNotNull(compose.onNodeWithText(label(R.string.save)).fetchSemanticsNode().config[SemanticsActions.OnClick].action)
            compose.runOnUiThread { assertTrue(completedSave()); assertTrue(completedSave()) }
            assertEquals("Same-frame Save callback submits only once", 1, webDavSaves)
            show("webdav_busy")
            compose.onNodeWithText(label(R.string.testing_connection)).assertIsNotEnabled()
            compose.onNodeWithText(label(R.string.save)).assertIsNotEnabled()
            compose.onNodeWithText(label(R.string.close)).assertIsEnabled()
            show("sync")
            compose.onNodeWithText(label(R.string.sync_legacy)).performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.sync_plaintext_confirm)).assertIsDisplayed()
            screenshot("$prefix-plaintext-warning")
            show("ssh_sync", capture = false)
            compose.onNodeWithText(label(R.string.ssh_dav_profile_info)).assertExists()
            compose.onNodeWithText(label(R.string.ssh_dav_password_file)).assertDoesNotExist()
            val includeLogin = compose.onNodeWithText(label(R.string.ssh_dav_passwords))
            includeLogin.performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.ssh_dav_profile_info)).assertDoesNotExist()
            compose.onNodeWithText(label(R.string.ssh_dav_password_file)).assertExists()
            compose.onNodeWithText(label(R.string.ssh_dav_password_warning)).assertExists()
            compose.onNodeWithText(label(R.string.sync_plaintext_confirm)).assertIsDisplayed()
            includeLogin.performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.ssh_dav_profile_info)).assertExists()
            compose.onNodeWithText(label(R.string.ssh_dav_password_warning)).assertDoesNotExist()
            show("trust")
            compose.onNodeWithText(label(R.string.fingerprint_save)).assertIsNotEnabled()
            compose.onNodeWithText(label(R.string.fingerprint_verified)).performScrollTo().performClick()
            compose.onNodeWithText(label(R.string.fingerprint_save)).assertIsEnabled()
            assertEquals("Showing and checking the certificate must not itself approve it", 0, approved)
            show("changed")
            compose.onNodeWithText(label(R.string.fingerprint_replace)).assertIsNotEnabled()
            compose.onNodeWithText(label(R.string.fingerprint_previous)).performScrollTo().assertIsDisplayed()
            screenshot("$prefix-previous-fingerprint")
            if ("ssh-terminal" in capturePlan || "ssh-terminal-selection" in capturePlan) {
                show("ssh_terminal", capture = false)
                compose.waitUntil(5_000) {
                    syntheticTerminalSession.status.value == SshTerminalSession.Status.CONNECTED &&
                        syntheticTerminalSession.frame.value.allText().contains("root@greencloud-sg")
                }
                compose.waitForIdle()
                screenshot("$prefix-ssh-terminal")
                if ("ssh-terminal-selection" in capturePlan) {
                    compose.onNodeWithTag("ssh_select_toggle").performClick()
                    compose.waitUntil(3_000) {
                        compose.onAllNodesWithTag("ssh_selection_bar", useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty()
                    }
                    compose.waitForIdle()
                    screenshot("$prefix-ssh-terminal-selection")
                }
            }
            if ("sftp-browser" in capturePlan) {
                show("sftp_browser", capture = false)
                compose.onNodeWithText("docker-compose.yml").assertIsDisplayed()
                compose.onAllNodesWithText("0755", substring = true).onFirst().assertExists()
                screenshot("$prefix-sftp-browser")
            }
            if ("scrcpy-list" in capturePlan) {
                show("scrcpy_list", capture = false)
                compose.onNodeWithText(syntheticScrcpyProfiles[0].name).assertIsDisplayed()
                screenshot("$prefix-scrcpy-list")
            }
            if ("scrcpy-add" in capturePlan) {
                show("scrcpy_add", capture = false)
                compose.onNodeWithText(label(R.string.scrcpy_new_device)).assertIsDisplayed()
                compose.onNodeWithText(label(R.string.scrcpy_save)).assertIsDisplayed()
                screenshot("$prefix-scrcpy-add")
            }
            if ("scrcpy-edit" in capturePlan) {
                show("scrcpy_edit", capture = false)
                compose.onNodeWithText(label(R.string.scrcpy_edit_device)).assertIsDisplayed()
                compose.onNodeWithText(label(R.string.scrcpy_save)).assertIsDisplayed()
                screenshot("$prefix-scrcpy-edit")
            }
            if ("scrcpy-detail" in capturePlan) {
                show("scrcpy_detail", capture = false)
                compose.onNodeWithText(label(R.string.scrcpy_card_av_control)).assertIsDisplayed()
                screenshot("$prefix-scrcpy-detail")
            }
            if ("scrcpy-session" in capturePlan) {
                show("scrcpy_session", capture = false)
                compose.onNodeWithText(label(R.string.scrcpy_hud_files)).assertIsDisplayed()
                screenshot("$prefix-scrcpy-session")
            }
            if ("scrcpy-files" in capturePlan) {
                show("scrcpy_files", capture = false)
                compose.onNodeWithText("rdpsync-v1.6.0-arm64.apk").assertIsDisplayed()
                screenshot("$prefix-scrcpy-files")
            }
            completeEvidence()
        } catch (failure: Throwable) {
            primaryFailure = failure
            report.put("success", false).put("failure", failure.stackTraceToString())
            runCatching {
                val roots = compose.onAllNodes(isRoot(), useUnmergedTree = true)
                val count = roots.fetchSemanticsNodes().size
                report.put("failure_semantics", JSONArray((0 until minOf(count, 3)).map { roots[it].printToString().take(32768) }))
            }
            throw failure
        } finally {
            var cleanupFailure: Throwable? = null
            try {
                syntheticInput.shutdown()
                syntheticTerminalSession.close()
                if (primaryFailure != null) runCatching { screenshot("$prefix-failure", force = true) }
                report.put("captured_files", JSONArray(capturedFiles))
                File(evidence, "$prefix.json").writeText(report.toString(2))
                require(evidence.absolutePath.matches(Regex("[A-Za-z0-9_./-]+")))
                shell("mkdir -p /sdcard/Download/rdpsync-product-ui")
                shell("cp -R ${evidence.absolutePath}/. /sdcard/Download/rdpsync-product-ui/")
                val exported = shell("cat /sdcard/Download/rdpsync-product-ui/$prefix.json")
                assertEquals("UI evidence must survive test APK uninstall", report.toString(2), exported)
            } catch (failure: Throwable) {
                cleanupFailure = failure
                if (primaryFailure != null) primaryFailure.addSuppressed(failure) else throw failure
            } finally {
                try {
                    compose.runOnUiThread {
                        var restoreFailure: Throwable? = null
                        try {
                            @Suppress("DEPRECATION")
                            base.resources.updateConfiguration(originalResourcesConfiguration, base.resources.displayMetrics)
                            val restored = base.resources.configuration
                            assertEquals("Restore Activity locale", originalResourcesConfiguration.locales, restored.locales)
                            assertEquals("Restore Activity font scale", originalResourcesConfiguration.fontScale, restored.fontScale, 0f)
                            assertEquals("Restore Activity UI mode", originalResourcesConfiguration.uiMode, restored.uiMode)
                        } catch (failure: Throwable) {
                            restoreFailure = failure
                        }
                        try {
                            originalBarAppearance?.let { (status, navigation) ->
                                WindowInsetsControllerCompat(compose.activity.window, compose.activity.window.decorView).apply {
                                    isAppearanceLightStatusBars = status
                                    isAppearanceLightNavigationBars = navigation
                                    assertEquals("Restore status bar appearance", status, isAppearanceLightStatusBars)
                                    assertEquals("Restore navigation bar appearance", navigation, isAppearanceLightNavigationBars)
                                }
                            }
                        } catch (failure: Throwable) {
                            val previous = restoreFailure
                            if (previous != null) previous.addSuppressed(failure) else restoreFailure = failure
                        }
                        restoreFailure?.let { throw it }
                    }
                } catch (failure: Throwable) {
                    val previous = primaryFailure ?: cleanupFailure
                    if (previous != null) previous.addSuppressed(failure) else throw failure
                }
            }
        }
    }

    private fun shell(command: String): String = ParcelFileDescriptor.AutoCloseInputStream(
        instrumentation.uiAutomation.executeShellCommand(command)).bufferedReader().use { it.readText() }

    private fun screenshot(name: String, force: Boolean = false) {
        if (!force && name.removePrefix("$activePrefix-") !in capturePlan) return
        compose.waitForIdle()
        require(name.startsWith("$activePrefix-") && name.matches(Regex("[A-Za-z0-9_.-]+")))
        check(capturedFiles.size < 64) { "Finite UI evidence frame budget exceeded" }
        val drawingWasEnabled = HardwareRendererCompat.isDrawingEnabled()
        var barriers = 0
        val bitmap = try {
            HardwareRendererCompat.setDrawingEnabled(true)
            if (!force) {
                compose.onNodeWithTag(activeStateTag, useUnmergedTree = true).assertIsDisplayed()
                    .captureToImage().asAndroidBitmap().recycle()
                barriers++
                for (kind in listOf(isDialog(), isPopup())) {
                    val windows = compose.onAllNodes(kind, useUnmergedTree = true)
                    val count = windows.fetchSemanticsNodes().size
                    check(count <= 2) { "Unexpected number of fixture windows" }
                    for (index in 0 until count) { windows[index].captureToImage().asAndroidBitmap().recycle(); barriers++ }
                }
            }
            requireNotNull(instrumentation.uiAutomation.takeScreenshot())
        } finally { HardwareRendererCompat.setDrawingEnabled(drawingWasEnabled) }
        val file = File(evidence, "$name.png")
        try {
            file.outputStream().use { check(bitmap.compress(Bitmap.CompressFormat.PNG, 100, it)) }
            check(file.length() > 0)
            val digest = MessageDigest.getInstance("SHA-256")
            file.inputStream().use { input ->
                val buffer = ByteArray(65536)
                while (true) { val count = input.read(buffer); if (count < 0) break; digest.update(buffer, 0, count) }
            }
            capturedFiles += JSONObject().put("filename", file.name).put("draw_barriers", barriers).put("active_state_tag", activeStateTag).put("captured_at_epoch_ms", System.currentTimeMillis()).put("sha256", digest.digest().joinToString("") { "%02x".format(it) })
        } finally { bitmap.recycle() }
    }
}
