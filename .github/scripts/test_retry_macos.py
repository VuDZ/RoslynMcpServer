import unittest
from unittest.mock import patch

import retry_macos as policy


def mac_job(**changes):
    return {
        "id": 41,
        "name": "tests / unit (macos-arm64)",
        "labels": ["macos-15"],
        "conclusion": "cancelled",
        "runner_id": 0,
        "steps": [],
        **changes,
    }


class RetryTests(unittest.TestCase):
    def setUp(self):
        self.run_info = {
            "id": 123,
            "html_url": "https://example.test/123",
            "path": ".github/workflows/ci.yml",
            "workflow_id": 7,
            "conclusion": "failure",
            "status": "completed",
            "run_attempt": 1,
        }
        self.jobs = [mac_job()]
        self.annotations = [
            {"annotation_level": "failure", "message": policy.NO_RUNNER},
            {"annotation_level": "notice", "message": "Due to capacity constraints, jobs may queue."},
        ]
        self.posts = []
        self.latest = 123
        self.current = self.run_info.copy()
        self.sleep = self.enterContext(patch.object(policy.time, "sleep"))
        self.enterContext(patch.object(policy, "api", side_effect=self.api))

    def api(self, path, *, post=False):
        if post:
            self.posts.append(path)
        elif path == f"actions/runs/123/attempts/{self.run_info['run_attempt']}/jobs?per_page=100":
            return {"total_count": len(self.jobs), "jobs": self.jobs}
        elif path.startswith("check-runs/") and path.endswith("/annotations?per_page=100"):
            return self.annotations
        elif path == "actions/workflows/7/runs?per_page=1":
            return {"workflow_runs": [{"id": self.latest}]}
        elif path == "actions/runs/123":
            return self.current
        else:
            self.fail(f"Unexpected API path {path}")

    def test_only_the_unassigned_job_is_retried(self):
        self.jobs.extend([{"conclusion": "success"}, {"conclusion": "skipped"}])
        policy.retry(self.run_info)
        self.sleep.assert_called_once_with(60)
        self.assertEqual(self.posts, ["actions/jobs/41/rerun"])

    def test_multiple_missing_runners_use_one_failed_jobs_request(self):
        self.jobs.append(mac_job(id=42, name="tests / lifecycle (macos-arm64)", labels=["macos-26"]))
        policy.retry(self.run_info)
        self.assertEqual(self.posts, ["actions/runs/123/rerun-failed-jobs"])

    def test_release_pack_can_retry_with_backoff(self):
        self.run_info.update(path=".github/workflows/release.yml", run_attempt=3)
        self.current.update(run_attempt=3)
        self.jobs = [mac_job(name="pack (osx-arm64)", labels=["macos-26"])]
        policy.retry(self.run_info)
        self.sleep.assert_called_once_with(240)
        self.assertEqual(self.posts, ["actions/jobs/41/rerun"])

    def test_never_retry_actual_failures_or_unrelated_jobs(self):
        for changes in [
            {"runner_id": 22}, {"steps": [{"name": "Test"}]}, {"conclusion": "timed_out"},
            {"labels": ["ubuntu-latest"]}, {"name": "release"},
        ]:
            with self.subTest(changes=changes):
                self.jobs = [mac_job(), mac_job(id=42, **changes)]
                policy.retry(self.run_info)
                self.assertEqual(self.posts, [])
        self.sleep.assert_not_called()

    def test_queue_notice_and_user_cancellation_are_not_allocation_failures(self):
        for messages in [[], self.annotations[1:], self.annotations + [
            {"annotation_level": "failure", "message": "The run was canceled by a user."}
        ]]:
            self.annotations = messages
            policy.retry(self.run_info)
        self.sleep.assert_not_called()
        self.assertEqual(self.posts, [])

    def test_obsolete_release_or_manual_retry_during_wait(self):
        self.run_info.update(path=".github/workflows/release.yml")
        self.latest = 124
        policy.retry(self.run_info)
        self.latest = 123
        self.current.update(run_attempt=2)
        policy.retry(self.run_info)
        self.assertEqual(self.posts, [])

    def test_incomplete_inventory_or_no_failures(self):
        self.assertEqual(policy.eligible_jobs({"total_count": 2, "jobs": self.jobs}), [])
        self.jobs = [{"conclusion": "success"}]
        policy.retry(self.run_info)
        self.assertEqual(self.posts, [])

    def test_attempt_limit_cancellation_and_unrecognized_workflows(self):
        for change in [{"run_attempt": 4}, {"conclusion": "cancelled"}, {"path": "other.yml"}]:
            policy.retry({**self.run_info, **change})
        self.sleep.assert_not_called()
        self.assertEqual(self.posts, [])
