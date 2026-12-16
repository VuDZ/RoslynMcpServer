"""Retry a failed CI or Release attempt only when macOS runners were unavailable."""

import json
import os
import subprocess
import time
from pathlib import Path


BACKOFF_SECONDS = (60, 120, 240)
WORKFLOWS = {".github/workflows/ci.yml", ".github/workflows/release.yml"}
MAC_JOBS = {
    "tests / unit (macos-arm64)",
    "tests / tia-integration (macos-arm64)",
    "tests / lifecycle (macos-arm64)",
    "pack (osx-arm64)",
}
# GitHub also returns cancelled for manual stops. Require positive evidence
# of a capacity failure. See https://github.com/actions/runner-images/issues/15291
NO_RUNNER = "The job was not acquired by Runner of type hosted even after multiple attempts"


def api(path, *, post=False):
    endpoint = f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}"
    if post:
        subprocess.run(["gh", "api", "--method", "POST", endpoint], check=True)
        return
    return json.loads(subprocess.check_output(["gh", "api", endpoint]))


def eligible_jobs(page):
    # This matrix fits on one page. Never retry based on a partial inventory.
    if page["total_count"] != len(page["jobs"]):
        return []

    jobs = []
    for job in page["jobs"]:
        if job["conclusion"] in ("success", "skipped"):
            continue
        if not (
            job["name"] in MAC_JOBS
            and job["labels"] in (["macos-15"], ["macos-26"])
            and job["conclusion"] in ("cancelled", "failure")
            and job["runner_id"] == 0
            and job["steps"] == []
        ):
            return []

        annotations = api(f"check-runs/{job['id']}/annotations?per_page=100")
        errors = [item["message"] for item in annotations if item["annotation_level"] == "failure"]
        if (errors != [NO_RUNNER] or len(annotations) == 100
                or any("canceled by" in item["message"].lower() for item in annotations)):
            return []
        jobs.append(job["id"])
    return jobs


def retry(run):
    attempt = run["run_attempt"]
    if (run["path"] not in WORKFLOWS or run["conclusion"] != "failure"
            or not 1 <= attempt <= len(BACKOFF_SECONDS)):
        return

    path = f"actions/runs/{run['id']}"
    jobs = eligible_jobs(api(f"{path}/attempts/{attempt}/jobs?per_page=100"))
    if not jobs:
        print("No isolated macOS runner allocation failure. No retry.")
        return

    delay = BACKOFF_SECONDS[attempt - 1]
    print(f"Waiting {delay}s before retrying {jobs} in {run['html_url']}.", flush=True)
    time.sleep(delay)

    # A user may already have retried this attempt or started a newer release.
    if run["path"] == ".github/workflows/release.yml":
        recent = api(f"actions/workflows/{run['workflow_id']}/runs?per_page=1")
        if not recent["workflow_runs"] or recent["workflow_runs"][0]["id"] != run["id"]:
            print("A newer release superseded this run.")
            return

    current = api(path)
    if (current["run_attempt"] != attempt or current["status"] != "completed"
            or current["conclusion"] != "failure"):
        print("Run has changed. No retry.")
        return

    # A single POST avoids competing reruns if several shards lacked a host.
    endpoint = f"actions/jobs/{jobs[0]}/rerun" if len(jobs) == 1 else f"{path}/rerun-failed-jobs"
    api(endpoint, post=True)


if __name__ == "__main__":
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    retry(event["workflow_run"])
