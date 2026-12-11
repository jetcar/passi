package com.passi.cloud.passi_android.domain.enrollment

enum class DeviceKeyProtection {
    BIOMETRIC,
    DEVICE_CREDENTIAL,
    BIOMETRIC_OR_DEVICE_CREDENTIAL,
}

class DeviceAuthorizationCancelledException : IllegalStateException("Device authorization cancelled")
