package com.passi.cloud.passi_android.data.local

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

sealed interface OAuthSignupCallback {
    data class Success(
        val email: String,
        val ticket: String,
        val provider: String,
    ) : OAuthSignupCallback

    data class Error(
        val code: String,
    ) : OAuthSignupCallback
}

class OAuthSignupCallbackStore {
    private val _callback = MutableStateFlow<OAuthSignupCallback?>(null)
    val callback: StateFlow<OAuthSignupCallback?> = _callback.asStateFlow()

    fun deliver(result: OAuthSignupCallback) {
        _callback.value = result
    }

    fun consume(): OAuthSignupCallback? {
        val current = _callback.value
        _callback.value = null
        return current
    }
}
