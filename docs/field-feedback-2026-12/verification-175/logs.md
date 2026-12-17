# Prevent repeated log tail amplification

[Task index](README.md) · RF-061

Accepted locally on 2026-12-17. [Validation](validation.md)

Keep returned log content out of the server log for both read_log_tail and tail_tool_log, including when a filter is used. Retain normal success and failure telemetry, names and timing without duplicating payloads or filters that could match subsequent reads. Preserve the client-facing result. Add regression tests with synthetic input and captured logging. Do not remove ordinary diagnostics from other tools. Own log-tail code in UtilityTools, the narrow telemetry path and relevant tests.
