"""Inspect Play production state or submit an existing bundle for production review.

No bundle is uploaded here. The submit mode replaces the active production release
only after checking the exact device-test draft and guarding against an active review.
"""

import argparse
import json
import os
import sys
from urllib.parse import quote

from prepare_device_apk import API, PACKAGE, PreparationError, request, track_for_version, tracks_by_name


RELEASE_NOTES = [{
    "language": "en-US",
    "text": "The confirmation code stays visible during biometric sign-in. Successful biometric verification now approves the request automatically, with a clear Cancel option.",
}]


def version_codes(release):
    return [str(value) for value in release.get("versionCodes", [])]


def inspect(session, version_code):
    app_url = f"{API}/{PACKAGE}"
    lifecycle = request(session, "GET", f"{app_url}/tracks/production/releases",
                        operation="Read production review state").json().get("releases", [])
    device_lifecycle = request(session, "GET", f"{app_url}/tracks/{track_for_version(version_code)}/releases",
                               operation="Read device draft state").json().get("releases", [])
    generated = request(session, "GET", f"{app_url}/generatedApks/{version_code}",
                        operation="Read generated APK state").json().get("generatedApks", [])
    target_draft = any(release.get("releaseLifecycleState") == "RELEASE_LIFECYCLE_STATE_DRAFT" and
                       any(str(artifact.get("versionCode")) == str(version_code)
                           for artifact in release.get("activeArtifacts", [])) for release in device_lifecycle)
    bundle_present = bool(generated)
    result = {
        "targetVersionCode": version_code,
        "targetBundlePresent": bundle_present,
        "deviceDraftPresent": target_draft,
        "productionReviewStates": [
            {"versionCodes": [str(artifact.get("versionCode")) for artifact in release.get("activeArtifacts", [])],
             "state": release.get("releaseLifecycleState")}
            for release in lifecycle
        ],
    }
    print(json.dumps(result, sort_keys=True))
    return lifecycle, bundle_present, target_draft


def submit(session, version_code):
    lifecycle, bundle_present, target_draft = inspect(session, version_code)
    if not bundle_present or not target_draft:
        raise PreparationError("Expected version is missing from Play or its device draft; production unchanged.")
    if any(release.get("releaseLifecycleState") == "RELEASE_LIFECYCLE_STATE_IN_REVIEW"
           for release in lifecycle):
        raise PreparationError("Production already has a release in review; production unchanged.")
    app_url = f"{API}/{PACKAGE}"
    edit = request(session, "POST", f"{app_url}/edits", operation="Open production edit", json={}).json()
    edit_url = f"{app_url}/edits/{quote(edit['id'], safe='')}"
    before = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Read tracks").json())
    bundles = request(session, "GET", f"{edit_url}/bundles", operation="Read bundles").json().get("bundles", [])
    test_releases = before.get(track_for_version(version_code), {}).get("releases", [])
    if not any(release.get("status") == "draft" and version_codes(release) == [str(version_code)]
               for release in test_releases) or not any(str(bundle.get("versionCode")) == str(version_code)
                                                   for bundle in bundles):
        raise PreparationError("Play edit does not contain the expected bundle and device draft; production unchanged.")
    current = before.get("production", {}).get("releases", [])
    if len(current) != 1 or current[0].get("status") != "completed":
        raise PreparationError("Production is not a single completed release; inspect it before submitting.")
    if str(version_code) in version_codes(current[0]):
        raise PreparationError("Target version is already in production; no duplicate submission.")
    payload = {"track": "production", "releases": [{
        "status": "completed",
        "versionCodes": [str(version_code)],
        "releaseNotes": RELEASE_NOTES,
    }]}
    request(session, "PUT", f"{edit_url}/tracks/production", operation="Stage production release", json=payload)
    after = tracks_by_name(request(session, "GET", f"{edit_url}/tracks", operation="Verify tracks").json())
    target = after.pop("production", {}).get("releases", [])
    previous = before.copy()
    previous.pop("production", None)
    if after != previous or len(target) != 1 or target[0].get("status") != "completed" or \
            version_codes(target[0]) != [str(version_code)]:
        raise PreparationError("Track verification failed; edit was not committed.")
    request(session, "POST", f"{edit_url}:commit", operation="Submit production review",
            params={"changesInReviewBehavior": "ERROR_IF_IN_REVIEW"})
    states = request(session, "GET", f"{API}/{PACKAGE}/tracks/production/releases",
                     operation="Verify production review state").json().get("releases", [])
    target_states = [release.get("releaseLifecycleState") for release in states if
                     any(str(artifact.get("versionCode")) == str(version_code)
                         for artifact in release.get("activeArtifacts", []))]
    if not target_states:
        raise PreparationError("Production edit committed, but the release state is not yet visible; check Play Console.")
    if not any(state in {"RELEASE_LIFECYCLE_STATE_IN_REVIEW", "RELEASE_LIFECYCLE_STATE_APPROVED_NOT_PUBLISHED"}
               for state in target_states):
        raise PreparationError("Production edit committed, but review-only state was not confirmed; check Play Console.")
    print(json.dumps({"submittedVersionCode": version_code, "releaseLifecycleStates": target_states}, sort_keys=True))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version-code", type=int, required=True)
    parser.add_argument("--mode", choices=("inspect", "submit"), default="inspect")
    args = parser.parse_args(argv)
    try:
        if args.version_code <= 1032:
            raise PreparationError("Expected a Play version code above 1032.")
        from google.oauth2 import service_account
        from google.auth.transport.requests import AuthorizedSession

        info = json.loads(os.environ["GOOGLE_PLAY_SERVICE_ACCOUNT_JSON"])
        credentials = service_account.Credentials.from_service_account_info(
            info, scopes=["https://www.googleapis.com/auth/androidpublisher"])
        with AuthorizedSession(credentials) as session:
            if args.mode == "submit":
                submit(session, args.version_code)
            else:
                inspect(session, args.version_code)
        return 0
    except PreparationError as error:
        print(str(error), file=sys.stderr)
    except Exception:
        print("Play inspection or submission failed; credentials and HTTP details were suppressed.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
