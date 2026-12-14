// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.InsertDriveFile
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.Android
import androidx.compose.material.icons.filled.CreateNewFolder
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.DriveFileRenameOutline
import androidx.compose.material.icons.filled.Folder
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.UploadFile
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.rdp.sync.R
import com.rdp.sync.scrcpy.adb.AdbDirEntry
import com.rdp.sync.ui.components.ProductNotice

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ScrcpyFileManagerSheet(
    currentPath: String,
    entries: List<AdbDirEntry>,
    loading: Boolean,
    transferProgress: Float?,
    transferLabel: String?,
    statusNotice: String?,
    statusError: Boolean,
    onDismiss: () -> Unit,
    onNavigate: (String) -> Unit,
    onRefresh: () -> Unit,
    onUploadClick: () -> Unit,
    onInstallApkClick: () -> Unit,
    onCreateFolder: (String) -> Unit,
    onDownloadEntry: (AdbDirEntry) -> Unit,
    onRenameEntry: (AdbDirEntry, String) -> Unit,
    onDeleteEntry: (AdbDirEntry) -> Unit,
) {
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
    ) {
        ScrcpyFileManagerContent(
            currentPath = currentPath,
            entries = entries,
            loading = loading,
            transferProgress = transferProgress,
            transferLabel = transferLabel,
            statusNotice = statusNotice,
            statusError = statusError,
            onNavigate = onNavigate,
            onRefresh = onRefresh,
            onUploadClick = onUploadClick,
            onInstallApkClick = onInstallApkClick,
            onCreateFolder = onCreateFolder,
            onDownloadEntry = onDownloadEntry,
            onRenameEntry = onRenameEntry,
            onDeleteEntry = onDeleteEntry,
        )
    }
}

@Composable
fun ScrcpyFileManagerContent(
    currentPath: String,
    entries: List<AdbDirEntry>,
    loading: Boolean = false,
    transferProgress: Float? = null,
    transferLabel: String? = null,
    statusNotice: String? = null,
    statusError: Boolean = false,
    onNavigate: (String) -> Unit = {},
    onRefresh: () -> Unit = {},
    onUploadClick: () -> Unit = {},
    onInstallApkClick: () -> Unit = {},
    onCreateFolder: (String) -> Unit = {},
    onDownloadEntry: (AdbDirEntry) -> Unit = {},
    onRenameEntry: (AdbDirEntry, String) -> Unit = { _, _ -> },
    onDeleteEntry: (AdbDirEntry) -> Unit = {},
    modifier: Modifier = Modifier,
) {
    var showNewFolderDialog by remember { mutableStateOf(false) }
    var renameTarget by remember { mutableStateOf<AdbDirEntry?>(null) }

    Column(
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 20.dp)
            .padding(bottom = 24.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        // Title & Refresh + New Folder
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = stringResource(R.string.scrcpy_files_title),
                    style = MaterialTheme.typography.titleLarge,
                )
                Text(
                    text = currentPath,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                IconButton(onClick = { showNewFolderDialog = true }) {
                    Icon(
                        Icons.Default.CreateNewFolder,
                        contentDescription = stringResource(R.string.scrcpy_files_new_folder),
                    )
                }
                IconButton(onClick = onRefresh) {
                    Icon(Icons.Default.Refresh, contentDescription = null)
                }
            }
        }

        // Quick directory chips
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .horizontalScroll(rememberScrollState()),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            val quickDirs = listOf(
                "/sdcard" to "/sdcard",
                "/sdcard/Download" to "Download",
                "/sdcard/DCIM" to "DCIM",
                "/sdcard/Documents" to "Documents",
            )
            quickDirs.forEach { (dirPath, label) ->
                FilterChip(
                    selected = currentPath == dirPath,
                    onClick = { onNavigate(dirPath) },
                    label = { Text(label) },
                )
            }
        }

        // Primary actions: Upload + Prominent Install APK
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            OutlinedButton(
                onClick = onUploadClick,
                shape = CircleShape,
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                modifier = Modifier.weight(1f),
            ) {
                Icon(Icons.Default.UploadFile, contentDescription = null, modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(6.dp))
                Text(stringResource(R.string.scrcpy_files_upload), fontSize = 13.sp, maxLines = 1, softWrap = false)
            }
            Button(
                onClick = onInstallApkClick,
                shape = CircleShape,
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 10.dp),
                modifier = Modifier.weight(1f),
            ) {
                Icon(Icons.Default.Android, contentDescription = null, modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(6.dp))
                Text(stringResource(R.string.scrcpy_files_install_apk), fontSize = 13.sp, maxLines = 1, softWrap = false)
            }
        }

        if (transferProgress != null) {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                if (transferLabel != null) {
                    Text(
                        text = transferLabel,
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.primary,
                    )
                }
                LinearProgressIndicator(
                    progress = { transferProgress.coerceIn(0f, 1f) },
                    modifier = Modifier.fillMaxWidth(),
                )
            }
        }

        if (statusNotice != null) {
            ProductNotice(text = statusNotice, error = statusError)
        }

        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))

        if (loading) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(vertical = 24.dp),
                horizontalArrangement = Arrangement.Center,
            ) {
                CircularProgressIndicator(modifier = Modifier.size(28.dp))
            }
        } else if (entries.isEmpty()) {
            Text(
                text = stringResource(R.string.scrcpy_files_empty),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(vertical = 20.dp),
            )
        } else {
            LazyColumn(
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(max = 360.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                items(entries, key = { it.name }) { entry ->
                    Surface(
                        shape = RoundedCornerShape(16.dp),
                        color = MaterialTheme.colorScheme.surfaceContainer,
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f)),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(enabled = entry.isDirectory) {
                                val next = currentPath.trimEnd('/') + "/" + entry.name
                                onNavigate(next)
                            },
                    ) {
                        var menuExpanded by remember(entry.name) { mutableStateOf(false) }
                        Row(
                            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                            Icon(
                                imageVector = if (entry.isDirectory) Icons.Default.Folder else Icons.AutoMirrored.Filled.InsertDriveFile,
                                contentDescription = null,
                                tint = if (entry.isDirectory) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.size(22.dp),
                            )
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = entry.name,
                                    style = MaterialTheme.typography.bodyMedium,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                if (!entry.isDirectory) {
                                    Text(
                                        text = formatFileSize(entry.size),
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                            }
                            if (entry.isDirectory) {
                                Icon(
                                    imageVector = Icons.AutoMirrored.Filled.KeyboardArrowRight,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.size(20.dp),
                                )
                            } else {
                                IconButton(onClick = { onDownloadEntry(entry) }, modifier = Modifier.size(34.dp)) {
                                    Icon(
                                        Icons.Default.Download,
                                        contentDescription = stringResource(R.string.scrcpy_files_download_action),
                                        modifier = Modifier.size(18.dp),
                                    )
                                }
                            }
                            Box {
                                IconButton(onClick = { menuExpanded = true }, modifier = Modifier.size(34.dp)) {
                                    Icon(
                                        Icons.Default.MoreVert,
                                        contentDescription = null,
                                        tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                        modifier = Modifier.size(18.dp),
                                    )
                                }
                                DropdownMenu(
                                    expanded = menuExpanded,
                                    onDismissRequest = { menuExpanded = false },
                                ) {
                                    DropdownMenuItem(
                                        text = { Text(stringResource(R.string.scrcpy_files_rename_action)) },
                                        leadingIcon = {
                                            Icon(
                                                Icons.Default.DriveFileRenameOutline,
                                                contentDescription = null,
                                                modifier = Modifier.size(18.dp),
                                            )
                                        },
                                        onClick = {
                                            menuExpanded = false
                                            renameTarget = entry
                                        },
                                    )
                                    DropdownMenuItem(
                                        text = {
                                            Text(
                                                stringResource(R.string.scrcpy_files_delete_action),
                                                color = MaterialTheme.colorScheme.error,
                                            )
                                        },
                                        leadingIcon = {
                                            Icon(
                                                Icons.Default.DeleteOutline,
                                                contentDescription = null,
                                                tint = MaterialTheme.colorScheme.error,
                                                modifier = Modifier.size(18.dp),
                                            )
                                        },
                                        onClick = {
                                            menuExpanded = false
                                            onDeleteEntry(entry)
                                        },
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showNewFolderDialog) {
        var folderName by remember { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { showNewFolderDialog = false },
            title = { Text(stringResource(R.string.scrcpy_files_new_folder)) },
            text = {
                OutlinedTextField(
                    value = folderName,
                    onValueChange = { folderName = it },
                    label = { Text(stringResource(R.string.scrcpy_files_folder_name)) },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
            },
            confirmButton = {
                Button(
                    enabled = folderName.isNotBlank(),
                    onClick = {
                        onCreateFolder(folderName.trim())
                        showNewFolderDialog = false
                    },
                ) { Text(stringResource(R.string.scrcpy_save)) }
            },
            dismissButton = {
                TextButton(onClick = { showNewFolderDialog = false }) {
                    Text(stringResource(R.string.scrcpy_cancel))
                }
            },
        )
    }

    renameTarget?.let { target ->
        var nextName by remember(target) { mutableStateOf(target.name) }
        AlertDialog(
            onDismissRequest = { renameTarget = null },
            title = { Text(stringResource(R.string.scrcpy_files_rename_title)) },
            text = {
                OutlinedTextField(
                    value = nextName,
                    onValueChange = { nextName = it },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
            },
            confirmButton = {
                Button(
                    enabled = nextName.isNotBlank() && nextName.trim() != target.name,
                    onClick = {
                        onRenameEntry(target, nextName.trim())
                        renameTarget = null
                    },
                ) { Text(stringResource(R.string.scrcpy_files_rename_action)) }
            },
            dismissButton = {
                TextButton(onClick = { renameTarget = null }) {
                    Text(stringResource(R.string.scrcpy_cancel))
                }
            },
        )
    }
}

private fun formatFileSize(bytes: Long): String = when {
    bytes >= 1024L * 1024L * 1024L -> "%.1f GB".format(bytes / (1024.0 * 1024.0 * 1024.0))
    bytes >= 1024L * 1024L -> "%.1f MB".format(bytes / (1024.0 * 1024.0))
    bytes >= 1024L -> "%.1f KB".format(bytes / 1024.0)
    else -> "$bytes B"
}
