# Passi Android

Native Android client for Passi (Kotlin, Jetpack Compose), published on Google Play as
[`com.passi.cloud.passi_android`](https://play.google.com/store/apps/details?id=com.passi.cloud.passi_android).

See [USE_CASES.md](USE_CASES.md) for the end-user use cases.

## Features

- Account enrollment: terms, email, confirmation code, hardware-held RSA key (Android 11+ and secure screen lock)
- Multiple accounts, each tied to a configurable provider (backend endpoint); provider CRUD
- Session approval: foreground and pending-session polling, current code comparison followed by automatic biometric/device-credential approval (Cancel is available to reject the request); legacy color challenge for older servers; legacy accounts retain PIN access until migration
- Firebase push notifications that open the app only while the screen is awake and unlocked; otherwise tap the notification and unlock to review
- Account detail, linked devices, verified remote account deletion
- Resumable certificate rotation and migration from legacy PKCS#12 accounts
- Persistent account-list security notice with a direct Update certificate action until every active legacy account is migrated
- New keys are non-exportable; migration deletes legacy PKCS#12 and biometric copies after confirmed server acceptance
- In-app banner when a newer version is available on Google Play

See [device-key ADR](../docs/decisions/0004-device-held-authentication-keys.md) and [validation matrix](../docs/device-key-validation.md) before release. Deploy the retirement-aware backend first.

## Project structure

| Module / package | Description |
| --- | --- |
| `app/` | The Android application |
| `app/.../feature/` | Compose screens and ViewModels: `accounts`, `account`, `enrollment`, `auth`, `certificate`, `providers`, `update` |
| `app/.../domain/` | Models, repository and service interfaces |
| `app/.../data/` | Storage, crypto, HTTP client (`data/remote`), biometrics, notifications, update check |
| `e2e/` | JVM end-to-end tests that run the real backend in Docker (PostgreSQL, Redis, passiwebapi) |

Requirements: JDK 17, Android SDK (compileSdk 37, minSdk 28, targetSdk 36). The build needs
`app/google-services.json` (git-ignored) for Firebase.

## Build and test

```bash
./gradlew :app:assembleDebug
```

```bash
./gradlew :app:testDebugUnitTest
```

```bash
./gradlew :e2e:test
```

`../run_e2e_tests.bat` runs the e2e suite with a JaCoCo coverage report. `run_visible_full_flow.bat` drives the
full flow on a connected device through `adb`, against a local backend in Docker.

Release builds use R8 minification and resource shrinking (`app/proguard-rules.pro`).
Keep AGP's optimized resource shrinking and strict keep-rule defaults enabled. The explicit Gson and
Bouncy Castle keep rules preserve stored account field names and reflective crypto provider loading.

`MainActivity` uses `WindowCompat.enableEdgeToEdge`; the app background fills the window while the navigation
content consumes safe drawing insets for system bars, display cutouts, and the keyboard. System icons follow
Passi's light theme. `EdgeToEdgeTest` checks real control bounds in portrait, landscape, and with the keyboard;
run it with both gesture and three-button navigation, including a display cutout.

Reference: [Android window insets](https://developer.android.com/develop/ui/compose/system/insets-ui) and
[R8 optimization](https://developer.android.com/topic/performance/app-optimization/enable-app-optimization).

## Release

Releases go through the manual GitHub Actions workflow `.github/workflows/google-play-release.yml`. Pick the
track (`internal`/`alpha`/`beta`/`production`), the release status and the display version. It builds a signed
AAB and uploads it to Google Play. `versionCode` is derived from the workflow run number. The monthly
dependency-update workflow also creates a production draft automatically.
