import unittest
from unittest.mock import patch

import submit_production_review as subject


class Response:
    def __init__(self, value):
        self.value = value

    def json(self):
        return self.value


class ProductionReviewTests(unittest.TestCase):
    def setUp(self):
        self.before = {
            "production": {"track": "production", "releases": [
                {"status": "completed", "versionCodes": ["154"]},
            ]},
            "codex-device-check-20261211-1037": {"track": "codex-device-check-20261211-1037", "releases": [
                {"status": "draft", "versionCodes": ["1037"]},
            ]},
        }

    def test_missing_device_draft_does_not_change_production(self):
        with patch.object(subject, "inspect", return_value=([], True, False)), \
                patch.object(subject, "request") as request:
            with self.assertRaises(subject.PreparationError):
                subject.submit(object(), 1037)
            request.assert_not_called()

    def test_existing_review_does_not_change_production(self):
        lifecycle = [{"releaseLifecycleState": "RELEASE_LIFECYCLE_STATE_IN_REVIEW"}]
        with patch.object(subject, "inspect", return_value=(lifecycle, True, True)), \
                patch.object(subject, "request") as request:
            with self.assertRaises(subject.PreparationError):
                subject.submit(object(), 1037)
            request.assert_not_called()

    def test_submission_replaces_only_production_and_guards_review(self):
        after = [self.before["codex-device-check-20261211-1037"], {
            "track": "production", "releases": [{"status": "completed", "versionCodes": ["1037"]}],
        }]
        lifecycle = {"releases": [{"releaseLifecycleState": "RELEASE_LIFECYCLE_STATE_IN_REVIEW",
                                   "activeArtifacts": [{"versionCode": 1037}]}]}
        with patch.object(subject, "inspect", return_value=([], True, True)), \
                patch.object(subject, "request", side_effect=[
                    Response({"id": "edit-1"}), Response({"tracks": list(self.before.values())}),
                    Response({"bundles": [{"versionCode": 1037}]}), Response({}),
                    Response({"tracks": after}), Response({}), Response(lifecycle),
                ]) as request:
            subject.submit(object(), 1037)
            self.assertEqual(request.call_args_list[3].args[1], "PUT")
            self.assertEqual(request.call_args_list[3].kwargs["json"]["releases"][0]["versionCodes"], ["1037"])
            self.assertEqual(request.call_args_list[5].kwargs["params"]["changesInReviewBehavior"],
                             "ERROR_IF_IN_REVIEW")

    def test_inspection_uses_only_get_requests(self):
        device = {"releases": [{"releaseLifecycleState": "RELEASE_LIFECYCLE_STATE_DRAFT",
                                "activeArtifacts": [{"versionCode": 1037}]}]}
        with patch.object(subject, "request", side_effect=[
            Response({"releases": []}), Response(device), Response({"generatedApks": [{}]}),
        ]) as request:
            _, bundle_present, draft_present = subject.inspect(object(), 1037)
            self.assertTrue(bundle_present and draft_present)
            self.assertTrue(all(call.args[1] == "GET" for call in request.call_args_list))


if __name__ == "__main__":
    unittest.main()
