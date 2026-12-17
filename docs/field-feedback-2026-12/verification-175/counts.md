# Search limits, counting and coverage

[Task index](README.md) · RF-021, RF-059, RF-002/006

Accepted locally on 2026-12-17. [Validation](validation.md)

Keep the normal capped search fast. State the lower bound at the limit and the reason for incomplete coverage even on a hit. Add optional countOnly to search_code, counting matching lines past maxResults without retaining result rows. Preserve scope, filters, case, cancellation, timeouts, legacy zero-file reporting and partial errors. Support both existing engines with consistent line semantics and test them. Use a short scope summary on large root sets. Never suppress legitimate partial flags or claim office filesystem timings. Own UtilityTools search methods only, search services including ripgrep, and search tests.
