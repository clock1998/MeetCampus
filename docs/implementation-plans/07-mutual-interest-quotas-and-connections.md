# Phase 7: Mutual Interest, Quotas, and Connections

## Goal
Turn compatible mutual interest into an accepted connection and an open conversation. Show incoming requests in a dedicated list, limit each member's awaiting requests, and let either member end a connection. Enforce limits and safety on the server.

## Current starting point

- There is no existing application data to preserve or migrate. The current schema and implemented behavior still need to be updated for the new rules.
- Phase 6 lists recommendations and supports pass and save. The user confirmed its browser checks passed on 2026-12-30. The interest button is not present.
- `RecommendationDecisionService` already creates a one-sided `ContactRequest` and enforces the outbound limit while holding transaction-scoped recommendation locks for both members. An incoming unexpired request is allowed, but returning interest currently records only the recommendation decision; it does not accept the request or create a conversation.
- `POST api/recommendations/{itemId}/interest` exists behind `Matching:EnableRecommendationInterest`, which defaults to `false`. Keep it disabled until the features and release checks below are complete.
- `AccountEligibilityService` already pauses batch generation at the incoming threshold without removing discoverability or rejecting incoming requests. Existing safe recommendations remain visible.
- `ContactRequest` stores the two members, intents, state, expiry, and optional conversation ID. `Conversation` stores the two members and open/closed times. There is no separate connection entity or contact API. Current contact states are `Pending`, `Accepted`, `Expired`, `Cancelled`, and `Blocked`.
- The database has a filtered unique index for active requests in the same direction and a unique index on the ordered conversation columns. Neither index alone prevents a reversed pair or two active requests in opposite directions.
- `RecommendationViewerLock` serializes batch and decision work per member, but profile, account, questionnaire, image, and other eligibility-changing writes do not consistently use it. A recheck under the lock is not sufficient until competing writers follow the same protocol.

## Scope and suggested MVP rules

- When A shows interest in B, create one pending request. A must no longer appear in B's recommendations, including cards generated earlier; instead B can see the request in a dedicated incoming-request list. B accepts it there to create a connection and one open conversation. Do not create a second request or a separate connection table.
- Each recipient has a configurable maximum number of awaiting incoming requests; propose `Contact:MaxPendingInbound` with a default of 50. At capacity, exclude the recipient from other members' recommendations, not from using their own recommendations or accepting requests. Restore discoverability when the count falls below the limit and other eligibility requirements are met.
- `ExpiresAt > now` is active. At or after expiry a request cannot be accepted or count against capacity, even if the worker has not run. Use `TimeProvider` for transition and expiry checks.
- Keep the existing intent priority: study partner, activity partner, friendship, then dating. On acceptance recheck that the stored request intent is still selected and compatible for both members, rather than silently accepting a different intent. Confirm this product rule before enabling interest.
- An outgoing request cannot be withdrawn by its sender. Either participant can end an accepted connection. Expired, ended, and blocked contacts remain history; the current screening rule excludes pairs with contact history, so this plan does not allow resending or reopening.
- Do not add a decline action as part of this change. A recipient can leave a request awaiting a response until it expires. Do not reveal private reasons when a request becomes unavailable.
- Phase 7 creates and closes conversation records; it does not implement chat, notifications, or message history. Phase 8 owns those features. Phase 9 owns the block/report UI and moderation workflow; Phase 7 supplies the atomic contact termination operation those features must use.

These rules replace Phase 5 and Phase 6's incoming-request prioritization and rolling seven-day threshold. Those plans describe the behavior already implemented, not the desired Phase 7 behavior.

## Feature 1: Contact lifecycle and shared locking

**Goal:** make every contact transition explicit and safe under concurrent requests.

1. Add a contact feature under `MeetCampus/Features/Contact/Services/` for the shared transition rules. Keep EF entities in `MeetCampus/Data/Contact/`; expose contracts only through `MeetCampus.Contracts`.
2. Use these transitions; update `UpdatedAt` on a real transition. A repeat by an authorized actor succeeds without changing timestamps. A conflicting transition fails without changing data.

   | From | To | Actor and conditions |
   | --- | --- | --- |
   | Pending | Accepted | Recipient accepts through the incoming-request list before expiry; both members and the stored intent still qualify. |
   | Pending | Expired | Worker processes `ExpiresAt <= now`; actions also reject it immediately at the boundary. |
   | Pending or Accepted | Blocked | Atomic block operation by either participant; close any open conversation. |
   | Accepted | Ended | Either participant ends the connection; close its conversation. |

3. Add `Ended` to `ContactState` and remove `Cancelled` if it is no longer needed by the implemented code; there is no historical data requiring it. The state is stored as a string, so check the schema for constraints when deciding whether a schema change is necessary. Do not expose or implement sender withdrawal. `Accepted` must always reference an open conversation; terminal states must not grant messaging access. Do not reopen an ended or blocked conversation.
4. Extract or rename the existing viewer lock only as needed so recommendation and contact operations share the same PostgreSQL transaction-scoped per-member key. Acquire both member locks in the same deterministic order before reloading request, recommendation, eligibility, intent, block, and conversation data. Never take row locks first in one path and advisory locks first in another. Request creation, expiry, ending, acceptance, and the future block writer must use this protocol.
5. Coordinate eligibility-changing writes with acceptance, not just reads. Inventory and update the applicable account lifecycle, profile/intent, image deletion, questionnaire answer, Identity verification, and moderation/block writers. For shared questionnaire definitions or other global eligibility inputs, define a consistent shared/exclusive transaction lock before per-member locks, or another demonstrably equivalent mechanism. Avoid holding database locks across object-storage or other network calls. Recheck under the locks and prove a competing write either commits before the check or waits until the transition commits.
6. Preserve the existing transaction ownership: the recommendation decision, contact state, and conversation write must commit or roll back together. New helpers should participate in the caller's transaction rather than starting nested transactions.

**Done when:** allowed and rejected transitions, actor ownership, repeat calls, and concurrent eligibility-change races are covered by PostgreSQL tests.

## Feature 2: Mutual interest and conversation creation

**Goal:** accept only two active, compatible signals and create exactly one conversation.

1. Keep the existing recommendation item ownership checks, current-decision rules, outbound pending limit, privacy-safe errors, and `TimeProvider` timestamp. Create a pending request and record the sender's interest in one transaction, after checking the recipient's current capacity under the shared locks.
2. Add recipient-owned acceptance through the incoming-request list. Reload the request under both member locks and recheck its state, expiry, sender/recipient, stored intents, both members' eligibility, and blocks in both directions. A recipient at capacity may still accept a request.
3. On acceptance, create one conversation with consistently ordered member IDs, mark the request `Accepted`, and set its `ConversationId` in the same transaction. Retire any pre-existing current recommendation for this pair so it cannot reappear; do not require a recommendation item for acceptance. Acceptance consumes no outbound pending slot. A failure rolls back the entire transition.
4. Preserve idempotency for duplicate clicks and retries without creating another request or conversation. If both members act on previously loaded recommendation cards at once, the first creates a pending request; the other action must not create another request or silently accept it. Return a neutral stale/unavailable result and direct the recipient to refresh the incoming list. Explicitly test retries and inconsistent runtime state; do not silently claim success for an incomplete acceptance.
5. Enforce pair uniqueness in the database, not just in application code. Use a single canonical ordering consistent with PostgreSQL UUID comparison for both inserts and the database constraint. Add an appropriate check/unique constraint for conversation ordering and a cross-direction active-contact uniqueness rule. The current directional filtered index and ordered-column index are not sufficient by themselves.
6. Schema/index changes require a user-managed migration. Document the required constraints; do not generate or edit migration files unless the user explicitly requests it. No data backfill or duplicate cleanup is needed. Keep interest disabled until the migration is applied and verified.

**Done when:** sequential, simultaneous, repeated, expired, incompatible, blocked, and rollback cases produce at most one accepted contact and one open conversation.

## Feature 3: Quotas and batch availability

**Goal:** limit awaiting incoming requests without exposing a member's popularity or private outcomes.

1. Keep `Contact:MaxPendingOutbound` (default 3), counting the sender's pending requests with non-null `ExpiresAt > now` under the sender's transaction lock. Acceptance and logical expiry free an outbound slot; accepting an incoming request needs no new slot. Senders cannot withdraw requests.
2. Replace the rolling seven-day rule and `Contact:MaxInboundPerRolling7Days` with validated `Contact:MaxPendingInbound`, proposing a default of 50. Count all pending requests to the recipient with `ExpiresAt > now`, regardless of whether a request is currently safe to display. Accepted, expired, blocked, and other terminal requests do not count. A pending request with null expiry is invalid: conservatively count it against capacity until an operator resolves it, and report it as described in Feature 4.
3. Check each potential candidate's current incoming capacity before selecting recommendations for a batch, and recheck it before saving selected items. When the count is at or above the limit, exclude that candidate from new batches; do not pause that candidate's own batch solely because they are at capacity. Update account eligibility and status messaging to remove the obsolete rolling-threshold pause. Remove the old incoming-request priority and exclude anyone with an active incoming request to the viewer from the viewer's recommendations.
4. Recheck capacity and contact history when serving existing cards, details, photos, and decisions. Hide an at-capacity candidate's existing unseen and saved cards without permanently passing or deleting them solely for capacity; restore them when capacity becomes available and all other checks pass. Temporarily hidden items still count toward their existing unseen or saved limits, and clearing unavailable saved items must not permanently pass an item solely because its candidate is at capacity. An incoming request must also hide or retire any pre-existing recommendation for that pair, including saved cards, so the sender appears only in the incoming list. Preserve the existing cleanup behavior for independently unsafe items.
5. Recheck the recipient's capacity under the recipient's transaction lock immediately before creating a request, so stale cards and simultaneous sends cannot exceed the limit. Return a general unavailable result without exposing the recipient's count or why they are unavailable. The limit does not prevent the recipient from accepting existing requests.
6. Once acceptance, logical expiry, or another valid terminal transition reduces the count below the limit, the member becomes discoverable again subject to all other rules. Existing temporarily hidden cards can return; new cards appear only in normal future batches. Do not rerun an already completed daily batch or backfill missed days. Verify worker retries and UTC rollover; `Matching:StartRecommendationWorkerAtLaunch` remains an independent setting.

**Done when:** capacity is checked before batch selection and again at request creation; concurrent sends cannot exceed either limit; and tests cover below, at, and above capacity, stale cards, saved-item cleanup, acceptance, expiry, restoration, and normal batch scheduling.

## Feature 4: Expire pending requests

**Goal:** persist expired state reliably without relying on a user opening the app.

1. Add a scoped expiry service and a hosted worker under the contact feature; register them in `MeetCampus/Program.cs`. Propose a validated `Contact:ExpiryWorkerIntervalMinutes` setting, default 5 minutes. Run this worker independently of the recommendation worker; it is safe to run on multiple server instances.
2. Fetch a bounded, ordered page of due request IDs. For each request, begin a transaction, acquire the same ordered member locks, reload it, and change `Pending` to `Expired` only if `ExpiresAt <= now`. Commit each bounded unit of work. Do not hold database locks while waiting between scans.
3. Require an expiry for every new pending request. If a null `ExpiresAt` is encountered at runtime, treat it as invalid data: do not accept it or silently invent a deadline. Report it through structured logging without private personal data.
4. Honor cancellation on shutdown, log failures, and retry on the next scan. Ensure duplicate workers and races with acceptance are harmless and that an outage does not make an expired request acceptable or keep a logically expired request in the capacity count.

**Done when:** deterministic clock tests cover before, exactly at, and after expiry, capacity restoration, worker restart, two workers, and races against acceptance.

## Feature 5: Incoming requests and connections

**Goal:** let recipients review and accept incoming requests and let either participant end a connection, without revealing private unavailability reasons.

1. Add authorized contact APIs and shared response records under `Features/Contact/`. Suggested routes: `GET api/contacts/incoming`, `POST api/contacts/{contactId}/accept`, `GET api/contacts/outgoing`, `GET api/contacts/connections`, and `POST api/contacts/{contactId}/end`. Use the cookie identity, never a caller-provided user ID. Do not add a withdrawal endpoint or control.
2. The incoming list includes the recipient's active, safe pending requests, independent of recommendation batches and their size. Show only the minimum profile and match information needed to decide; use ownership-checked, safety-rechecked contact details and photo access rather than recommendation-item endpoints. Hide unavailable requests without revealing the reason. Do not expose expired requests, another recipient's requests, storage keys, private answers, or exact scores.
3. Restrict acceptance to the recipient and ending to either participant. Use the transition service and common locks. Return 404 for another member's contact, 409 for a conflicting or unavailable state, and repeat-safe success for the same permitted action. State-changing endpoints require antiforgery and a per-user rate limit; sensitive GETs use `private, no-store`.
4. Add `IContactClient` and `ContactClient` in `MeetCampus.Client/Features/Contact/HttpClients/`, registered with the existing base address and shared antiforgery client. Add an authorized contact page with dedicated incoming, outgoing pending, and accepted connection sections; include empty/loading/error states, an accept action, confirmation before ending, and localized English/French resources. Provide accessible buttons, status announcements, keyboard focus, and mobile layouts. Outgoing requests are informational only and cannot be withdrawn.
5. Do not reveal whether a request expired, was ignored, passed, declined, or blocked by the other member. An item that is no longer available simply disappears or shows a neutral result to its sender. Closing a connection must immediately prevent future messaging; Phase 8 will independently recheck that the contact is accepted, the conversation is open, both participants are authorized, and no block or applicable restriction exists.

**Done when:** incoming-list ownership, complete safe results beyond a single recommendation batch, acceptance, no withdrawal control or API, other-user access, duplicate calls, end-versus-accept races, and the localized UI are tested.

## Feature 6: Recommendation interest UI and release gate

**Goal:** let members send interest from recommendations and accept it from the incoming list only when the complete server flow is ready.

1. Extend the existing recommendation typed client with `ShowInterestAsync` using its antiforgery path and existing endpoint. Extend the recommendation response with a server-provided interest-availability flag so the UI can hide the action while `Matching:EnableRecommendationInterest` is false; the endpoint must still enforce the flag independently. Use a shared contract, not client-side configuration. Gate acceptance as well until the full flow is ready.
2. Add a real interest action to `RecommendationCard.razor` and `Recommendations.razor`; remove the incoming-interest indicator from recommendation cards because those requests now appear only in the incoming list. Disable repeated actions and actions during detail loading, remove the card after success, and announce a neutral localized result. Show a localized outbound-limit message for `pending_limit_reached`; reload on `unavailable`, `already_decided`, or 404. Handle 503 and unexpected errors without showing private reasons.
3. Keep the flag false through development and deployment until Features 1–5 and 7, database constraints, safety coordination, tests, and browser checks pass. Only then enable it deliberately in the intended environment. This also completes Phase 6's deferred interest UI criterion.

**Done when:** English/French component and browser tests cover sending interest, incoming-list acceptance, disabled flag, quota and errors, keyboard interaction, and mobile/desktop layouts.

## Feature 7: Block integration boundary

- Provide an internal transactional operation that changes active contacts for a blocked pair to `Blocked` and closes their conversation under the same ordered locks. Test it together with insertion of a `UserBlock` in one transaction so a block cannot race with acceptance.
- No member-facing block or report UI is added in Phase 7. Phase 9 must call this operation as part of the block write and enforce blocks for profile access and messaging. Block records must prevent acceptance and later message authorization; do not claim that a complete block feature exists.

## Verification and release checklist

- Build the affected projects and the solution. Run focused unit and PostgreSQL Testcontainers integration tests; do not use a shared remote database for tests.
- Add HTTP coverage for cookie authentication, ownership, antiforgery, rate limits, flags, response status/shape, and absence of email, candidate IDs, storage keys, scores, answers, private eligibility details, and recipient counts.
- Use separate database contexts and synchronization barriers for real concurrent tests: two-way interest from stale cards, duplicate clicks, inbound and outbound quotas, expiry/accept, end/block/accept, batch creation, and eligibility changes. Assert both database state and public results.
- Verify exact expiry and pending-capacity boundaries with a controlled clock, worker retry and multiple instances, transaction rollback, and database uniqueness constraints. Verify capacity is rechecked at batch selection, card access, and request creation, and discoverability resumes below the limit without rerunning a completed batch.
- Verify the member UI in English and French with keyboard and desktop/mobile layouts. Keep chat disabled until Phase 8 checks authorization on every message operation.
- Before rollout, apply the user-managed migration, replace the rolling-limit configuration, confirm intent priority, and keep interest disabled until all checks pass. No existing-data audit or cleanup is required.

## Exit criteria

- Eligible members can send interest, review all safe active incoming requests in a dedicated list, accept a request, and end an accepted connection; actions are localized and accessible. Senders cannot withdraw requests.
- Mutual interest creates one accepted contact and one open conversation atomically; pending, expired, ended, or blocked contacts cannot grant messaging access.
- Outbound and configurable pending-inbound limits remain correct under concurrency; full recipients are excluded from recommendations and become discoverable again below the limit. Expiry is reliable and idempotent.
- Privacy-safe API, browser, concurrency, and database tests pass, and the solution builds. Interest is enabled only after the release gate above.
