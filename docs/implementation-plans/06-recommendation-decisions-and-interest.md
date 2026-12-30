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
| Client | No recommendation page or typed client. Shared HTTP code is in `MeetCampus.Client/Shared/`. |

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
- The threshold does not reject new incoming requests. Request creation and returning interest are not implemented yet; those operations must follow this rule when added.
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
- "Current" means Unseen or Saved. Items have no separate expiry.
- Screening must also exclude `Interested` items.
- A pass is permanent and private. It does not change the other person's pending request, which simply expires.

## API

All endpoints are in `RecommendationsController`, require sign-in, and take the viewer from the cookie only.

| Endpoint | Effect |
| --- | --- |
| `POST api/recommendations/{itemId}/pass` | Mark Passed |
| `POST api/recommendations/{itemId}/save` | Mark Saved |
| `POST api/recommendations/{itemId}/interest` | Mark Interested and record the request |

- Require `[ValidateAntiForgeryToken]`.
- Add a `recommendation-decisions` rate limit per signed-in user, starting at 30 per minute. Do not reuse the `verification` limit.
- Return `RecommendationDecisionResponse(Guid ItemId, string Decision)`.

| Status | Meaning |
| --- | --- |
| 200 | Saved, or already in that state |
| 401 | Not signed in |
| 400 | Missing or invalid antiforgery token |
| 404 | Item does not exist or belongs to someone else |
| 409 | `unavailable`, `already_decided`, or `pending_limit_reached` |
| 429 | Too many requests |

Return `unavailable` for every block, pause, suspension, or opt-out, so the reason stays private. The incoming-request threshold alone must not reject an action.

## Server logic

Add `RecommendationDecisionService` under `MeetCampus/Features/Recommendations/Services/`.

1. Find the item by item ID **and** viewer ID. Return 404 if none.
2. Start a transaction.
3. Lock both members using the existing recommendation lock, always in ID order. This stops clashes with batch creation, stops two people creating separate requests at once, and protects both limits.
4. Reload the item and apply the decision rules.
5. Check again that both accounts are eligible, there is no block, intents match, and contact history allows it.
6. Set `Decision` and `DecidedAt` using `TimeProvider`.
7. Save and commit.

Move the lock out of `RecommendationBatchService` into one small shared class. Phase 9 blocking must use it too.

### Extra steps for interest
1. Pick a shared intent. Both IDs on the request are that intent.
2. If the other person already has a pending request to the viewer, do not create a second one. Phase 7 accepts that request and creates the conversation.
3. Otherwise, check the sender has fewer than `MaxPendingOutbound` unexpired pending requests.
4. Do not reject a request because the recipient has reached the incoming threshold.
5. Add a `Pending` request with `ExpiresAt` set from `PendingExpiryDays`.

Phase boundary: this phase creates pending requests and enforces the outbound limit. The incoming threshold only pauses batch generation. Phase 7 handles accept, expiry processing, cancel, and conversations. Until Phase 7 fills step 2, only record the viewer's `Interested` decision in that case. Do not release the interest button to real users before then.

## Client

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

Each card shows the match label, how much both people answered (as a percentage), up to three shared categories, the school, and the actions.
- Show a clear indicator when `HasIncomingInterest` is true.
- Ask for confirmation before passing.
- Disable a card's buttons while its request runs.
- Remove the card after pass or interest. Keep it, marked, after save.
- On `unavailable`, reload the list and show a general message.
- Use DaisyUI, real buttons with clear labels, visible focus, and announce results to screen readers.

## Card photo

Add `GET api/recommendations/{itemId}/image`. Run the same ownership and safety checks, then send the avatar through the server from Garage with `Cache-Control: private, no-store`. This needs a download method on `S3ProfileImageStorage`. Do not send the storage key or a storage link to the browser.

## Block and report
Phase 9 builds these and adds them to the card. Do not show buttons that do nothing. Both must exist before a pilot release.

## Build order
Each step is a separate change.

| Step | Work | Done when |
| --- | --- | --- |
| 1 | List API gaps | Retrieval tests pass in both languages |
| 2 | Contact history and incoming limit rules | A and B can still see each other after A's request |
| 3 | Pass and save API | Decision and lock tests pass |
| 4 | Typed client and page with pass and save | All page states work by hand |
| 5 | Interest API and button | Limit and simultaneous-request tests pass |
| 6 | Card photo | Only the owner of a safe item can load it |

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

There is no component test project. Check the page by hand unless adding one is approved.

## Decisions needed

| Question | Suggested default |
| --- | --- |
| What name is shown? Profiles have no display name, which `mvp-spec.md` requires. | Add `DisplayName` to the profile before release (Phase 3 work; you manage the migration). Never derive it from email. |
| Which intent is used when two are shared? | Study partner, then activity partner, friendship, dating. Confirm this, or let the member choose. |
| Limit on saved items? | 9, the same as the unseen limit. |
| Show a conversation starter? | Not yet. Profiles do not store one. |
| Show the school? | Yes. |

## Exit criteria
- A member can see, save, pass, and show interest from the app, in English and French, using only the keyboard.
- Server tests above pass, and the solution builds.
- No private matching data or reasons reach the browser.
