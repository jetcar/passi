import base64
import hashlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from unittest.mock import MagicMock, Mock, patch

import prepare_device_apk as subject


def response(payload=None, status=200):
    result = Mock(status_code=status)
    result.json.return_value = payload or {}
    return result


class PrepareDeviceApkTests(unittest.TestCase):
    def setUp(self):
        self.session = Mock()
        self.bundle = MagicMock()
        self.bundle.open.return_value.__enter__.return_value = io.BytesIO(b"bundle")
        self.existing = [{"track": "production", "releases": [{"status": "completed", "versionCodes": ["1032"]}]},
                         {"track": "internal", "releases": [{"status": "draft", "versionCodes": ["1031"]}]}]
        self.new = {"track": subject.TRACK, "releases": [{"status": "draft", "versionCodes": ["1033"]}]}

    def successful_calls(self):
        return [response({"id": "edit-1"}), response({"tracks": self.existing}),
                response({"track": subject.TRACK}), response({"versionCode": 1033}),
                response(self.new), response({"tracks": self.existing + [self.new]}), response()]

    def test_only_new_draft_track_is_updated_and_review_is_protected(self):
        self.session.request.side_effect = self.successful_calls()
        subject.commit_draft(self.session, self.bundle, 1033)
        calls = self.session.request.call_args_list
        writes = [call for call in calls if call.args[0] == "PUT"]
        self.assertEqual(len(writes), 1)
        self.assertTrue(writes[0].args[1].endswith("/tracks/" + subject.TRACK))
        self.assertEqual(writes[0].kwargs["json"], self.new)
        self.assertEqual(calls[-1].kwargs["params"], {"changesInReviewBehavior": "ERROR_IF_IN_REVIEW"})
        self.assertEqual(calls[2].kwargs["json"]["type"], "CLOSED_TESTING")
        self.assertNotIn("DELETE", [call.args[0] for call in calls])

    def test_existing_even_empty_dedicated_track_is_never_overwritten(self):
        self.session.request.side_effect = [response({"id": "edit-1"}),
            response({"tracks": self.existing + [{"track": subject.TRACK, "releases": []}]})]
        with self.assertRaisesRegex(subject.PreparationError, "already exists"):
            subject.commit_draft(self.session, self.bundle, 1033)
        self.assertEqual(self.session.request.call_count, 2)
        self.bundle.open.assert_not_called()

    def test_unexpected_changes_in_other_tracks_prevent_commit(self):
        responses = self.successful_calls()
        responses[-2] = response({"tracks": [self.new]})
        self.session.request.side_effect = responses
        with self.assertRaisesRegex(subject.PreparationError, "Track verification failed"):
            subject.commit_draft(self.session, self.bundle, 1033)
        self.assertFalse(any(call.args[1].endswith(":commit") for call in self.session.request.call_args_list))

    def test_non_draft_state_prevents_commit(self):
        responses = self.successful_calls()
        responses[-2] = response({"tracks": self.existing + [{"track": subject.TRACK,
            "releases": [{"status": "completed", "versionCodes": ["1033"]}]}]})
        self.session.request.side_effect = responses
        with self.assertRaisesRegex(subject.PreparationError, "Track verification failed"):
            subject.commit_draft(self.session, self.bundle, 1033)
        self.assertEqual(self.session.request.call_count, 6)

    def test_bundle_version_mismatch_prevents_track_assignment_and_commit(self):
        responses = self.successful_calls()
        responses[3] = response({"versionCode": 1032})
        self.session.request.side_effect = responses
        with self.assertRaisesRegex(subject.PreparationError, "version does not match"):
            subject.commit_draft(self.session, self.bundle, 1033)
        self.assertEqual(self.session.request.call_count, 4)

    def test_existing_review_rejection_is_not_retried_or_overridden(self):
        responses = self.successful_calls()
        responses[-1] = response({"error": {"message": "SECRET"}}, status=400)
        self.session.request.side_effect = responses
        with self.assertRaisesRegex(subject.PreparationError, "Commit draft: HTTP 400") as caught:
            subject.commit_draft(self.session, self.bundle, 1033)
        self.assertNotIn("SECRET", str(caught.exception))
        self.assertEqual(self.session.request.call_count, 7)

    def test_selects_only_expected_signing_key_and_waits_for_generation(self):
        self.session.request.side_effect = [response(status=404), response({"generatedApks": [
            {"certificateSha256Hash": "0" * 64, "generatedUniversalApk": {"downloadId": "wrong"}},
            {"certificateSha256Hash": subject.EXPECTED_CERT, "generatedUniversalApk": {"downloadId": "right"}}]})]
        sleep = Mock()
        self.assertEqual(subject.wait_for_universal(self.session, 1033, sleep=sleep), "right")
        sleep.assert_called_once_with(15)

    def test_split_only_or_wrong_certificate_is_a_blocker(self):
        for groups in ([{"certificateSha256Hash": subject.EXPECTED_CERT, "generatedSplitApks": [{}]}],
                       [{"certificateSha256Hash": "0" * 64, "generatedUniversalApk": {"downloadId": "wrong"}}]):
            with self.subTest(groups=groups):
                self.session.request.return_value = response({"generatedApks": groups})
                with self.assertRaisesRegex(subject.PreparationError, "No universal APK"):
                    subject.wait_for_universal(self.session, 1033, attempts=1)

    def test_apk_signature_must_match_current_sdk_not_source_stamp_or_legacy(self):
        output = MagicMock()
        self.session.request.return_value = response()
        self.session.request.return_value.iter_content.return_value = [b"apk"]
        for stdout, succeeds in [
            (f"Signer (minSdkVersion=33, maxSdkVersion=2147483647) certificate SHA-256 digest: {subject.EXPECTED_CERT}\n", True),
            (f"Signer #1 certificate SHA-256 digest: {subject.EXPECTED_CERT}\n", True),
            (f"Source Stamp Signer certificate SHA-256 digest: {subject.EXPECTED_CERT}\n", False),
            (f"Signer (minSdkVersion=24, maxSdkVersion=32) certificate SHA-256 digest: {subject.EXPECTED_CERT}\n", False),
            (f"Signer #1 certificate SHA-256 digest: {'0' * 64}\n", False),
            (f"Signer #1 certificate SHA-256 digest: {subject.PREVIOUS_PRODUCTION_CERT}\n", False),
        ]:
            with self.subTest(stdout=stdout), patch.object(subject.subprocess, "run", return_value=Mock(returncode=0, stdout=stdout)):
                if succeeds:
                    subject.download_and_verify(self.session, "id", 1033, output, "apksigner.jar")
                else:
                    with self.assertRaisesRegex(subject.PreparationError, "signature verification failed"):
                        subject.download_and_verify(self.session, "id", 1033, output, "apksigner.jar")

    def test_transport_exception_is_not_printed(self):
        self.session.request.side_effect = RuntimeError("SECRET_TOKEN")
        with self.assertRaises(subject.PreparationError) as caught:
            subject.request(self.session, "POST", "url", operation="Upload")
        self.assertNotIn("SECRET_TOKEN", str(caught.exception))

    def test_cli_rejects_non_draft_status_before_any_api_call(self):
        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as caught:
            subject.main(["--bundle", "app.aab", "--version-code", "1033", "--release-status", "completed",
                          "--output", "out", "--apksigner", "apksigner.jar"])
        self.assertEqual(caught.exception.code, 2)

    def split_group(self, ids=("base", "arm64")):
        return {"certificateSha256Hash": subject.EXPECTED_CERT,
                "generatedSplitApks": [{"downloadId": value} for value in ids],
                "targetingInfo": {"packageName": subject.PACKAGE, "variant": [
                    {"apkSet": [{"apkDescription": [{"path": value + ".apk"} for value in ids]}]}]}}

    def valid_signature(self):
        return Mock(returncode=0, stdout=f"Signer #1 certificate SHA-256 digest: {subject.EXPECTED_CERT}\n")

    def test_hash_normalization_accepts_complete_hex_colon_hex_and_base64_only(self):
        expected = subject.EXPECTED_CERT
        for value in (expected, expected.upper(), ":".join(expected[i:i + 2].upper() for i in range(0, 64, 2)),
                      base64.b64encode(bytes.fromhex(expected)).decode()):
            with self.subTest(value=value):
                self.assertEqual(subject.normalize_certificate(value), expected)
        for value in (None, "SECRET_TOKEN", expected[:-1], expected + "00", " " + expected,
                      base64.b64encode(b"short").decode(), base64.b64encode(b"x" * 33).decode()):
            with self.subTest(value=value):
                self.assertIsNone(subject.normalize_certificate(value))

    def test_current_key_universal_preferred_over_splits_and_other_keys(self):
        group = self.split_group()
        universal = {"certificateSha256Hash": base64.b64encode(bytes.fromhex(subject.EXPECTED_CERT)).decode(),
                     "generatedUniversalApk": {"downloadId": "universal"}}
        self.session.request.return_value = response({"generatedApks": [
            {"certificateSha256Hash": "0" * 64, "generatedUniversalApk": {"downloadId": "wrong"}},
            group, universal]})
        with redirect_stdout(io.StringIO()):
            selected = subject.wait_for_generated(self.session, 1033, attempts=1)
        self.assertEqual(selected, {"kind": "universal", "downloadIds": ["universal"]})

    def test_wrong_key_fails_immediately_with_sanitized_counts(self):
        self.session.request.return_value = response({"generatedApks": [
            {"certificateSha256Hash": "SECRET_CERT", "generatedUniversalApk": {"downloadId": "SECRET_ID"}},
            {"certificateSha256Hash": "0" * 64, "generatedSplitApks": [{"downloadId": "SECRET_ID"}]}]})
        output, sleep = io.StringIO(), Mock()
        with redirect_stdout(output), self.assertRaisesRegex(subject.PreparationError, "No usable APKs"):
            subject.wait_for_generated(self.session, 1033, attempts=1, sleep=sleep)
        self.assertEqual(self.session.request.call_count, 1)
        sleep.assert_not_called()
        self.assertNotIn("SECRET", output.getvalue())
        self.assertIn('"signingKeys": 2', output.getvalue())
        self.assertIn("0" * 64, output.getvalue())

    def test_previous_production_metadata_can_select_candidate_but_current_key_has_priority(self):
        legacy = {"certificateSha256Hash": subject.PREVIOUS_PRODUCTION_CERT,
                  "generatedUniversalApk": {"downloadId": "rotated-candidate"}}
        current = {"certificateSha256Hash": subject.EXPECTED_CERT,
                   "generatedUniversalApk": {"downloadId": "current"}}
        for groups, expected_id in (([legacy], "rotated-candidate"), ([legacy, current], "current")):
            self.session.request.return_value = response({"generatedApks": groups})
            with redirect_stdout(io.StringIO()):
                selected = subject.wait_for_generated(self.session, 1033, attempts=1)
            self.assertEqual(selected["downloadIds"], [expected_id])

        self.session.request.return_value = response({"generatedApks": [legacy, self.split_group()]})
        with redirect_stdout(io.StringIO()):
            selected = subject.wait_for_generated(self.session, 1033, attempts=1)
        self.assertEqual(selected["kind"], "splits")

    def test_split_ids_and_targeting_paths_cannot_escape_directory(self):
        for value in ("../escape", r"..\escape", "a/b", "C:escape", "%2e%2e", "CON", "lpt1", "a\nsecret"):
            with self.subTest(value=value), self.assertRaisesRegex(subject.PreparationError, "Unsafe"):
                subject.split_selection(self.split_group((value,)))
        for path in ("../base.apk", r"..\base.apk", "/base.apk", "missing.apk"):
            group = self.split_group()
            group["targetingInfo"]["variant"][0]["apkSet"][0]["apkDescription"][0]["path"] = path
            with self.subTest(path=path), self.assertRaisesRegex(subject.PreparationError, "unsafe or unavailable"):
                subject.split_selection(group)

    def test_split_selection_requires_usable_targeting(self):
        for targeting in (None, {}, {"packageName": "wrong", "variant": [{}]},
                          {"packageName": subject.PACKAGE, "variant": [{}]}):
            group = self.split_group()
            group["targetingInfo"] = targeting
            with self.subTest(targeting=targeting), self.assertRaises(subject.PreparationError):
                subject.split_selection(group)

    def test_split_downloads_verify_every_apk_before_toc_and_metadata(self):
        group = self.split_group()
        self.session.request.return_value = response()
        self.session.request.return_value.iter_content.return_value = [b"apk"]
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory)

            def verify(command, **kwargs):
                self.assertFalse((output / "toc.json").exists())
                self.assertFalse((output / "metadata.json").exists())
                self.assertIn("--min-sdk-version", command)
                self.assertIn("--max-sdk-version", command)
                self.assertEqual(command[command.index("--min-sdk-version") + 1], "36")
                self.assertEqual(command[command.index("--max-sdk-version") + 1], "36")
                return self.valid_signature()

            with patch.object(subject.subprocess, "run", side_effect=verify) as signer:
                subject.download_selection_and_verify(self.session, subject.split_selection(group), 1033, output, "apksigner.jar")
            self.assertEqual(signer.call_count, 2)
            self.assertEqual(json.loads((output / "toc.json").read_text()), group["targetingInfo"])
            metadata = json.loads((output / "metadata.json").read_text())
            self.assertEqual(metadata["kind"], "splits")
            self.assertEqual(metadata["apks"], [{"file": name + ".apk", "sha256": hashlib.sha256(b"apk").hexdigest()}
                                                for name in ("base", "arm64")])
            self.assertEqual({call.args[0] for call in self.session.request.call_args_list}, {"GET"})

    def test_one_wrong_split_signature_prevents_success_artifacts(self):
        self.session.request.return_value = response()
        self.session.request.return_value.iter_content.return_value = [b"apk"]
        wrong = Mock(returncode=0, stdout=f"Signer #1 certificate SHA-256 digest: {'0' * 64}\n")
        with tempfile.TemporaryDirectory() as directory, \
                patch.object(subject.subprocess, "run", side_effect=[self.valid_signature(), wrong]) as signer:
            output = Path(directory)
            with self.assertRaisesRegex(subject.PreparationError, "signature verification failed"):
                subject.download_selection_and_verify(self.session, subject.split_selection(self.split_group()),
                                                      1033, output, "apksigner.jar")
            self.assertEqual(signer.call_count, 2)
            self.assertFalse((output / "toc.json").exists())
            self.assertFalse((output / "metadata.json").exists())

    def test_existing_apk_is_not_overwritten(self):
        self.session.request.return_value = response()
        self.session.request.return_value.iter_content.return_value = [b"apk"]
        with tempfile.TemporaryDirectory() as directory, patch.object(subject.subprocess, "run") as signer:
            output = Path(directory)
            apk = output / "Passi-device.apk"
            apk.write_bytes(b"preserved")
            with self.assertRaises(FileExistsError):
                subject.download_and_verify(self.session, "id", 1033, output, "apksigner.jar")
            self.assertEqual(apk.read_bytes(), b"preserved")
            signer.assert_not_called()
            self.assertFalse((output / "metadata.json").exists())

    def test_download_only_without_bundle_never_mutates_play(self):
        group = self.split_group()
        apk_response = response()
        apk_response.iter_content.return_value = [b"apk"]
        self.session.request.side_effect = [response({"generatedApks": [group]}), apk_response, apk_response]
        authorized = MagicMock()
        authorized.return_value.__enter__.return_value = self.session
        modules = {"google.oauth2": Mock(service_account=Mock()),
                   "google.auth.transport.requests": Mock(AuthorizedSession=authorized)}
        with tempfile.TemporaryDirectory() as directory, patch.dict("sys.modules", modules), \
                patch.dict(subject.os.environ, {"GOOGLE_PLAY_SERVICE_ACCOUNT_JSON": "{}"}), \
                patch.object(subject, "commit_draft") as commit, \
                patch.object(subject.subprocess, "run", return_value=self.valid_signature()), \
                redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
            root = Path(directory)
            apksigner = root / "apksigner.jar"
            apksigner.touch()
            result = subject.main(["--download-only", "--version-code", "1033", "--release-status", "draft",
                                   "--output", str(root / "out"), "--apksigner", str(apksigner)])
            self.assertEqual(result, 0)
            commit.assert_not_called()
            self.assertEqual(self.session.request.call_count, 3)
            self.assertEqual({call.args[0] for call in self.session.request.call_args_list}, {"GET"})
            self.assertTrue(all("/generatedApks/1033" in call.args[1] for call in self.session.request.call_args_list))
            self.assertTrue((root / "out" / "metadata.json").exists())

    def test_mutation_mode_still_requires_bundle(self):
        with tempfile.TemporaryDirectory() as directory, patch.object(subject, "commit_draft") as commit, \
                redirect_stderr(io.StringIO()):
            root = Path(directory)
            apksigner = root / "apksigner.jar"
            apksigner.touch()
            result = subject.main(["--version-code", "1033", "--release-status", "draft",
                                   "--output", str(root / "out"), "--apksigner", str(apksigner)])
            self.assertEqual(result, 1)
            commit.assert_not_called()


if __name__ == "__main__":
    unittest.main()
