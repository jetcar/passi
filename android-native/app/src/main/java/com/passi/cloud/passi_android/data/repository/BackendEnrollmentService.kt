package com.passi.cloud.passi_android.data.repository

import com.passi.cloud.passi_android.data.remote.PassiApiClient
import com.passi.cloud.passi_android.data.remote.dto.OAuthProvidersResponseDto
import com.passi.cloud.passi_android.data.remote.dto.SignupConfirmationRequestDto
import com.passi.cloud.passi_android.data.remote.dto.SignupConfirmationResponseDto
import com.passi.cloud.passi_android.data.remote.dto.SignupCheckRequestDto
import com.passi.cloud.passi_android.data.remote.dto.SignupOAuthConfirmRequestDto
import com.passi.cloud.passi_android.data.remote.dto.SignupRequestDto
import com.passi.cloud.passi_android.domain.enrollment.GeneratedCertificate
import com.passi.cloud.passi_android.domain.model.Provider
import com.passi.cloud.passi_android.domain.service.EnrollmentService
import com.passi.cloud.passi_android.domain.service.PendingEnrollment
import java.net.URLEncoder
import java.util.UUID

class BackendEnrollmentService(
    private val apiClient: PassiApiClient,
) : EnrollmentService {
    override suspend fun beginSignup(email: String, provider: Provider, deviceId: String): Result<PendingEnrollment> {
        val accountId = UUID.randomUUID().toString()
        val result = apiClient.postJson(
            baseUrl = provider.baseUrl,
            path = provider.apiPaths.signup,
            payload = SignupRequestDto(
                email = email,
                deviceId = deviceId,
                userGuid = accountId,
            )
        )

        if (result.isSuccessful) {
            return Result.success(
                PendingEnrollment(
                    accountId = accountId,
                    email = email,
                    providerId = provider.id.toString(),
                )
            )
        }

        val errorMessage = apiClient.extractErrorMessage(result.body)

        return Result.failure(IllegalStateException(errorMessage ?: "Network error. Try again"))
    }

    override suspend fun confirmSignupCode(accountId: String, email: String, code: String, provider: Provider): Result<Unit> {
        val result = apiClient.postJson(
            baseUrl = provider.baseUrl,
            path = provider.apiPaths.signupCheck,
            payload = SignupCheckRequestDto(
                username = email,
                code = code,
            )
        )

        if (result.isSuccessful) {
            return Result.success(Unit)
        }

        val errorMessage = apiClient.extractErrorMessage(result.body)

        return Result.failure(IllegalStateException(errorMessage ?: "Network error. Try again"))
    }

    override suspend fun getOAuthProviders(provider: Provider): Result<List<String>> {
        val result = apiClient.get(
            baseUrl = provider.baseUrl,
            path = OAUTH_PROVIDERS_PATH,
        )
        if (result.statusCode == 404) {
            return Result.success(emptyList())
        }
        if (result.isSuccessful) {
            val providers = apiClient
                .parseBody(result.body, OAuthProvidersResponseDto::class.java)
                ?.providers
                .orEmpty()
            return Result.success(providers)
        }
        val errorMessage = apiClient.extractErrorMessage(result.body)
        return Result.failure(IllegalStateException(errorMessage ?: "Network error. Try again"))
    }

    override fun buildOAuthStartUrl(provider: Provider, oauthProvider: String, deviceId: String): String {
        val base = provider.baseUrl.trimEnd('/')
        val encodedProvider = URLEncoder.encode(oauthProvider, Charsets.UTF_8.name())
        val encodedDeviceId = URLEncoder.encode(deviceId, Charsets.UTF_8.name())
        return "$base$OAUTH_START_PATH?provider=$encodedProvider&device_id=$encodedDeviceId&redirect_scheme=passi"
    }

    override suspend fun finalizeSignup(
        pendingEnrollment: PendingEnrollment,
        provider: Provider,
        deviceId: String,
        generatedCertificate: GeneratedCertificate,
    ): Result<UUID> {
        val result = if (!pendingEnrollment.oauthTicket.isNullOrBlank()) {
            apiClient.postJson(
                baseUrl = provider.baseUrl,
                path = OAUTH_CONFIRM_PATH,
                payload = SignupOAuthConfirmRequestDto(
                    email = pendingEnrollment.email,
                    oauthTicket = pendingEnrollment.oauthTicket,
                    publicCert = generatedCertificate.publicCertBinary,
                    guid = pendingEnrollment.accountId,
                    deviceId = deviceId,
                )
            )
        } else {
            val code = pendingEnrollment.confirmationCode
                ?: return Result.failure(IllegalStateException("Missing confirmation code"))
            apiClient.postJson(
                baseUrl = provider.baseUrl,
                path = provider.apiPaths.signupConfirmation,
                payload = SignupConfirmationRequestDto(
                    email = pendingEnrollment.email,
                    code = code,
                    publicCert = generatedCertificate.publicCertBinary,
                    guid = pendingEnrollment.accountId,
                    deviceId = deviceId,
                )
            )
        }

        if (result.isSuccessful) {
            // Adopt the canonical GUID the server returns. For an existing account this differs from
            // the locally generated accountId; falling back to the local one keeps older backends
            // (which return no body) working.
            val canonicalGuid = apiClient
                .parseBody(result.body, SignupConfirmationResponseDto::class.java)
                ?.accountGuid
                ?.takeIf { it.isNotBlank() }
                ?.let { runCatching { UUID.fromString(it) }.getOrNull() }
                ?: UUID.fromString(pendingEnrollment.accountId)

            return Result.success(canonicalGuid)
        }

        val errorMessage = apiClient.extractErrorMessage(result.body)

        return Result.failure(IllegalStateException(errorMessage ?: "Network error. Try again"))
    }

    private companion object {
        const val OAUTH_PROVIDERS_PATH = "/api/SignUp/oauth/providers"
        const val OAUTH_START_PATH = "/api/SignUp/oauth/start"
        const val OAUTH_CONFIRM_PATH = "/api/SignUp/confirm-oauth"
    }
}