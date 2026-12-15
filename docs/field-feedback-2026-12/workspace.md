# Workspace state and diagnostics

Accepted locally on 2026-12-15. Tasks 3–4 cover stale evidence and bounded load diagnostics. Test fixtures that change the process directory run in isolation. [Validation](validation.md)

### 3. Explain stale workspace warnings (RF-011)

Distinguish graph changes and possible membership changes. Do not assert that a C# file appeared or disappeared when that is unknown. Record the first available triggering path, reason, event kind and load identity in diagnostics, bound repeated output, and clear evidence on physical reload/reset. Preserve conservative invalidation, synchronization, cache and watcher locking semantics. Test non-C# events, repeated events, and clearing or rearming.

### 4. Bound failed load reports (RF-001)

When a loaded graph has blocking diagnostics, distinguish an available incomplete workspace from an unavailable one. Report the project count, failure and warning counts, useful blocking examples and omitted details within a fixed budget, even without briefOutput. Preserve failure classification, diagnostic guidance, successful-load counts, analyzer admission and incomplete graph semantics. Test mixed and large diagnostics and unavailable workspaces.

Scope includes WorkspaceTools, SolutionManager, related workspace and diagnostic types and their tests.

### Validation follow-up — process working directory

The full Windows run exposed an intermittent failure during plugin host initialization. A workspace-guidance test changed the process working directory and deleted its temporary root during another fixture's host startup. Isolate the test classes that change the working directory in a nonparallel collection. Keep the rest of the suite parallel and rerun the affected classes and the full suite.
