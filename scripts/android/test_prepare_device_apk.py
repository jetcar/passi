import io
import unittest
from contextlib import redirect_stderr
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


if __name__ == "__main__":
    unittest.main()
