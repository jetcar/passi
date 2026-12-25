package com.passi.cloud.passi_android.feature.accounts

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import android.content.pm.PackageManager
import android.os.Build
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.List
import androidx.compose.material.icons.outlined.AddCircle
import androidx.compose.material.icons.outlined.Delete
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.passi.cloud.passi_android.PassiApplication
import com.passi.cloud.passi_android.R
import com.passi.cloud.passi_android.feature.update.AppUpdateBanner
import com.passi.cloud.passi_android.feature.update.AppUpdateViewModel
import com.passi.cloud.passi_android.feature.update.openPlayStoreListing
import com.passi.cloud.passi_android.localization.LanguageSelector
import com.passi.cloud.passi_android.localization.asString
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive

private const val FOREGROUND_POLL_INTERVAL_MS = 2_000L

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AccountsRoute(
    onAddAccount: () -> Unit,
    onOpenPendingSession: () -> Unit,
    onOpenAccount: () -> Unit,
    onOpenProviders: () -> Unit,
    onResumeEnrollment: () -> Unit,
    onUpdateCertificate: () -> Unit,
    externalErrorMessage: String? = null,
    onExternalErrorShown: () -> Unit = {},
) {
    val application = LocalContext.current.applicationContext as PassiApplication
    val viewModel: AccountsViewModel = viewModel(
        factory = AccountsViewModel.factory(
            accountsRepository = application.container.accountsRepository,
            providersRepository = application.container.providersRepository,
            authSessionService = application.container.authSessionService,
            pendingSessionStore = application.container.pendingSessionStore,
            pendingEnrollmentStore = application.container.pendingEnrollmentStore,
            selectedAccountStore = application.container.selectedAccountStore,
            accountManagementService = application.container.accountManagementService,
        )
    )
    val appUpdateViewModel: AppUpdateViewModel = viewModel(
        factory = AppUpdateViewModel.factory(appUpdateChecker = application.container.appUpdateChecker)
    )
    val uiState by viewModel.uiState.collectAsStateWithLifecycle()
    val appUpdateUiState by appUpdateViewModel.uiState.collectAsStateWithLifecycle()
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val notificationOpenRequest by application.container.notificationOpenStore.openRequests.collectAsStateWithLifecycle()
    val versionLabel = remember(application) {
        application.packageManager.readVersionName(application.packageName)
    }

    LaunchedEffect(notificationOpenRequest) {
        if (notificationOpenRequest > 0L) {
            viewModel.openPendingFromNotification(onOpenPendingSession)
        }
    }

    LaunchedEffect(externalErrorMessage) {
        if (!externalErrorMessage.isNullOrBlank()) {
            viewModel.showMainError(externalErrorMessage)
            onExternalErrorShown()
        }
    }

    LaunchedEffect(lifecycleOwner, viewModel) {
        lifecycleOwner.repeatOnLifecycle(androidx.lifecycle.Lifecycle.State.STARTED) {
            // Re-checked on every return to the app, so the banner clears after updating in Google Play.
            appUpdateViewModel.check()
            viewModel.foregroundPoll(onOpenPendingSession)
            while (isActive) {
                delay(FOREGROUND_POLL_INTERVAL_MS)
                viewModel.foregroundPoll(onOpenPendingSession)
            }
        }
    }

    AccountsScreen(
        uiState = uiState,
        versionLabel = versionLabel,
        onAddAccount = onAddAccount,
        onOpenProviders = onOpenProviders,
        onToggleDeleteMode = viewModel::toggleDeleteMode,
        onSync = { viewModel.sync(onOpenPendingSession) },
        onOpenAccount = { account -> viewModel.openAccount(account, onOpenAccount, onResumeEnrollment) },
        onUpdateCertificate = { account -> viewModel.updateCertificate(account, onUpdateCertificate) },
        onRevealDelete = viewModel::toggleDeleteForAccount,
        onDelete = viewModel::deleteAccount,
        showUpdateBanner = appUpdateUiState.showBanner,
        onUpdateApp = { openPlayStoreListing(context) },
        onDismissUpdate = appUpdateViewModel::dismiss,
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun AccountsScreen(
    uiState: AccountsUiState,
    versionLabel: String,
    onAddAccount: () -> Unit,
    onOpenProviders: () -> Unit,
    onToggleDeleteMode: () -> Unit,
    onSync: () -> Unit,
    onOpenAccount: (com.passi.cloud.passi_android.domain.model.Account) -> Unit,
    onUpdateCertificate: (com.passi.cloud.passi_android.domain.model.Account) -> Unit = {},
    onRevealDelete: (java.util.UUID) -> Unit,
    onDelete: (com.passi.cloud.passi_android.domain.model.Account) -> Unit,
    showUpdateBanner: Boolean = false,
    onUpdateApp: () -> Unit = {},
    onDismissUpdate: () -> Unit = {},
) {
    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(Color(0xFFFAFAFA)),
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color(0xFF2196F3))
                .statusBarsPadding()
                .padding(horizontal = 12.dp, vertical = 10.dp),
            horizontalArrangement = Arrangement.End,
        ) {
            LanguageSelector()
            IconButton(onClick = onOpenProviders) {
                Icon(
                    imageVector = Icons.AutoMirrored.Outlined.List,
                    contentDescription = stringResource(R.string.menu),
                    tint = Color.Black,
                )
            }
        }

        LazyColumn(
            modifier = Modifier.weight(1f),
            contentPadding = PaddingValues(vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            if (!uiState.deviceKeySupported) {
                item(key = "unsupported-device-key-platform") {
                    Text(
                        stringResource(R.string.device_key_android_version_required),
                        modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
                    )
                }
            }
            val accountsRequiringUpdate = uiState.accountsRequiringCertificateUpdate
            if (accountsRequiringUpdate.isNotEmpty()) {
                item(key = "certificate-update-notice") {
                    CertificateUpdateNotice(
                        accountCount = accountsRequiringUpdate.size,
                        onUpdate = { onUpdateCertificate(accountsRequiringUpdate.first()) },
                    )
                }
            }

            items(uiState.accounts, key = { it.id }) { account ->
                val providerName = uiState.providers.firstOrNull { it.id == account.providerId }?.name
                val isDeleteRevealed = account.id in uiState.revealedDeleteAccountIds
                val isDeleting = account.id in uiState.isDeletingAccountIds

                AccountRow(
                    email = account.email,
                    providerName = providerName,
                    inactive = account.inactive,
                    isConfirmed = account.isConfirmed,
                    requiresCertificateUpdate = uiState.deviceKeySupported && account.requiresCertificateUpdate,
                    canResumeEnrollment = uiState.deviceKeySupported,
                    deleteMode = uiState.isDeleteMode,
                    deleteRevealed = isDeleteRevealed,
                    isDeleting = isDeleting,
                    onOpen = { onOpenAccount(account) },
                    onRevealDelete = { onRevealDelete(account.id) },
                    onDelete = { onDelete(account) },
                )
            }

            if (uiState.syncError != null || uiState.deleteError != null || uiState.isForegroundPolling) {
                item {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 16.dp, vertical = 8.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        if (uiState.isForegroundPolling) {
                            Text(stringResource(R.string.accounts_foreground_polling), style = MaterialTheme.typography.bodySmall)
                        }
                        if (uiState.syncError != null) {
                            Text(uiState.syncError.asString(), color = MaterialTheme.colorScheme.error)
                        }
                        if (uiState.deleteError != null) {
                            Text(uiState.deleteError.asString(), color = MaterialTheme.colorScheme.error)
                        }
                    }
                }
            }
        }

        AppUpdateBanner(
            visible = showUpdateBanner,
            onUpdate = onUpdateApp,
            onDismiss = onDismissUpdate,
        )

        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color(0xFF2196F3))
                .padding(start = 8.dp, end = 8.dp, top = 8.dp, bottom = 20.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            BottomActionIcon(
                imageVector = Icons.Outlined.AddCircle,
                label = stringResource(R.string.add),
                enabled = uiState.deviceKeySupported,
                onClick = onAddAccount,
            )
            BottomActionIcon(
                imageVector = Icons.Outlined.Delete,
                label = stringResource(if (uiState.isDeleteMode) R.string.done else R.string.delete),
                onClick = onToggleDeleteMode,
            )
            BottomActionGlyph(
                glyph = "S",
                label = stringResource(if (uiState.isSyncing) R.string.syncing else R.string.sync),
                enabled = !uiState.isSyncing,
                onClick = onSync,
            )
        }

        Text(
            text = versionLabel,
            modifier = Modifier
                .fillMaxWidth()
                .padding(end = 12.dp, bottom = 8.dp)
                .background(Color(0xFF2196F3)),
            color = Color.Black,
            textAlign = TextAlign.End,
            style = MaterialTheme.typography.bodySmall,
        )
    }
}

private fun PackageManager.readVersionName(packageName: String): String {
    val packageInfo = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        getPackageInfo(packageName, PackageManager.PackageInfoFlags.of(0))
    } else {
        @Suppress("DEPRECATION")
        getPackageInfo(packageName, 0)
    }

    return packageInfo.versionName.orEmpty()
}

@Composable
private fun AccountRow(
    email: String,
    providerName: String?,
    inactive: Boolean,
    isConfirmed: Boolean,
    requiresCertificateUpdate: Boolean,
    canResumeEnrollment: Boolean,
    deleteMode: Boolean,
    deleteRevealed: Boolean,
    isDeleting: Boolean,
    onOpen: () -> Unit,
    onRevealDelete: () -> Unit,
    onDelete: () -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        color = Color(0xFFFAFAFA),
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clickable(onClick = onOpen)
                .padding(horizontal = 10.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (deleteMode) {
                IconButton(onClick = onRevealDelete) {
                    Icon(
                        imageVector = Icons.Outlined.Delete,
                        contentDescription = stringResource(R.string.reveal_delete),
                        tint = Color.Black,
                    )
                }
            } else {
                Spacer(modifier = Modifier.width(12.dp))
            }

            Column(
                modifier = Modifier
                    .weight(1f)
                    .padding(start = 4.dp),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                Text(
                    text = email,
                    color = Color.Black.copy(alpha = if (inactive) 0.5f else 1f),
                    style = MaterialTheme.typography.bodyLarge,
                )
                if (inactive) {
                    Text(
                        text = stringResource(R.string.account_removed),
                        color = Color.Black,
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.Bold,
                    )
                } else if (!isConfirmed) {
                    Text(
                        text = stringResource(R.string.account_pending_confirmation),
                        color = Color(0xFFE65100),
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.Bold,
                    )
                } else if (requiresCertificateUpdate) {
                    Text(
                        text = stringResource(R.string.certificate_update_required_badge),
                        color = MaterialTheme.colorScheme.error,
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.Bold,
                    )
                } else if (!providerName.isNullOrBlank()) {
                    Text(
                        text = providerName,
                        color = Color.Black.copy(alpha = 0.7f),
                        style = MaterialTheme.typography.bodySmall,
                    )
                }
            }

            if (deleteRevealed) {
                Button(onClick = onDelete, enabled = !isDeleting) {
                    if (isDeleting) {
                        CircularProgressIndicator(modifier = Modifier.size(16.dp), strokeWidth = 2.dp)
                    } else {
                        Text(stringResource(R.string.delete))
                    }
                }
            } else if (!isConfirmed && !deleteMode && canResumeEnrollment) {
                Button(onClick = onOpen) {
                    Text(stringResource(R.string.enter_code))
                }
            }
        }
    }
}

@Composable
private fun CertificateUpdateNotice(
    accountCount: Int,
    onUpdate: () -> Unit,
) {
    Card(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 12.dp, vertical = 4.dp)
            .testTag("certificate-update-notice"),
    ) {
        Column(
            modifier = Modifier.padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = stringResource(R.string.certificate_update_required_title),
                style = MaterialTheme.typography.titleMedium,
                fontWeight = FontWeight.Bold,
                color = MaterialTheme.colorScheme.error,
            )
            Text(
                text = stringResource(R.string.certificate_update_required_message, accountCount),
                style = MaterialTheme.typography.bodyMedium,
            )
            Button(
                onClick = onUpdate,
                modifier = Modifier.testTag("certificate-update-action"),
            ) {
                Text(stringResource(R.string.update_certificate))
            }
        }
    }
}

@Composable
private fun BottomActionIcon(
    imageVector: androidx.compose.ui.graphics.vector.ImageVector,
    label: String,
    enabled: Boolean = true,
    onClick: () -> Unit,
) {
    Column(
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        IconButton(onClick = onClick, enabled = enabled) {
            Icon(imageVector = imageVector, contentDescription = label, tint = Color.Black)
        }
        Text(text = label, color = Color.Black, style = MaterialTheme.typography.labelSmall)
    }
}

@Composable
private fun BottomActionGlyph(
    glyph: String,
    label: String,
    enabled: Boolean = true,
    onClick: () -> Unit,
) {
    Column(
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        Surface(onClick = onClick, enabled = enabled, color = Color.Transparent) {
            Box(
                modifier = Modifier
                    .size(48.dp)
                    .testTag("accounts-sync-action"),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    text = glyph,
                    color = Color.Black,
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.Bold,
                )
            }
        }
        Text(text = label, color = Color.Black, style = MaterialTheme.typography.labelSmall)
    }
}
