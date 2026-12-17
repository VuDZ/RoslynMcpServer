# Explain slow and incomplete managed scans

[Task index](README.md) · RF-002, RF-006, RF-059

Accepted locally on 2026-12-17. [Validation](validation.md)

For a managed scan with a timeout or I/O errors, show scan ID, elapsed wall time and accumulated traversal and read time in the result. Label parallel work explicitly because it can exceed elapsed time. When the number of I/O failures exceeds the existing three examples, give a bounded summary of counts by exception type and HRESULT plus the exact remaining count if overflowed. Preserve existing file and directory totals, example cap, cancellation, count-only semantics and the fast complete path. Add deterministic regression tests. Own managed scan and search result formatting and tests only. See [field findings](field-findings.md).
