# Phase 6: Recommendation Decisions and Interest

## Goal
Members see their small set of recommendations in the app and can pass, save, or show interest. The server checks every action.

## What exists today

| Area | In place |
| --- | --- |
| Hosting | ASP.NET Core server, Blazor WebAssembly client, shared contracts, PostgreSQL, cookie sign-in. |
| Eligibility | `AccountEligibilityService` (one account) and `MatchEligibilityService` (a pair, including blocks and intents). |
| Matching | Scoring, coverage, and up to three shared categories. Labels are translated in `MatchingResource`. |
| Batches | `CandidateScreeningService`, `RecommendationBatchService` (per-viewer database lock), and `RecommendationBatchWorker`. The worker is off unless `Matching:StartRecommendationWorkerAtLaunch` is `true`. |
| Reading | `GET api/recommendations`, `/current`, and `/availability`. |
| Data | `RecommendationItem.Decision` and `DecidedAt`; `ContactRequest`, `Conversation`, `UserBlock`, `UserReport`. |
| Client | An authorized recommendation page, typed client, English/French resources, and desktop/mobile navigation support pass and save. Interest is not exposed yet. |

Passing, saving, and interest need no new tables or columns.

## Fix before adding decisions

### 1. Returning interest: contact-history fix implemented
Previously any contact request between two people removed them from each other's recommendations. Screening, batch creation, and reading now use these rules:
- A pending, unexpired request **from the candidate to the viewer** does not exclude the candidate.
- Every other contact request, in either direction, still excludes the candidate, including when another request is active.
- A request expiring at or before the current time, or missing `ExpiresAt`, is not an active incoming request.
- Safe recommendation cards return `HasIncomingInterest` so the eventual client can show that the candidate sent a request. There is no request inbox or notification UI yet.
- In a new batch, people with a pending request to the viewer go first, within the normal daily limit. They must still pass every other check. Batch creation rechecks priority and contact history after taking its lock.

This replaces the earlier Phase 5 rule that excluded all contact history.

### 2. Incoming-request threshold: implemented
- At the configured rolling seven-day threshold, new recommendation batches **for that member** are paused. Generation resumes once the count falls below the threshold and all other requirements are met.
- Existing safe recommendations remain available, including cards with incoming interest. The threshold alone does not remove a member from other people's recommendations or make either person ineligible for matching.
- The threshold does not reject new incoming requests. One-sided request creation is implemented behind the disabled interest endpoint; Phase 7 must preserve this rule when adding mutual acceptance.
- `RecipientCapacityReached` remains in the account status to explain why generation is paused. `IsEligibleForDiscoverability` excludes this flag, while `IsEligibleForRecommendationGeneration` includes it. The obsolete `RemoveRecipientFromDiscoverabilityAtCapacity` setting is removed.
- The count continues to include requests in every state created in the past seven days, using `Contact:MaxInboundPerRolling7Days` as the threshold. Other eligibility and safety rules remain in force.

### 3. List API gaps: implemented
- Invalid unseen cleanup uses the same transaction-scoped viewer lock as batch creation, then reloads and rechecks the viewer, item decision, and pair before deletion. Unsafe saved items remain stored but hidden.
- `GET api/recommendations` and `/current` accept `?culture=en|fr` (default `en`); unsupported cultures return 400. Category names use that language rather than the server's UI culture.
- Cards return the `Potential`, `Good`, or `Strong` label code using `MatchLabelHelper`, shared with `MatchExplanationService`. The future client should translate these codes with `MatchingResource`.
- Cards use the recommendation item ID, not the candidate user ID. `Recommendations` is the only list property.
- PostgreSQL and HTTP tests cover retrieval, localization, privacy, ownership, and cleanup coordination.

## Decision rules

| Current | Allowed next |
| --- | --- |
| Unseen | Saved, Passed, Interested |
| Saved | Passed, Interested |
| Passed | Final |
| Interested | Final in this phase (cancelling is Phase 7) |

- Sending the same decision again succeeds and changes nothing.
- A different decision on a final item is rejected.
- "Current" means Unseen or Saved. Items have no separate expiry; list cards include `IsSaved`.
- Screening and batch creation exclude `Interested` items as well as current and passed items.
- A pass is permanent and private. It does not change the other person's pending request, which simply expires.
- A member can save up to `Matching:MaxSavedRecommendations` items (default 9). All stored saved items count, even if currently hidden; passing an available saved item frees a place.
- When the limit is reached, a member can confirm clearing unavailable saved items. The server permanently passes only unavailable saved items without exposing their identities or the reason; available saved items remain unchanged.

## API

All endpoints are in `RecommendationsController`, require sign-in, and take the viewer from the cookie only.

| Endpoint | Effect |
| --- | --- |
| `POST api/recommendations/{itemId}/pass` | Mark Passed (implemented) |
| `POST api/recommendations/{itemId}/save` | Mark Saved (implemented) |
| `POST api/recommendations/clear-unavailable-saved` | Permanently pass unavailable saved items for the signed-in member (implemented) |
| `POST api/recommendations/{itemId}/interest` | Mark Interested and record the request (implemented, disabled by default) |

- All decision endpoints require `[ValidateAntiForgeryToken]`.
- `Matching:EnableRecommendationInterest` defaults to `false`; the interest endpoint returns 503 `interest_not_available` while disabled. Enable it only in isolated tests until Phase 7 can accept incoming interest and create a conversation.
- The `recommendation-decisions` rate limit permits 30 requests per minute per signed-in user. It is separate from the `verification` limit.
- Successful decisions return `RecommendationDecisionResponse(Guid ItemId, string Decision)`.

| Status | Meaning |
| --- | --- |
| 200 | Decision applied, or already in that state |
| 204 | Unavailable saved-item cleanup completed (no identities or counts returned) |
| 401 | Not signed in |
| 400 | Missing or invalid antiforgery token |
| 404 | Item does not exist or belongs to someone else |
| 409 | `unavailable`, `already_decided`, `saved_limit_reached`, or `pending_limit_reached` |
| 429 | Too many requests |
| 503 | Interest is disabled |

Return `unavailable` for every block, pause, suspension, or opt-out, so the reason stays private. The incoming-request threshold alone must not reject an action.

## Server logic

`RecommendationDecisionService` implements pass, save, and interest under `MeetCampus/Features/Recommendations/Services/`. The interest endpoint is disabled by default pending Phase 7.

1. Find the item by item ID **and** viewer ID. Return 404 if none.
2. Start a transaction.
3. Lock both members using the existing recommendation lock, always in ID order. This stops clashes with batch creation, stops two people creating separate requests at once, and protects both limits.
4. Reload the item and apply the decision rules.
5. Check again that both accounts are eligible, there is no block, intents match, and contact history allows it.
6. Set `Decision` and `DecidedAt` using `TimeProvider`.
7. Save and commit.

The lock is shared with batch creation and unseen cleanup. Eligibility-changing writes do not yet acquire it, so they can still race with a decision; coordinate those writes before release. Phase 9 blocking must use it too.

### Extra steps for interest
1. Pick a shared intent in this order: study partner, activity partner, friendship, dating. Both IDs on the request are that intent.
2. If the other person already has a pending request to the viewer, do not create a second one. Phase 7 accepts that request and creates the conversation.
3. Otherwise, check the sender has fewer than `MaxPendingOutbound` unexpired pending requests.
4. Do not reject a request because the recipient has reached the incoming threshold.
5. Add a `Pending` request with `ExpiresAt` set from `PendingExpiryDays`.

Phase boundary: this phase creates pending requests and enforces the outbound limit. The incoming threshold only pauses batch generation. Phase 7 handles accept, expiry processing, cancel, and conversations. Until Phase 7 fills step 2, only record the viewer's `Interested` decision in that case. The endpoint must remain disabled and the interest button hidden from real users until then.

## Client

Pass/save UI and typed client are implemented. The user confirmed that the browser checks passed on 2026-12-30. The interest button remains deferred until Phase 7.

Under `MeetCampus.Client/Features/Recommendations/`:
- `HttpClients/IRecommendationClient.cs` and `RecommendationClient.cs`, registered in `MeetCampus.Client/Program.cs`.
- `Pages/Recommendations.razor` at `/recommendations`, with `[Authorize]`.
- `Components/RecommendationCard.razor`.
- `Resources/RecommendationsResource` in English and French. Reuse the match labels in `MatchingResource`.

Also:
- Move the antiforgery token code from `AuthClient` into `Shared/` so both clients use it.
- Add the page link to the desktop and mobile menus.

The page needs these states:

| State | Shows |
| --- | --- |
| Loading | Loading indicator |
| Not eligible | Short message and a link to `/onboarding/status` |
| Empty | "No recommendations right now" |
| List | All current cards, saved ones marked; no paging or swiping |
| Error | Message and retry button |

Each card shows the candidate's display name and avatar, plus the saved and incoming-interest indicators and actions. Opening the card displays the school, match details, and additional photos in a keyboard-accessible modal.
- A missing display name defaults to the first part of the email's local part before a period, with its first letter capitalized (up to 80 characters). Members can change it in profile setup.
- Show a clear indicator when `HasIncomingInterest` is true.
- Ask for confirmation before passing.
- Prevent repeated requests and disable decision buttons while details load; keep the opener focusable so focus can return after closing the modal.
- Remove the card after pass or interest. Keep it, marked, after save.
- On `unavailable`, reload the list and show a general message.
- Use DaisyUI, real buttons with clear labels, visible focus, and announce results to screen readers.

## Card photos and details

The avatar uses `GET api/recommendations/{itemId}/image`. The modal loads fresh details from `GET api/recommendations/{itemId}/details` and additional photos from `GET api/recommendations/{itemId}/images/{imageId}`. Every request rechecks ownership, current decision, and pair safety. Image data comes from Garage through the server; responses use `Cache-Control: private, no-store` and do not expose storage keys or signed links.

The `DisplayName` property is non-nullable, and the current initial migration creates it as non-nullable `varchar(80)`. For any existing database without this column, the user must manage the schema update and backfill existing rows from the first email segment before enforcing non-nullability. New profiles and eligibility checks fall back to the same email-derived default when the stored name is blank, and members can save a replacement name.

## Block and report
Phase 9 builds these and adds them to the card. Do not show buttons that do nothing. Both must exist before a pilot release.

## Build order
Each step is a separate change.

| Step | Work | Done when |
| --- | --- | --- |
| 1 | List API gaps (implemented) | Retrieval tests pass in both languages |
| 2 | Contact history and incoming limit rules (implemented) | A and B can still see each other after A's request |
| 3 | Pass and save API (implemented) | Decision and lock tests pass |
| 4 | Typed client and page with pass and save (implemented; browser checks passed) | All page states work by hand |
| 5 | Interest API (implemented, disabled); interest button deferred until Phase 7 | Limit and simultaneous-request tests pass; do not enable before Phase 7 |
| 6 | Compact card, protected photos, and details modal | Only the owner of a safe item can load its details and photos; confirm the target database schema is current |

The modal's Enter, Tab, Shift+Tab, Escape, and focus-return behavior was checked in headless Edge. The user confirmed that the remaining browser checks passed on 2026-12-30.

To try it locally, set `Matching:StartRecommendationWorkerAtLaunch` to `true` so batches are created.

## Tests

Use PostgreSQL Testcontainers, plus at least a few full HTTP tests so routing, sign-in, antiforgery, and controller creation are covered.

- Another member's item returns 404 and is unchanged.
- Signed-out requests and requests without a token are rejected.
- Blocked, ineligible, and non-current items cannot be changed.
- Every allowed and rejected move in the decision table, including repeats.
- A passed person is never recommended again.
- Two interest clicks create one request.
- A and B showing interest at the same time creates one request.
- Parallel requests cannot exceed the outbound limit; reaching the incoming threshold does not reject requests.
- A decision running beside batch creation leaves correct data.
- A member at the incoming threshold can still see cards and return interest; their batch generation resumes when the count falls below the threshold.
- Responses contain no scores, emails, answers, candidate IDs, storage keys, or private reasons.

The existing test project renders basic page states in English and French. The user confirmed that browser checks passed on 2026-12-30.

## Decisions needed

| Question | Suggested default |
| --- | --- |
| What name is shown? | The member's saved display name, or the email-derived default until they save one. |
| Which intent is used when two are shared? | Study partner, then activity partner, friendship, dating; used by the disabled interest API. Confirm before enabling, or let the member choose. |
| Show a conversation starter? | Not yet. Profiles do not store one. |
| Show the school? | Yes. |

## Exit criteria
- A member can see, save, pass, and show interest from the app, in English and French, using only the keyboard.
- Server tests above pass, and the solution builds.
- No private matching data or reasons reach the browser.
