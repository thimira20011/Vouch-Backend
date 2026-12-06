# Idempotent match acceptance

Step 15 makes daily match responses explicit, idempotent, cycle-bound, and safe under concurrent retries and simultaneous participant acceptance. Apply `20261206133138_IdempotentMatchAcceptance` through the explicit [database upgrade procedure](database-operations.md) before running this version.

## API contract

`POST /api/matches/{matchId}/respond` with `{ "accept": true | false }` requires an active verified/onboarded session and returns `Cache-Control: no-store` with a typed response:

```json
{
  "matchId": "...",
  "state": 1,
  "conversationId": null,
  "message": "Acceptance recorded. Waiting for your match to respond."
}
```

| `state` value | Name | Meaning | `conversationId` |
|---|---|---|---|
| `1` | `Pending` | Caller accepted; waiting for the other participant. | `null` |
| `2` | `Mutual` | Both participants accepted; the single conversation is unlocked. | Existing or newly created conversation GUID |
| `3` | `Rejected` | Declined for this cycle (terminal). | `null` |

`GET /api/matches/today` also returns `Cache-Control: no-store` and includes `resultingConversationId` on `DailyMatchDto` once mutually accepted.

## Permissions, cycle validity, and state transitions

Every response executes inside a transaction holding the campus row lock and match row lock (`Campuses -> Matches` `FOR UPDATE`) before evaluating state:

1. **Authorization and eligibility first:** The caller must be an active, verified, onboarded, non-soft-hidden member on the match's campus and a participant (`UserA` or `UserB`). The peer must also be active, verified, onboarded, on the same campus, not soft-hidden, and unblocked in both directions. Outsiders, foreign-campus callers, blocked peers, soft-hidden accounts, incubation accounts, and unknown match IDs receive HTTP 403 (`EligibilityException`) without leaking match status; suspended or deletion-requested accounts fail closed (HTTP 401 on authenticated requests).
2. **Cycle validity on every response:** Matches with `Status == Expired` or `CycleDate != today` (using the injected `TimeProvider` UTC date until Step 16 introduces campus-timezone scheduling) fail with HTTP 409 for both accept and decline requests.
3. **Terminal rejection:** Declining a `Pending` match transitions it to `Rejected` and creates no conversation. Repeating `accept: false` is idempotent (`200 OK`, `Rejected`). Any subsequent `accept: true` by either participant fails with HTTP 409.
4. **Idempotent acceptance and single conversation:**
   - First `accept: true` records the caller's flag and returns `Pending` (`conversationId: null`). Repeating it before the partner responds remains `Pending` with zero conversations.
   - Second `accept: true` transitions the match to `Accepted`, creates exactly one `Conversation` (`SourceMatchId = match.Id`), links `Matches.ResultingConversationId`, and returns `Mutual` with that `conversationId`.
   - Repeating `accept: true` (sequentially or in parallel) by either participant after mutual acceptance returns `Mutual` with the same `conversationId` and never creates additional conversations.
   - Attempting `accept: false` after mutual acceptance fails with HTTP 409 without disturbing the conversation.
5. **Cache invalidation:** Every completed response invalidates the match cache for both participants so subsequent `GET /api/matches/today` calls reflect the new status and `resultingConversationId`.

## Database invariant and upgrade

Migration `20261206133138_IdempotentMatchAcceptance` adds:

- `Conversations.SourceMatchId` (nullable `uuid`) with foreign key `FK_Conversations_Matches_SourceMatchId` (`ON DELETE SET NULL`) and unique index `IX_Conversations_SourceMatchId`.
- Unique index `IX_Matches_ResultingConversationId` on `Matches.ResultingConversationId`.

Before creating the unique indexes and foreign key, the migration clears any dangling `Matches.ResultingConversationId` references, deduplicates any historical duplicate conversation pointers (keeping the earliest match), and backfills `Conversations.SourceMatchId` from existing accepted matches. `Down` drops the foreign key, unique indexes, and `SourceMatchId` column cleanly. Daily match generation, campus-local scheduling, and cache versioning across generation remain Step 16.
