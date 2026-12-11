"""Prepare a Play-signed APK in a new draft-only track, without a rollout.

API contract: https://developers.google.com/android-publisher/download-apks
Credentials stay in memory; error output deliberately excludes HTTP bodies/tokens.
"""

import argparse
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
API = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications"
UPLOAD_API = "https://androidpublisher.googleapis.com/upload/androidpublisher/v3/applications"


class PreparationError(Exception):
    """An intentionally non-secret diagnostic that is safe to print."""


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
    edit = request(session, "POST", f"{app_url}/edits", operation="Create edit", json={}).json()
    edit_id = quote(edit["id"], safe="")
    edit_url = f"{app_url}/edits/{edit_id}"
    before = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Read tracks").json())
    if TRACK in before:
        raise PreparationError(f"Dedicated track {TRACK} already exists; refusing to overwrite it.")

    created = request(session, "POST", f"{edit_url}/tracks", operation="Create dedicated track",
                      json={"track": TRACK, "type": "CLOSED_TESTING", "formFactor": "DEFAULT"}).json()
    if created.get("track") != TRACK or created.get("releases"):
        raise PreparationError("New track was not empty or its identifier changed; refusing to continue.")
    with bundle.open("rb") as source:
        uploaded = request(session, "POST", f"{UPLOAD_API}/{PACKAGE}/edits/{edit_id}/bundles",
                           operation="Upload bundle", params={"uploadType": "media"},
                           headers={"Content-Type": "application/octet-stream"}, data=source).json()
    if str(uploaded.get("versionCode")) != str(version_code):
        raise PreparationError("Uploaded bundle version does not match the requested version; not committing.")

    release = {"status": "draft", "versionCodes": [str(version_code)]}
    request(session, "PUT", f"{edit_url}/tracks/{TRACK}", operation="Assign draft",
            json={"track": TRACK, "releases": [release]})
    after = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Verify tracks").json())
    target = after.pop(TRACK, {})
    releases = target.get("releases", [])
    if after != before or len(releases) != 1 or releases[0].get("status") != "draft" or \
            releases[0].get("versionCodes") != [str(version_code)]:
        raise PreparationError("Track verification failed; preserving existing state by not committing.")
    request(session, "POST", f"{edit_url}:commit", operation="Commit draft",
            params={"changesInReviewBehavior": "ERROR_IF_IN_REVIEW"})


def wait_for_universal(session, version_code, *, attempts=40, sleep=time.sleep):
    url = f"{API}/{PACKAGE}/generatedApks/{version_code}"
    for attempt in range(attempts):
        try:
            response = session.request("GET", url, timeout=60)
        except Exception:
            raise PreparationError("Read generated APKs: request failed; draft remains saved.") from None
        if response.status_code == 200:
            groups = response.json().get("generatedApks", [])
            for group in groups:
                if group.get("certificateSha256Hash", "").lower() == EXPECTED_CERT:
                    download_id = group.get("generatedUniversalApk", {}).get("downloadId")
                    if download_id:
                        return download_id
            # APK generation can finish asynchronously, including for a rotated key.
        elif response.status_code not in (404, 409, 429, 500, 502, 503, 504):
            raise PreparationError(f"Read generated APKs: HTTP {response.status_code}; draft remains saved.")
        if attempt + 1 < attempts:
            sleep(15)
    raise PreparationError("No universal APK for the expected production certificate; draft remains saved.")


def download_and_verify(session, download_id, version_code, output, apksigner):
    url = f"{API}/{PACKAGE}/generatedApks/{version_code}/downloads/{quote(download_id, safe='')}:download"
    response = request(session, "GET", url, operation="Download APK", params={"alt": "media"}, stream=True)
    apk = output / "Passi-device.apk"
    digest = hashlib.sha256()
    with apk.open("xb") as destination:
        for chunk in response.iter_content(chunk_size=1024 * 1024):
            if chunk:
                destination.write(chunk)
                digest.update(chunk)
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
        raise PreparationError("Downloaded APK signature verification failed; do not install this APK.")
    metadata = {"packageName": PACKAGE, "versionCode": version_code, "track": TRACK,
                "status": "draft", "certificateSha256": EXPECTED_CERT, "apkSha256": digest.hexdigest()}
    with (output / "metadata.json").open("x", encoding="utf-8") as destination:
        json.dump(metadata, destination, indent=2)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--version-code", type=int, required=True)
    parser.add_argument("--release-status", required=True, choices=["draft"])
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--apksigner", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        if args.version_code <= 1032 or not args.bundle.is_file() or not args.apksigner.is_file():
            raise PreparationError("Require a new version above 1032, an existing bundle and apksigner.jar.")
        args.output.mkdir(parents=True, exist_ok=True)
        if any(args.output.iterdir()):
            raise PreparationError("Output directory is not empty; existing artifacts will not be overwritten.")
        from google.oauth2 import service_account
        from google.auth.transport.requests import AuthorizedSession

        info = json.loads(os.environ["GOOGLE_PLAY_SERVICE_ACCOUNT_JSON"])
        credentials = service_account.Credentials.from_service_account_info(
            info, scopes=["https://www.googleapis.com/auth/androidpublisher"])
        with AuthorizedSession(credentials) as session:
            commit_draft(session, args.bundle, args.version_code)
            download_id = wait_for_universal(session, args.version_code)
            download_and_verify(session, download_id, args.version_code, args.output, args.apksigner)
        print(f"Verified production-signed APK prepared; version {args.version_code}; track remains draft.")
        return 0
    except PreparationError as error:
        print(str(error), file=sys.stderr)
    except Exception:
        # Authentication and HTTP exceptions may include private key/token/request data.
        print("APK preparation failed; credentials and HTTP response details were suppressed. No cleanup or rollout was attempted.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
