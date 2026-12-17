# Evidence from the 1.7.5 follow-up

[Tasks](README.md) · [Validation](validation.md) · 2026-12-17

The field session ran 1.7.5+d00e782 with 138 loaded projects. The worktree starts at 8894d88 and includes subsequent search changes. Timings from the two builds are not interchangeable. No customer files or log excerpts are needed for these regressions.

## RF-059

One match at a limit of 50 came with two missing generated version sources and no directory failures. The header and log agree on 16,221 scanned files, two read errors and no timeout. The warning correctly indicates incomplete coverage. Keep the warning, name the cause and treat the count as a lower bound.

## RF-057

None of the six sampled text occurrences resolved to a unique method by position. All six files reported CS0518 and four reported a missing predefined Boolean on the call line. One call was inside a conditional branch. These observations do not establish why binding failed, whether a bound call was missed, or what happens at the other occurrences. Keep semantic references separate from text results. Check the caller's effective symbols, active line and compiler diagnostics. The project graph can expose loaded inputs and metadata. The next useful evidence would be a successful position lookup to the expected declaration coupled with a missing reference from that declaration.

## RF-002 and RF-006

Two 20-second scans spent about 19.9 seconds traversing directories. A 90-second scan saw 665 file failures and spent about 75 seconds reading, including roughly 35 seconds on the last 739 attempts. Other scans spent most of their time reading without any reported I/O errors. Three examples do not identify the distribution of 665 failures. Keep the deadline and surface both timings and bounded error totals. Recheck performance on the field filesystem before drawing a conclusion about search throughput.

## RF-061

Repeated log queries reproduced their own matching content in the log. Reading a filtered tail must not feed that payload into subsequent reads, even when full response logging is enabled. Keep usage and size telemetry.
