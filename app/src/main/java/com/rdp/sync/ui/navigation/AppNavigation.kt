package com.rdp.sync.ui.navigation

import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.navigation.NavBackStackEntry
import androidx.navigation.NavController
import androidx.navigation.compose.NavHost
import androidx.navigation.compose.composable
import androidx.navigation.compose.rememberNavController
import androidx.navigation.navArgument
import com.rdp.sync.network.SharedDriveMode
import com.rdp.sync.security.CertificateEndpoint
import com.rdp.sync.storage.PhoneStorageAccess
import com.rdp.sync.ui.screens.DeviceDetailScreen
import com.rdp.sync.ui.screens.DeviceEditScreen
import com.rdp.sync.ui.screens.DeviceListScreen
import com.rdp.sync.ui.screens.RdpConnectionScreen
import com.rdp.sync.ui.screens.SshProfilesScreen
import com.rdp.sync.ui.screens.WebDavSettingsDialog
import com.rdp.sync.ui.scrcpy.ScrcpyDetailRoute
import com.rdp.sync.ui.scrcpy.ScrcpyEditRoute
import com.rdp.sync.ui.scrcpy.ScrcpyListRoute
import com.rdp.sync.ui.scrcpy.ScrcpySessionRoute
import com.rdp.sync.ui.vnc.*
import com.rdp.sync.security.WebDavSettings
import com.rdp.sync.viewmodel.DeviceViewModel

// An outgoing toolbar can still receive taps during the exit animation. Only the
// entry that owns the callback may pop itself, and never the last screen.
private fun NavController.popFrom(source: NavBackStackEntry): Boolean =
    currentBackStackEntry === source && previousBackStackEntry != null && popBackStack()

@Composable
fun AppNavigation() {
    val context = LocalContext.current
    val navController = rememberNavController()
    val viewModel: DeviceViewModel = viewModel()
    val uiState by viewModel.uiState.collectAsState()
    // Deliberately not rememberSaveable/SavedStateHandle: process restoration cannot restore a drive grant.
    var sharedDriveGrant by remember { mutableStateOf<Pair<CertificateEndpoint, SharedDriveMode>?>(null) }

    NavHost(
        navController = navController,
        startDestination = "device_list"
    ) {
        composable("device_list") {
            DeviceListScreen(
                uiState = uiState,
                onAddDevice = { navController.navigate("device_edit") },
                onDeviceClick = { deviceId -> navController.navigate("device_detail/$deviceId") },
                onSync = { direction -> viewModel.syncWebdav(direction) },
                onSaveWebDavSettings = { url, username, password -> viewModel.saveWebDavSettings(url, username, password) },
                onTestWebDavSettings = { url, username, password -> viewModel.testWebDavSettings(url, username, password) },
                onMessageShown = { viewModel.clearTransientMessages() },
                onMoveDevice = { deviceId, delta -> viewModel.moveDevice(deviceId, delta) },
                onPinDeviceTop = { deviceId -> viewModel.pinDeviceToTop(deviceId) },
                onSshHosts = { navController.navigate("ssh_profiles") { launchSingleTop = true } },
                onVncHosts = { navController.navigate("vnc_list") { launchSingleTop = true } },
                onScrcpyHosts = { navController.navigate("scrcpy_list") { launchSingleTop = true } }
            )
        }

        composable("vnc_list") { entry ->
            var showSettings by remember { mutableStateOf(false) }
            VncListScreen(
                settings = WebDavSettings(uiState.webDavUrl, uiState.webDavUsername, uiState.webDavPassword, uiState.webDavCredentialUnavailable),
                onSettings = { showSettings = true },
                onBack = { navController.popFrom(entry) },
                navigate = { route -> navController.navigate(route) { launchSingleTop = true } },
            )
            if (showSettings) WebDavSettingsDialog(
                uiState.webDavUrl, uiState.webDavUsername, uiState.webDavPassword,
                uiState.webDavCredentialUnavailable, uiState.error ?: uiState.message, uiState.error != null,
                onDismiss = { showSettings = false; viewModel.clearTransientMessages() },
                onSave = { url, username, password ->
                    viewModel.saveWebDavSettings(url, username, password)
                    showSettings = false
                },
                onTest = { url, username, password -> viewModel.testWebDavSettings(url, username, password) },
                isTesting = uiState.isSyncing, completionId = uiState.webDavTestCompletion,
            )
        }
        composable("vnc_edit") { entry ->
            VncEditScreen(null) { navController.popFrom(entry) }
        }
        composable("vnc_edit/{profileId}") { entry ->
            VncEditScreen(entry.arguments?.getString("profileId")) { navController.popFrom(entry) }
        }
        composable("vnc_detail/{profileId}") { entry ->
            val id = entry.arguments?.getString("profileId").orEmpty()
            VncDetailScreen(id, onBack = { navController.popFrom(entry) },
                onEdit = { navController.navigate("vnc_edit/$id") { launchSingleTop = true } },
                onConnect = { navController.navigate("vnc_session/$id") { launchSingleTop = true } })
        }
        composable("vnc_session/{profileId}") { entry ->
            VncSessionScreen(entry.arguments?.getString("profileId").orEmpty()) { navController.popFrom(entry) }
        }

        composable("scrcpy_list") { backStackEntry ->
            ScrcpyListRoute(
                onBack = { navController.popFrom(backStackEntry) },
                onAddDevice = { navController.navigate("scrcpy_edit") { launchSingleTop = true } },
                onOpenDevice = { id -> navController.navigate("scrcpy_detail/$id") { launchSingleTop = true } },
                onEditDevice = { id -> navController.navigate("scrcpy_edit/$id") { launchSingleTop = true } },
            )
        }

        composable("scrcpy_edit") { backStackEntry ->
            ScrcpyEditRoute(
                profileId = null,
                onBack = { navController.popFrom(backStackEntry) },
                onSaved = { navController.popFrom(backStackEntry) },
                onDeleted = { navController.popFrom(backStackEntry) },
            )
        }

        composable(
            route = "scrcpy_edit/{profileId}",
            arguments = listOf(navArgument("profileId") { defaultValue = "" })
        ) { backStackEntry ->
            val profileId = backStackEntry.arguments?.getString("profileId").orEmpty()
            ScrcpyEditRoute(
                profileId = profileId.ifBlank { null },
                onBack = { navController.popFrom(backStackEntry) },
                onSaved = { navController.popFrom(backStackEntry) },
                onDeleted = {
                    if (navController.popFrom(backStackEntry)) {
                        navController.popBackStack("scrcpy_list", inclusive = false)
                    }
                },
            )
        }

        composable(
            route = "scrcpy_detail/{profileId}",
            arguments = listOf(navArgument("profileId") { defaultValue = "" })
        ) { backStackEntry ->
            val profileId = backStackEntry.arguments?.getString("profileId").orEmpty()
            if (profileId.isNotBlank()) {
                ScrcpyDetailRoute(
                    profileId = profileId,
                    onBack = { navController.popFrom(backStackEntry) },
                    onEdit = { navController.navigate("scrcpy_edit/$profileId") { launchSingleTop = true } },
                    onConnect = { navController.navigate("scrcpy_session/$profileId") { launchSingleTop = true } },
                )
            }
        }

        composable(
            route = "scrcpy_session/{profileId}",
            arguments = listOf(navArgument("profileId") { defaultValue = "" })
        ) { backStackEntry ->
            val profileId = backStackEntry.arguments?.getString("profileId").orEmpty()
            if (profileId.isNotBlank()) {
                ScrcpySessionRoute(
                    profileId = profileId,
                    onExit = { navController.popFrom(backStackEntry) },
                )
            }
        }

        composable("ssh_profiles") { backStackEntry ->
            var showSettings by remember { mutableStateOf(false) }
            SshProfilesScreen(
                onBack = { navController.popFrom(backStackEntry) },
                davTarget = viewModel.sshDavTargetFor(uiState),
                onSettings = { showSettings = true },
                onSync = viewModel::syncSshProfiles,
            )
            if (showSettings) WebDavSettingsDialog(
                uiState.webDavUrl, uiState.webDavUsername, uiState.webDavPassword,
                uiState.webDavCredentialUnavailable, uiState.error ?: uiState.message, uiState.error != null,
                onDismiss = { showSettings = false; viewModel.clearTransientMessages() },
                onSave = { url, username, password ->
                    viewModel.saveWebDavSettings(url, username, password)
                    showSettings = false
                },
                onTest = { url, username, password -> viewModel.testWebDavSettings(url, username, password) },
                isTesting = uiState.isSyncing, completionId = uiState.webDavTestCompletion,
            )
        }

        composable("device_edit") { backStackEntry ->
            DeviceEditScreen(
                device = null,
                errorMessage = uiState.error,
                isSaving = uiState.isSaving,
                onSave = { device ->
                    viewModel.addDevice(
                        name = device.name,
                        host = device.host,
                        port = device.port,
                        username = device.username,
                        password = device.password,
                        domain = device.domain,
                        rdpServerName = device.rdpServerName,
                        width = device.width,
                        height = device.height,
                        adminSession = device.adminSession,
                        onSaved = { navController.popFrom(backStackEntry) }
                    )
                },
                onCancel = { navController.popFrom(backStackEntry) }
            )
        }

        composable(
            route = "device_edit/{deviceId}",
            arguments = listOf(navArgument("deviceId") { defaultValue = 0L })
        ) { backStackEntry ->
            val deviceId = backStackEntry.arguments?.getLong("deviceId") ?: 0L
            val device = uiState.devices.find { it.id == deviceId }
            if (device != null) {
                DeviceEditScreen(
                    device = device,
                    errorMessage = uiState.error,
                    isSaving = uiState.isSaving,
                    onSave = { updatedDevice ->
                        viewModel.updateDevice(updatedDevice, onSaved = { navController.popFrom(backStackEntry) })
                    },
                    onCancel = { navController.popFrom(backStackEntry) }
                )
            }
        }

        composable(
            route = "device_detail/{deviceId}",
            arguments = listOf(navArgument("deviceId") { defaultValue = 0L })
        ) { backStackEntry ->
            val deviceId = backStackEntry.arguments?.getLong("deviceId") ?: 0L
            val device = uiState.devices.find { it.id == deviceId }
            if (device != null) {
                DeviceDetailScreen(
                    device = device,
                    onBack = { navController.popFrom(backStackEntry) },
                    onEdit = { navController.navigate("device_edit/${device.id}") },
                    onConnect = {
                        val endpoint = CertificateEndpoint.of(device.id, device.host, device.port, device.rdpServerName)
                        sharedDriveGrant = if (endpoint != null && PhoneStorageAccess.shouldMountOnConnect(context)) {
                            endpoint to SharedDriveMode.READ_WRITE
                        } else {
                            null
                        }
                        navController.navigate("rdp_connection/${device.id}")
                    },
                    onDelete = {
                        if (navController.popFrom(backStackEntry)) viewModel.deleteDevice(device)
                    }
                )
            }
        }

        composable(
            route = "rdp_connection/{deviceId}",
            arguments = listOf(navArgument("deviceId") { defaultValue = 0L })
        ) { backStackEntry ->
            val deviceId = backStackEntry.arguments?.getLong("deviceId") ?: 0L
            val device = uiState.devices.find { it.id == deviceId }
            if (device != null) {
                val endpoint = CertificateEndpoint.of(device.id, device.host, device.port, device.rdpServerName)
                val initialMode = sharedDriveGrant?.takeIf { it.first == endpoint }?.second
                    ?: if (endpoint != null && PhoneStorageAccess.shouldMountOnConnect(context)) {
                        SharedDriveMode.READ_WRITE
                    } else {
                        SharedDriveMode.OFF
                    }
                RdpConnectionScreen(
                    device = device,
                    initialSharedDriveMode = initialMode,
                    onBack = {
                        if (navController.popFrom(backStackEntry)) sharedDriveGrant = null
                    }
                )
            }
        }
    }
}
