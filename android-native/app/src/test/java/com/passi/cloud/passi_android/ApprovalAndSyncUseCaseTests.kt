package com.passi.cloud.passi_android

import com.google.common.truth.Truth.assertThat
import com.passi.cloud.passi_android.localization.UiText
import com.passi.cloud.passi_android.data.auth.PendingSessionStore
import com.passi.cloud.passi_android.data.local.PendingEnrollmentStore
import com.passi.cloud.passi_android.data.selection.SelectedAccountStore
import com.passi.cloud.passi_android.feature.accounts.AccountsViewModel
import com.passi.cloud.passi_android.feature.auth.SessionChallengeViewModel
import com.passi.cloud.passi_android.feature.auth.SessionPinViewModel
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.advanceUntilIdle
import org.junit.Test
import java.util.UUID

@OptIn(ExperimentalCoroutinesApi::class)
class ApprovalAndSyncUseCaseTests : CoroutineViewModelTest() {
    @Test
    fun openAccountStoresSelectionAndTriggersNavigation() = runViewModelTest {
        val selectedAccountStore = SelectedAccountStore()
        val pendingEnrollmentStore = PendingEnrollmentStore()
        val accountsRepository = inMemoryAccountsRepository()
        val confirmedAccount = accountsRepository.getAccounts().first().copy(isConfirmed = true, keyAlias = "passi.account.test")
        accountsRepository.updateAccount(confirmedAccount)
        val viewModel = AccountsViewModel(
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            authSessionService = FakeAuthSessionService(),
            pendingSessionStore = PendingSessionStore(),
            pendingEnrollmentStore = pendingEnrollmentStore,
            selectedAccountStore = selectedAccountStore,
            accountManagementService = FakeAccountManagementService(),
        )
        var opened = false

        viewModel.openAccount(confirmedAccount, onOpenAccount = { opened = true }, onResumeEnrollment = {})

        assertThat(opened).isTrue()
        assertThat(selectedAccountStore.read()).isEqualTo(confirmedAccount.id)
    }

    @Test
    fun certificateUpdateNoticeSelectsLegacyAccountAndOpensMigration() = runViewModelTest {
        val selectedAccountStore = SelectedAccountStore()
        val accountsRepository = inMemoryAccountsRepository()
        val legacyAccount = accountsRepository.getAccounts().first().copy(
            isConfirmed = true,
            keyAlias = null,
            privateCertBinary = "legacy-pkcs12",
        )
        accountsRepository.updateAccount(legacyAccount)
        val viewModel = AccountsViewModel(
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            authSessionService = FakeAuthSessionService(),
            pendingSessionStore = PendingSessionStore(),
            pendingEnrollmentStore = PendingEnrollmentStore(),
            selectedAccountStore = selectedAccountStore,
            accountManagementService = FakeAccountManagementService(),
        )
        advanceUntilIdle()
        var opened = false

        assertThat(viewModel.uiState.value.accountsRequiringCertificateUpdate).containsExactly(legacyAccount)
        viewModel.updateCertificate(legacyAccount) { opened = true }

        assertThat(opened).isTrue()
        assertThat(selectedAccountStore.read()).isEqualTo(legacyAccount.id)
    }

    @Test
    fun deviceHeldCertificateDoesNotShowUpdateNotice() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository()
        val deviceHeldAccount = accountsRepository.getAccounts().first().copy(
            isConfirmed = true,
            keyAlias = "passi.account.device-held",
            privateCertBinary = null,
        )
        accountsRepository.updateAccount(deviceHeldAccount)
        val selectedAccountStore = SelectedAccountStore()
        val viewModel = AccountsViewModel(
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            authSessionService = FakeAuthSessionService(),
            pendingSessionStore = PendingSessionStore(),
            pendingEnrollmentStore = PendingEnrollmentStore(),
            selectedAccountStore = selectedAccountStore,
            accountManagementService = FakeAccountManagementService(),
        )
        advanceUntilIdle()
        var opened = false

        assertThat(viewModel.uiState.value.accountsRequiringCertificateUpdate).isEmpty()
        viewModel.updateCertificate(deviceHeldAccount) { opened = true }

        assertThat(opened).isFalse()
        assertThat(selectedAccountStore.read()).isNull()
    }

    @Test
    fun openUnconfirmedAccount_triggersResumeEnrollment() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository()
        val unconfirmedAccount = accountsRepository.getAccounts().first()
        val pendingEnrollmentStore = PendingEnrollmentStore()
        val viewModel = AccountsViewModel(
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            authSessionService = FakeAuthSessionService(),
            pendingSessionStore = PendingSessionStore(),
            pendingEnrollmentStore = pendingEnrollmentStore,
            selectedAccountStore = SelectedAccountStore(),
            accountManagementService = FakeAccountManagementService(),
        )
        var resumed = false

        viewModel.openAccount(unconfirmedAccount, onOpenAccount = {}, onResumeEnrollment = { resumed = true })

        assertThat(resumed).isTrue()
        assertThat(pendingEnrollmentStore.read()?.accountId).isEqualTo(unconfirmedAccount.id.toString())
    }

    @Test
    fun accountsSyncStoresPendingSessionAndTriggersNavigation() = runViewModelTest {
        val authService = FakeAuthSessionService().apply {
            syncAndPollPendingSessionResult = Result.success(sampleSession())
        }
        val sessionStore = PendingSessionStore()
        val pendingEnrollmentStore = PendingEnrollmentStore()
        val viewModel = AccountsViewModel(
            accountsRepository = inMemoryAccountsRepository(),
            providersRepository = inMemoryProvidersRepository(),
            authSessionService = authService,
            pendingSessionStore = sessionStore,
            pendingEnrollmentStore = pendingEnrollmentStore,
            selectedAccountStore = SelectedAccountStore(),
            accountManagementService = FakeAccountManagementService(),
        )
        var opened = false

        viewModel.sync { opened = true }
        advanceUntilIdle()

        assertThat(opened).isTrue()
        assertThat(sessionStore.read()).isNotNull()
    }

    @Test
    fun sessionChallengeRejectsWrongColor() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository()
        val sessionStore = PendingSessionStore().apply { save(sampleSession(confirmationColor = com.passi.cloud.passi_android.domain.model.ConfirmationColor.BLUE)) }
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = sessionStore,
            accountsRepository = accountsRepository,
            authSessionService = FakeAuthSessionService(),
        )

        advanceUntilIdle()
        viewModel.onColorSelected(
            color = com.passi.cloud.passi_android.domain.model.ConfirmationColor.RED,
            onRequirePin = {},
            onRequireBiometric = {},
            onAuthorized = {},
        )

        assertThat(viewModel.uiState.value.colorError).isEqualTo(UiText.Resource(R.string.error_invalid_confirmation_color))
        assertThat(viewModel.uiState.value.isButtonEnabled).isFalse()
    }

    @Test
    fun sessionChallengeCancelReportsLocalizedMissingSessionMessage() = runViewModelTest {
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore(),
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = FakeAuthSessionService(),
        )
        var cancellationMessage: String? = null

        viewModel.cancel("Localized missing session") { cancellationMessage = it }

        assertThat(cancellationMessage).isEqualTo("Localized missing session")
    }

    @Test
    fun sessionChallengeShowsCurrentCodeWithoutAutomaticallyAuthorizing() = runViewModelTest {
        val authService = FakeAuthSessionService()
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = 42)) },
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = authService,
        )

        advanceUntilIdle()

        assertThat(viewModel.uiState.value.session?.confirmationNumber).isEqualTo(42)
        assertThat(authService.authorizedSessions).isEmpty()
    }

    @Test
    fun numericApprovalCannotBypassLegacyColorChallenge() = runViewModelTest {
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = null)) },
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = FakeAuthSessionService(),
        )
        var anyFlowStarted = false

        advanceUntilIdle()
        viewModel.onApprove(
            onRequirePin = { anyFlowStarted = true },
            onRequireBiometric = { anyFlowStarted = true },
            onAuthorized = { anyFlowStarted = true },
        )

        assertThat(viewModel.uiState.value.colorError).isEqualTo(UiText.Resource(R.string.error_invalid_confirmation_number))
        assertThat(viewModel.uiState.value.isButtonEnabled).isFalse()
        assertThat(anyFlowStarted).isFalse()
    }

    @Test
    fun sessionChallengeApproveRoutesPinAccountToPinFlow() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository().also {
            it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 4))
        }
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = 42)) },
            accountsRepository = accountsRepository,
            authSessionService = FakeAuthSessionService(),
        )
        var pinRequested = false

        advanceUntilIdle()
        viewModel.onApprove(onRequirePin = { pinRequested = true }, onRequireBiometric = {}, onAuthorized = {})

        assertThat(pinRequested).isTrue()
    }

    @Test
    fun sessionChallengeFallsBackToColorsWhenServerSendsNoNumber() = runViewModelTest {
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = null)) },
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = FakeAuthSessionService(),
        )

        advanceUntilIdle()

        assertThat(viewModel.uiState.value.session?.confirmationNumber).isNull()
        assertThat(viewModel.uiState.value.colorOptions).hasSize(3)
    }

    @Test
    fun lockedPhoneMustBeUnlockedBeforeApprovalProceeds() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository().also {
            it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 4))
        }
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = 42)) },
            accountsRepository = accountsRepository,
            authSessionService = FakeAuthSessionService(),
            isDeviceLocked = { true },
        )
        var pinRequested = false

        advanceUntilIdle()
        viewModel.onApprove(onRequirePin = { pinRequested = true }, onRequireBiometric = {}, onAuthorized = {})

        assertThat(pinRequested).isFalse()
        assertThat(viewModel.uiState.value.unlockRequired).isTrue()

        viewModel.onUnlockResult(unlocked = true)

        assertThat(pinRequested).isTrue()
        assertThat(viewModel.uiState.value.unlockRequired).isFalse()
    }

    @Test
    fun cancelledUnlockDoesNotApprove() = runViewModelTest {
        val authService = FakeAuthSessionService()
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession(confirmationNumber = 42)) },
            accountsRepository = inMemoryAccountsRepository().also {
                it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 0, hasFingerprint = false))
            },
            authSessionService = authService,
            isDeviceLocked = { true },
        )
        var authorized = false

        advanceUntilIdle()
        viewModel.onApprove(onRequirePin = {}, onRequireBiometric = {}, onAuthorized = { authorized = true })
        viewModel.onUnlockResult(unlocked = false)
        advanceUntilIdle()

        assertThat(authorized).isFalse()
        assertThat(authService.authorizedSessions).isEmpty()
        assertThat(authService.lastAuthorizedPin).isNull()
        assertThat(viewModel.uiState.value.unlockRequired).isFalse()
        assertThat(viewModel.uiState.value.responseError).isEqualTo(UiText.Resource(R.string.error_unlock_to_approve))
    }

    @Test
    fun cancelDuringUnlockPreventsLateApproval() = runViewModelTest {
        val session = sampleSession(confirmationNumber = 42)
        val sessionStore = PendingSessionStore().apply { save(session) }
        val authService = FakeAuthSessionService()
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = sessionStore,
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = authService,
            isDeviceLocked = { true },
        )
        var anyFlowStarted = false

        advanceUntilIdle()
        viewModel.onApprove(
            onRequirePin = { anyFlowStarted = true },
            onRequireBiometric = { anyFlowStarted = true },
            onAuthorized = { anyFlowStarted = true },
        )
        viewModel.cancel("No pending session") { }
        viewModel.onUnlockResult(unlocked = true)
        advanceUntilIdle()

        assertThat(anyFlowStarted).isFalse()
        assertThat(authService.authorizedSessions).isEmpty()
        assertThat(authService.cancelledSessions).containsExactly(session)
        assertThat(sessionStore.read()).isNull()
        assertThat(viewModel.uiState.value.unlockRequired).isFalse()
        assertThat(viewModel.uiState.value.isButtonEnabled).isFalse()
    }

    @Test
    fun approvingCurrentCodeAuthorizesTheSamePendingSession() = runViewModelTest {
        val session = sampleSession(confirmationNumber = 42)
        val sessionStore = PendingSessionStore().apply { save(session) }
        val authService = FakeAuthSessionService()
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = sessionStore,
            accountsRepository = inMemoryAccountsRepository().also {
                it.updateAccount(it.getAccounts().first().copy(pinLength = 0, hasFingerprint = false))
            },
            authSessionService = authService,
        )
        var authorized = false
        advanceUntilIdle()
        viewModel.onApprove(onRequirePin = {}, onRequireBiometric = {}, onAuthorized = { authorized = true })
        advanceUntilIdle()
        assertThat(authorized).isTrue()
        assertThat(authService.authorizedSessions).containsExactly(session)
        assertThat(sessionStore.read()).isNull()
    }

    @Test
    fun sessionChallengeRoutesPinProtectedAccountToPinFlow() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository().also {
            it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 4))
        }
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession()) },
            accountsRepository = accountsRepository,
            authSessionService = FakeAuthSessionService(),
        )
        var pinRequested = false

        advanceUntilIdle()
        viewModel.onColorSelected(
            color = com.passi.cloud.passi_android.domain.model.ConfirmationColor.BLUE,
            onRequirePin = { pinRequested = true },
            onRequireBiometric = {},
            onAuthorized = {},
        )

        assertThat(pinRequested).isTrue()
    }

    @Test
    fun sessionChallengeRoutesBiometricAccountToBiometricFlow() = runViewModelTest {
        val accountsRepository = inMemoryAccountsRepository().also {
            it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 0, hasFingerprint = true))
        }
        val viewModel = SessionChallengeViewModel(
            pendingSessionStore = PendingSessionStore().apply { save(sampleSession()) },
            accountsRepository = accountsRepository,
            authSessionService = FakeAuthSessionService(),
        )
        var biometricRequested = false

        advanceUntilIdle()
        viewModel.onColorSelected(
            color = com.passi.cloud.passi_android.domain.model.ConfirmationColor.BLUE,
            onRequirePin = {},
            onRequireBiometric = { biometricRequested = true },
            onAuthorized = {},
        )

        assertThat(biometricRequested).isTrue()
    }

    @Test
    fun sessionPinSubmitsPinAuthorization() = runViewModelTest {
        val sessionStore = PendingSessionStore().apply { save(sampleSession()) }
        val authService = FakeAuthSessionService()
        val accountsRepository = inMemoryAccountsRepository().also {
            it.updateAccount(it.getAccounts().first().copy(isConfirmed = true, pinLength = 4))
        }
        val viewModel = SessionPinViewModel(
            pendingSessionStore = sessionStore,
            accountsRepository = accountsRepository,
            authSessionService = authService,
        )
        var authorized = false

        advanceUntilIdle()
        viewModel.onPinChanged("1234")
        viewModel.submit { authorized = true }
        advanceUntilIdle()

        assertThat(authorized).isTrue()
        assertThat(authService.lastAuthorizedPin).isEqualTo("1234")
        assertThat(sessionStore.read()).isNull()
    }

    @Test
    fun sessionPinCancelClearsPendingSession() = runViewModelTest {
        val sessionStore = PendingSessionStore().apply { save(sampleSession()) }
        val viewModel = SessionPinViewModel(
            pendingSessionStore = sessionStore,
            accountsRepository = inMemoryAccountsRepository(),
            authSessionService = FakeAuthSessionService(),
        )
        var cancelled = false

        advanceUntilIdle()
        viewModel.cancel { cancelled = true }
        advanceUntilIdle()

        assertThat(cancelled).isTrue()
        assertThat(sessionStore.read()).isNull()
    }
}
