package com.passi.cloud.passi_android

import com.google.common.truth.Truth.assertThat
import com.passi.cloud.passi_android.data.local.OAuthSignupCallback
import com.passi.cloud.passi_android.localization.UiText
import com.passi.cloud.passi_android.feature.enrollment.AddAccountViewModel
import com.passi.cloud.passi_android.feature.enrollment.ConfirmCodeViewModel
import com.passi.cloud.passi_android.feature.enrollment.FinishEnrollmentViewModel
import com.passi.cloud.passi_android.domain.enrollment.DeviceKeyProtection
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.advanceUntilIdle
import org.junit.Test
import java.util.UUID

@OptIn(ExperimentalCoroutinesApi::class)
class EnrollmentUseCaseTests : CoroutineViewModelTest() {
    @Test
    fun addAccountRejectsInvalidEmail() = runViewModelTest {
        val viewModel = AddAccountViewModel(
            providersRepository = inMemoryProvidersRepository(),
            accountsRepository = inMemoryAccountsRepository(),
            enrollmentService = FakeEnrollmentService(),
            pendingEnrollmentStore = pendingEnrollmentStore(),
            deviceIdProvider = { "device-1" },
        )

        advanceUntilIdle()
        viewModel.onEmailChanged("not-an-email")
        viewModel.submit {}

        assertThat(viewModel.uiState.value.emailError).isEqualTo(UiText.Resource(R.string.error_invalid_email))
    }

    @Test
    fun addAccountStartsSignupAndStoresPendingEnrollment() = runViewModelTest {
        val providersRepository = inMemoryProvidersRepository()
        val accountsRepository = inMemoryAccountsRepository()
        val enrollmentStore = pendingEnrollmentStore()
        val enrollmentService = FakeEnrollmentService()
        var wasSuccessful = false

        val viewModel = AddAccountViewModel(
            providersRepository = providersRepository,
            accountsRepository = accountsRepository,
            enrollmentService = enrollmentService,
            pendingEnrollmentStore = enrollmentStore,
            deviceIdProvider = { "device-1" },
        )

        advanceUntilIdle()
        viewModel.onEmailChanged("new.user@example.com")
        viewModel.submit { wasSuccessful = true }
        advanceUntilIdle()

        assertThat(wasSuccessful).isTrue()
        assertThat(enrollmentStore.read()).isNotNull()
        assertThat(accountsRepository.getAccounts().any { it.email == "new.user@example.com" }).isTrue()
    }

    @Test
    fun confirmCodeMarksPendingAccountConfirmed() = runViewModelTest {
        val enrollmentStore = pendingEnrollmentStore().apply {
            save(samplePendingEnrollment())
        }
        val accountsRepository = inMemoryAccountsRepository()
        val providersRepository = inMemoryProvidersRepository()
        val enrollmentService = FakeEnrollmentService()
        var completed = false

        val viewModel = ConfirmCodeViewModel(
            pendingEnrollmentStore = enrollmentStore,
            enrollmentService = enrollmentService,
            accountsRepository = accountsRepository,
            providersRepository = providersRepository,
        )

        viewModel.onCodeChanged("123456")
        viewModel.submit { completed = true }
        advanceUntilIdle()

        assertThat(completed).isTrue()
        assertThat(accountsRepository.getAccounts().first { it.id.toString() == samplePendingEnrollment().accountId }.isConfirmed).isTrue()
        assertThat(enrollmentStore.read()?.confirmationCode).isEqualTo("123456")
    }

    @Test
    fun confirmCodeRejectsIncompleteCode() = runViewModelTest {
        val viewModel = ConfirmCodeViewModel(
            pendingEnrollmentStore = pendingEnrollmentStore().apply { save(samplePendingEnrollment()) },
            enrollmentService = FakeEnrollmentService(),
            accountsRepository = inMemoryAccountsRepository(),
            providersRepository = inMemoryProvidersRepository(),
        )

        viewModel.onCodeChanged("123")
        viewModel.submit {}
        advanceUntilIdle()

        assertThat(viewModel.uiState.value.responseError).isEqualTo(UiText.Resource(R.string.error_confirmation_code_length))
    }

    @Test
    fun finishEnrollmentIgnoresCustomPinAndStoresOnlyDeviceKey() = runViewModelTest {
        val viewModel = FinishEnrollmentViewModel(
            pendingEnrollmentStore = pendingEnrollmentStore().apply { save(samplePendingEnrollment(confirmationCode = "123456")) },
            accountsRepository = inMemoryAccountsRepository(),
            providersRepository = inMemoryProvidersRepository(),
            enrollmentService = FakeEnrollmentService(),
            certificateGenerator = FakeCertificateGenerator(),
            deviceIdProvider = { "device-1" },
        )

        viewModel.onPinChanged("123")
        viewModel.onPinConfirmationChanged("123")
        viewModel.onKeyProtectionSelected(DeviceKeyProtection.BIOMETRIC)
        viewModel.submit {}

        advanceUntilIdle()
        assertThat(viewModel.uiState.value.pinError).isNull()
        assertThat(viewModel.uiState.value.responseError).isNull()
    }

    @Test
    fun finishEnrollmentStoresCertificateAndClearsPendingContext() = runViewModelTest {
        val enrollmentStore = pendingEnrollmentStore().apply { save(samplePendingEnrollment(confirmationCode = "123456")) }
        val accountsRepository = inMemoryAccountsRepository()
        val viewModel = FinishEnrollmentViewModel(
            pendingEnrollmentStore = enrollmentStore,
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            enrollmentService = FakeEnrollmentService(),
            certificateGenerator = FakeCertificateGenerator(),
            deviceIdProvider = { "device-finished" },
        )
        var completed = false

        viewModel.onPinChanged("1234")
        viewModel.onPinConfirmationChanged("1234")
        viewModel.onKeyProtectionSelected(DeviceKeyProtection.DEVICE_CREDENTIAL)
        viewModel.submit { completed = true }
        advanceUntilIdle()

        val updatedAccount = accountsRepository.getAccounts().first { it.id.toString() == samplePendingEnrollment().accountId }
        assertThat(completed).isTrue()
        assertThat(enrollmentStore.read()).isNull()
        assertThat(updatedAccount.deviceId).isEqualTo("device-finished")
        assertThat(updatedAccount.pinLength).isEqualTo(0)
        assertThat(updatedAccount.privateCertBinary).isNull()
        assertThat(updatedAccount.salt).isNull()
        assertThat(updatedAccount.keyAlias).isEqualTo("passi.account.test")
        assertThat(updatedAccount.keyProtection).isEqualTo(DeviceKeyProtection.DEVICE_CREDENTIAL)
        assertThat(updatedAccount.thumbprint).isEqualTo("thumbprint-123")
    }

    @Test
    fun finishEnrollmentReconcilesAccountToCanonicalGuidFromServer() = runViewModelTest {
        val enrollmentStore = pendingEnrollmentStore().apply { save(samplePendingEnrollment(confirmationCode = "123456")) }
        val accountsRepository = inMemoryAccountsRepository()
        val localId = UUID.fromString(samplePendingEnrollment().accountId)
        val canonicalId = UUID.randomUUID()
        val enrollmentService = FakeEnrollmentService().apply {
            finalizeSignupResult = Result.success(canonicalId)
        }
        val viewModel = FinishEnrollmentViewModel(
            pendingEnrollmentStore = enrollmentStore,
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            enrollmentService = enrollmentService,
            certificateGenerator = FakeCertificateGenerator(),
            deviceIdProvider = { "device-finished" },
        )

        viewModel.onPinChanged("1234")
        viewModel.onPinConfirmationChanged("1234")
        viewModel.onKeyProtectionSelected(DeviceKeyProtection.BIOMETRIC)
        viewModel.submit {}
        advanceUntilIdle()

        // The old local GUID is gone; the finalized account now lives under the server's canonical GUID
        // so a login push keyed on it resolves instead of failing with "Account not found".
        assertThat(accountsRepository.getAccount(localId)).isNull()
        val reconciled = accountsRepository.getAccount(canonicalId)
        assertThat(reconciled).isNotNull()
        assertThat(reconciled!!.deviceId).isEqualTo("device-finished")
        assertThat(reconciled.thumbprint).isEqualTo("thumbprint-123")
    }

    @Test
    fun addAccountLoadsOAuthProvidersAndHandlesSuccessCallback() = runViewModelTest {
        val providersRepository = inMemoryProvidersRepository()
        val accountsRepository = inMemoryAccountsRepository()
        val enrollmentStore = pendingEnrollmentStore()
        val enrollmentService = FakeEnrollmentService().apply {
            oauthProvidersResult = Result.success(listOf("google", "facebook", "azure"))
        }
        var verified = false

        val viewModel = AddAccountViewModel(
            providersRepository = providersRepository,
            accountsRepository = accountsRepository,
            enrollmentService = enrollmentService,
            pendingEnrollmentStore = enrollmentStore,
            deviceIdProvider = { "device-oauth" },
        )

        advanceUntilIdle()
        assertThat(viewModel.uiState.value.oauthProviders).containsExactly("google", "facebook", "azure").inOrder()
        assertThat(viewModel.buildOAuthLaunchUrl("google")).contains("provider=google")

        viewModel.handleOAuthCallback(
            OAuthSignupCallback.Success(
                email = "oauth.user@example.com",
                ticket = "ticket-xyz",
                provider = "google",
            )
        ) { verified = true }
        advanceUntilIdle()

        assertThat(verified).isTrue()
        assertThat(enrollmentStore.read()?.oauthTicket).isEqualTo("ticket-xyz")
        assertThat(enrollmentStore.read()?.confirmationCode).isNull()
        val savedAccount = accountsRepository.getAccounts().first { it.email == "oauth.user@example.com" }
        assertThat(savedAccount.isConfirmed).isTrue()
    }

    @Test
    fun addAccountHandlesOAuthErrorCallback() = runViewModelTest {
        val viewModel = AddAccountViewModel(
            providersRepository = inMemoryProvidersRepository(),
            accountsRepository = inMemoryAccountsRepository(),
            enrollmentService = FakeEnrollmentService(),
            pendingEnrollmentStore = pendingEnrollmentStore(),
            deviceIdProvider = { "device-oauth" },
        )

        advanceUntilIdle()
        viewModel.handleOAuthCallback(OAuthSignupCallback.Error("cancelled")) {}
        assertThat(viewModel.uiState.value.responseError).isEqualTo(UiText.Resource(R.string.oauth_signup_cancelled))

        viewModel.handleOAuthCallback(OAuthSignupCallback.Error("email_unavailable")) {}
        assertThat(viewModel.uiState.value.responseError).isEqualTo(UiText.Resource(R.string.oauth_signup_email_unavailable))
    }

    @Test
    fun finishEnrollmentAcceptsOAuthTicketWithoutConfirmationCode() = runViewModelTest {
        val enrollmentStore = pendingEnrollmentStore().apply {
            save(samplePendingEnrollment(confirmationCode = null, oauthTicket = "oauth-ticket-1"))
        }
        val accountsRepository = inMemoryAccountsRepository()
        val enrollmentService = FakeEnrollmentService()
        val viewModel = FinishEnrollmentViewModel(
            pendingEnrollmentStore = enrollmentStore,
            accountsRepository = accountsRepository,
            providersRepository = inMemoryProvidersRepository(),
            enrollmentService = enrollmentService,
            certificateGenerator = FakeCertificateGenerator(),
            deviceIdProvider = { "device-oauth" },
        )
        var completed = false

        viewModel.onKeyProtectionSelected(DeviceKeyProtection.BIOMETRIC)
        viewModel.submit { completed = true }
        advanceUntilIdle()

        assertThat(completed).isTrue()
        assertThat(enrollmentService.lastFinalizeOAuthTicket).isEqualTo("oauth-ticket-1")
        assertThat(enrollmentStore.read()).isNull()
    }
}
