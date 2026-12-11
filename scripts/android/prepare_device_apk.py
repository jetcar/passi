"""Prepare Play-signed APKs from a new draft, or download an existing draft's APKs.

API contract: https://developers.google.com/android-publisher/download-apks
Credentials stay in memory; error output deliberately excludes HTTP bodies/tokens.
"""

import argparse
import base64
import binascii
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from urllib.parse import quote


PACKAGE = "com.passi.cloud.passi_android"
TRACK = "codex-device-check-20261211"
EXPECTED_CERT = "37a2106013b7072c4fbbbdced028e116de7ae74911dfe6c1d524662f91cff400"
PREVIOUS_PRODUCTION_CERT = "7759189e2d0eb43288627a044dc2c4117d282dc860c383a3a992871d631e53a1"
API = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications"
UPLOAD_API = "https://androidpublisher.googleapis.com/upload/androidpublisher/v3/applications"


class PreparationError(Exception):
    """An intentionally non-secret diagnostic that is safe to print."""


def track_for_version(version_code):
    return TRACK if version_code == 1033 else f"{TRACK}-{version_code}"


def request(session, method, url, *, operation, **kwargs):
    try:
        response = session.request(method, url, timeout=180, **kwargs)
    except Exception:
        raise PreparationError(f"{operation}: request failed; no automatic mutation retry.") from None
    if not 200 <= response.status_code < 300:
        raise PreparationError(f"{operation}: HTTP {response.status_code}; no automatic mutation retry.")
    return response


def tracks_by_name(payload):
    return {track["track"]: track for track in payload.get("tracks", [])}


def commit_draft(session, bundle, version_code):
    """Only a newly created, empty, dedicated track can receive this bundle."""
    app_url = f"{API}/{PACKAGE}"
    track = track_for_version(version_code)
    edit = request(session, "POST", f"{app_url}/edits", operation="Create edit", json={}).json()
    edit_id = quote(edit["id"], safe="")
    edit_url = f"{app_url}/edits/{edit_id}"
    before = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Read tracks").json())
    if track in before:
        raise PreparationError(f"Dedicated track {track} already exists; refusing to overwrite it.")

    created = request(session, "POST", f"{edit_url}/tracks", operation="Create dedicated track",
                      json={"track": track, "type": "CLOSED_TESTING", "formFactor": "DEFAULT"}).json()
    if created.get("track") != track or created.get("releases"):
        raise PreparationError("New track was not empty or its identifier changed; refusing to continue.")
    with bundle.open("rb") as source:
        uploaded = request(session, "POST", f"{UPLOAD_API}/{PACKAGE}/edits/{edit_id}/bundles",
                           operation="Upload bundle", params={"uploadType": "media"},
                           headers={"Content-Type": "application/octet-stream"}, data=source).json()
    if str(uploaded.get("versionCode")) != str(version_code):
        raise PreparationError("Uploaded bundle version does not match the requested version; not committing.")

    release = {"status": "draft", "versionCodes": [str(version_code)]}
    request(session, "PUT", f"{edit_url}/tracks/{track}", operation="Assign draft",
            json={"track": track, "releases": [release]})
    after = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Verify tracks").json())
    target = after.pop(track, {})
    releases = target.get("releases", [])
    if after != before or len(releases) != 1 or releases[0].get("status") != "draft" or \
            releases[0].get("versionCodes") != [str(version_code)]:
        raise PreparationError("Track verification failed; preserving existing state by not committing.")
    request(session, "POST", f"{edit_url}:commit", operation="Commit draft",
            params={"changesInReviewBehavior": "ERROR_IF_IN_REVIEW"})


def normalize_certificate(value):
    """Accept only complete SHA-256 values; never echo an unrecognized input."""
    if not isinstance(value, str):
        return None
    if re.fullmatch(r"[0-9a-fA-F]{64}", value):
        return value.lower()
    if re.fullmatch(r"(?:[0-9a-fA-F]{2}:){31}[0-9a-fA-F]{2}", value):
        return value.replace(":", "").lower()
    try:
        decoded = base64.b64decode(value, validate=True)
    except (ValueError, binascii.Error):
        return None
    return decoded.hex() if len(decoded) == 32 else None


def generated_diagnostic(groups):
    # Public certificate digests and counts only: no IDs, targeting, or raw response.
    return json.dumps({"signingKeys": len(groups), "groups": [
        {"certificateSha256": normalize_certificate(group.get("certificateSha256Hash")) or "invalid",
         "universal": int(bool(group.get("generatedUniversalApk", {}).get("downloadId"))),
         "splits": len(group.get("generatedSplitApks", [])),
         "standalone": len(group.get("generatedStandaloneApks", [])),
         "assetSlices": len(group.get("generatedAssetPackSlices", []))}
        for group in groups]}, sort_keys=True)


def safe_download_id(download_id):
    # These IDs become filenames, including on Windows when the artifact is extracted.
    if not isinstance(download_id, str) or not re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9_.=-]{0,199}", download_id) \
            or ".." in download_id or re.fullmatch(r"(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\..*)?", download_id, re.I):
        raise PreparationError("Unsafe generated APK download identifier; no files downloaded.")
    return download_id


def split_selection(group):
    targeting = group.get("targetingInfo")
    if not isinstance(targeting, dict) or targeting.get("packageName") != PACKAGE or not targeting.get("variant"):
        raise PreparationError("Split APK targeting information is missing or invalid.")
    # Download the complete key-specific set, including files referenced by the toc.
    items = group.get("generatedSplitApks", []) + group.get("generatedStandaloneApks", []) + group.get("generatedAssetPackSlices", [])
    ids = list(dict.fromkeys(safe_download_id(item.get("downloadId")) for item in items))
    filenames = {download_id + ".apk" for download_id in ids}
    paths = []

    def check_paths(value):
        if isinstance(value, dict):
            for key, child in value.items():
                if key == "path":
                    if not isinstance(child, str) or child not in filenames:
                        raise PreparationError("Split APK targeting references an unsafe or unavailable APK path.")
                    paths.append(child)
                else:
                    check_paths(child)
        elif isinstance(value, list):
            for child in value:
                check_paths(child)

    check_paths(targeting)
    if not paths:
        raise PreparationError("Split APK targeting contains no APK paths.")
    return {"kind": "splits", "downloadIds": ids, "targetingInfo": targeting}


def wait_for_generated(session, version_code, *, attempts=40, sleep=time.sleep, allow_splits=True):
    url = f"{API}/{PACKAGE}/generatedApks/{version_code}"
    for attempt in range(attempts):
        try:
            response = session.request("GET", url, timeout=60)
        except Exception:
            raise PreparationError("Read generated APKs: request failed; draft remains saved.") from None
        if response.status_code == 200:
            groups = response.json().get("generatedApks", [])
            print("Generated APKs: " + generated_diagnostic(groups))
            # Play can index a rotated APK under its original signing key. Metadata
            # only selects candidates; the downloaded APK must still verify with
            # EXPECTED_CERT for SDK 36 before it can become a successful artifact.
            for certificate in (EXPECTED_CERT, PREVIOUS_PRODUCTION_CERT):
                candidates = [group for group in groups
                              if normalize_certificate(group.get("certificateSha256Hash")) == certificate]
                for group in candidates:
                    download_id = group.get("generatedUniversalApk", {}).get("downloadId")
                    if download_id:
                        return {"kind": "universal", "downloadIds": [safe_download_id(download_id)]}
                if allow_splits:
                    for group in candidates:
                        if group.get("generatedSplitApks"):
                            return split_selection(group)
            # APK generation can finish asynchronously, including for a rotated key.
        elif response.status_code not in (404, 409, 429, 500, 502, 503, 504) or attempt + 1 == attempts:
            raise PreparationError(f"Read generated APKs: HTTP {response.status_code}; draft remains saved.")
        if attempt + 1 < attempts:
            sleep(15)
    kind = "usable APKs" if allow_splits else "universal APK"
    raise PreparationError(f"No {kind} for the expected production certificate; draft remains saved.")


def wait_for_universal(session, version_code, *, attempts=40, sleep=time.sleep):
    """Compatibility wrapper for callers requiring a universal APK."""
    return wait_for_generated(session, version_code, attempts=attempts, sleep=sleep, allow_splits=False)["downloadIds"][0]


def download_one_and_verify(session, download_id, version_code, apk, apksigner):
    url = f"{API}/{PACKAGE}/generatedApks/{version_code}/downloads/{quote(download_id, safe='')}:download"
    response = request(session, "GET", url, operation="Download APK", params={"alt": "media"}, stream=True)
    digest = hashlib.sha256()
    try:
        with apk.open("xb") as destination:
            for chunk in response.iter_content(chunk_size=1024 * 1024):
                if chunk:
                    destination.write(chunk)
                    digest.update(chunk)
    finally:
        response.close()
    verification = subprocess.run(
        ["java", "-jar", str(apksigner), "verify", "--print-certs", "--min-sdk-version", "36",
         "--max-sdk-version", "36", str(apk)], capture_output=True, text=True, timeout=120, check=False,
    )
    # Exclude source-stamp certificates and require the signer applicable to this SDK.
    signer_hashes = []
    for line in verification.stdout.splitlines():
        match = re.fullmatch(r"Signer \(minSdkVersion=(\d+), maxSdkVersion=(\d+)\) certificate SHA-256 digest: ([0-9a-fA-F]{64})", line)
        if match and int(match[1]) <= 36 <= int(match[2]):
            signer_hashes.append(match[3].lower())
        match = re.fullmatch(r"Signer #\d+ certificate SHA-256 digest: ([0-9a-fA-F]{64})", line)
        if match:
            signer_hashes.append(match[1].lower())
    if verification.returncode != 0 or signer_hashes != [EXPECTED_CERT]:
        print("APK signature verification: " + json.dumps({"exitCode": verification.returncode, "sdk36Signers": signer_hashes}))
        raise PreparationError("Downloaded APK signature verification failed; do not install this APK.")
    return digest.hexdigest()


def download_selection_and_verify(session, selection, version_code, output, apksigner):
    artifacts = []
    for download_id in selection["downloadIds"]:
        filename = safe_download_id(download_id) + ".apk" if selection["kind"] == "splits" else "Passi-device.apk"
        digest = download_one_and_verify(session, download_id, version_code, output / filename, apksigner)
        artifacts.append({"file": filename, "sha256": digest})
    # Neither the bundletool toc nor the success metadata exists until every APK passes.
    if selection["kind"] == "splits":
        with (output / "toc.json").open("x", encoding="utf-8") as destination:
            json.dump(selection["targetingInfo"], destination, indent=2)
    metadata = {"packageName": PACKAGE, "versionCode": version_code, "track": track_for_version(version_code),
                "status": "draft", "certificateSha256": EXPECTED_CERT,
                "kind": selection["kind"], "apks": artifacts}
    if selection["kind"] == "universal":
        metadata["apkSha256"] = artifacts[0]["sha256"]
    with (output / "metadata.json").open("x", encoding="utf-8") as destination:
        json.dump(metadata, destination, indent=2)


def download_and_verify(session, download_id, version_code, output, apksigner):
    download_selection_and_verify(session, {"kind": "universal", "downloadIds": [download_id]},
                                  version_code, output, apksigner)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path)
    parser.add_argument("--download-only", action="store_true", help="Only GET generated APKs for an already saved draft.")
    parser.add_argument("--version-code", type=int, required=True)
    parser.add_argument("--release-status", required=True, choices=["draft"])
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--apksigner", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        if args.version_code <= 1032 or not args.apksigner.is_file():
            raise PreparationError("Require a version above 1032 and an existing apksigner.jar.")
        if not args.download_only and (args.bundle is None or not args.bundle.is_file()):
            raise PreparationError("Creating a new draft requires an existing bundle.")
        args.output.mkdir(parents=True, exist_ok=True)
        if any(args.output.iterdir()):
            raise PreparationError("Output directory is not empty; existing artifacts will not be overwritten.")
        from google.oauth2 import service_account
        from google.auth.transport.requests import AuthorizedSession

        info = json.loads(os.environ["GOOGLE_PLAY_SERVICE_ACCOUNT_JSON"])
        credentials = service_account.Credentials.from_service_account_info(
            info, scopes=["https://www.googleapis.com/auth/androidpublisher"])
        with AuthorizedSession(credentials) as session:
            if not args.download_only:
                commit_draft(session, args.bundle, args.version_code)
            selection = wait_for_generated(session, args.version_code, attempts=1 if args.download_only else 40)
            download_selection_and_verify(session, selection, args.version_code, args.output, args.apksigner)
        print(f"Verified production-signed APKs prepared; version {args.version_code}; track remains draft.")
        return 0
    except PreparationError as error:
        print(str(error), file=sys.stderr)
    except Exception:
        # Authentication and HTTP exceptions may include private key/token/request data.
        print("APK preparation failed; credentials and HTTP response details were suppressed. No cleanup or rollout was attempted.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
