# Phase 7: Mutual Interest, Quotas, and Connections

## Goal
Turn compatible mutual interest into accepted connections with explicit, transaction-safe lifecycle state and outbound capacity enforcement.

## Prerequisites
- Phase 6 complete.

## Increments
1. Implement server-side contact lifecycle transitions for `pending`, `accepted`, `declined` where applicable, `expired`, `cancelled`, and `blocked`.
2. When an eligible counterpart expresses compatible interest, atomically transition mutual pending signals to accepted, create the connection, and create/open one conversation.
3. Enforce maximum pending outbound requests inside a database transaction with concurrency protection. Do not reject new incoming requests because of the rolling-seven-day threshold.
4. At the incoming threshold, pause new recommendation batches for that member; retain existing safe recommendations and discoverability. Resume batches when the count falls below the threshold and all other conditions pass.
5. Implement pending expiration in a background worker with configured lifetime and idempotent processing.
6. Add cancellation/ending behavior and ensure blocks terminate relevant states immediately.

## Privacy rules
- Never disclose the reason a pending request does not become accepted.
- Messaging authorization remains denied until `accepted` and is rechecked later by Phase 8.

## Tests and exit criteria
- Transition tests reject invalid state changes.
- Concurrent integration tests prove the outbound quota cannot be exceeded; reaching the incoming threshold does not reject a new request.
- Tests prove batch pause/restoration, expiry, cancellation, and blocking behavior.
- Tests prove accepted connections require both active compatible signals.
