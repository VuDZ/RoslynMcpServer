# macOS ARM64 in CI and Release

The normal CI and Release matrix runs unit, TIA integration and analyzer lifecycle tests on Windows, Ubuntu and macOS. A manual CI run selects one macOS shard. Both manual workflows offer `macos_runner` with `macos-15` (default) or `macos-26`.

## Push to main

To omit the three macOS test jobs for one push to `main`, include `[skip macos tests]` in the message of the last commit being pushed. Windows and Ubuntu still run all three test suites. Pull requests and manual runs ignore the marker.

## Manual release

Leave `skip_macos_tests` off for the full matrix. When hosted macOS runners are scarce, enabling it omits only the three macOS test jobs and records the decision in the run summary. The six Windows and Ubuntu jobs still gate packaging. The chosen Mac must still build both `osx-arm64` archives and smoke-test each one before publication. A failed build, smoke check or test still blocks publication.

Changing inputs requires a new manual dispatch. Re-running a job keeps the original workflow and inputs. When testing an earlier `commit_sha`, the test scripts come from that commit.

## Runner allocation

[Retry unavailable macOS runners](workflows/retry-macos.yml) listens for failed CI and Release runs from the default branch's workflow configuration. It checks every unsuccessful job and requires GitHub's [host allocation error](https://github.com/actions/runner-images/issues/15291#issuecomment-7035028373), no assigned runner and no executed steps. A queue notice alone is insufficient. Mixed failures, manual cancellations, failed tests and timeouts need investigation.

Attempts 1, 2 and 3 allow one retry each, after 1, 2 and 4 minutes respectively. Manual reruns count toward that limit. The helper rechecks the attempt and skips superseded releases. It retries the affected job and its dependents, or all failed jobs in one request if several Macs were unavailable. Successful jobs are reused. The helper runs trusted default-branch code with the built-in token. It needs Actions write, checks read and contents read access.

Once a Mac starts testing, the watchdog allows 900 seconds for VSTest. The test step has 20 minutes and the job has 30 minutes to allow for setup, diagnostics and artifact upload. These limits do not control the hosted runner queue.

Run `python3 -m unittest discover -s .github/scripts -p test_retry_macos.py` from the repository root to exercise the retry policy without calling GitHub.
