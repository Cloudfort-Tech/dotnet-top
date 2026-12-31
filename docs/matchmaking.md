# Matchmaking

This page is for the developer wiring a queue into a game: what a queue definition accepts,
what a join body means, the three phases a search passes through, and exactly what
`WaitForMatchAsync` does on your behalf — including the parts where it deliberately does not
retry. Top pairs players and hands back a code. It does not run the match, seat the teams, or
judge the result; your backend owns all three, and only your backend reports the outcome.

## The shape of it

```
backend   RegisterQueueAsync()   →  a queue definition, persisted, no expiry
client    JoinQueueAsync()       →  202 queued + a position
matcher   server-side loop      →  pairs players, writes a code, drops them from the queue
client    GetMatchStatusAsync()  →  waiting | matched | idle, then reads match.code
backend   GetMatchAsync()        →  the roster, then ReportMatchAsync() to move the ratings
```

Every route below is asserted path-by-verb in `TopClientTest.CallsTheRoutesTheServiceExposes`
against `internal/api/match_handler.go:29-37`.

## RegisterQueueAsync — the queue definition

`POST /v1/games/{game}/queues`, game key only (`match_handler.go:44`), answers `201` with the
stored `QueueConfig` — defaults already filled in, so read the answer instead of assuming yours.
`QueueInput` (`Types.cs:365-390`) fields and what the server does with them:

| Field | Effect | Default when omitted | Reference |
| --- | --- | --- | --- |
| `queue_id` | the name in every path; id pattern enforced client-side and server-side | required | `match_handler.go:55-58` |
| `name` | display name | `queue_id` | `match_handler.go:63-65` |
| `leaderboard_id` | where ratings are read from, and where results are expected | **`queue_id`** | `models/match.go:86-91` |
| `min_players` | smallest match the matcher will form | `2`, raised to 2, capped at 16 | `queue.go:125-130` |
| `max_players` | largest match; also the party ceiling | `min_players`, capped at 16 | `queue.go:131-136` |
| `default_wait_ms` | the deadline a join inherits, and the `estimated_wait_ms` it reports | `30000` | `queue.go:137-139` |
| `default_rating_range` | the rating window a join starts at | `200` | `queue.go:140-142` |
| `max_rating_range` | the ceiling the window widens to | `default_rating_range * 2` | `queue.go:143-145` |

`min_players` is clamped before `max_players`, so the pair stays ordered — a queue whose min was
above its max would wait for a match it is not allowed to fill (`queue.go:120-123`).

The ratings board must exist before anyone can join. The join reads each player's rating from
`leaderboard_id` (or `queue_id` when that is empty) and fails outright when the board is not
registered:

```
400 ratings leaderboard "ranked-1v1" is not registered for game "piole"; create it before joining
```

(`match_handler.go:181-188`). A player with no row on it is not an error — they seed at 1000, the
service's default rating (`match_handler.go:194-196`, `ranking/elo.go:7`).

```csharp
await top.SaveLeaderboardAsync(new LeaderboardInput { Id = "ladder", Kind = LeaderboardKinds.Elo });
await top.RegisterQueueAsync(new QueueInput
{
    QueueId = "duel",
    LeaderboardId = "ladder",
    MinPlayers = 2,
    MaxPlayers = 2,
    DefaultWaitMs = 15_000,
    DefaultRatingRange = 200,
    MaxRatingRange = 400,        // the window widens with the wait, up to this
});
```

`ListQueuesAsync`, `GetQueueAsync` (→ `{ Config, QueueDepth }`) and `GetQueueStatsAsync` read the
definitions back. An unregistered `queue_id` answers `404 queue is not registered for this game`
on every route that takes one (`match_handler.go:318-330`, `stats_handler.go:44-49`).

## JoinQueueAsync — the join body

`POST …/queues/{queue_id}/join`, answers `202` with a `JoinResponse`: `status` (`"queued"`),
`queue_id`, `position` (1-based FIFO, counted after the write), `queue_size`, and
`estimated_wait_ms` — which is the queue's `default_wait_ms`, a declared number, not a
measurement (`match_handler.go:169-175`).

What the service does with each `JoinRequest` field (`Types.cs:428-450`):

| Field | Rule | Reference |
| --- | --- | --- |
| `player_id` | required, id pattern; the SDK fills it from a player token, and `WaitForMatchAsync` resolves it before sending | `match_handler.go:131-134` |
| `username` | cleaned (control characters dropped, trimmed, 32 runes) and stored on the entry | `match_handler.go:155` |
| `max_wait_ms` | `<= 0` → queue default; then clamped to at least **1000** and at most **1800000** (30 min) | `queue.go:73-74, 482-494` |
| `rating_range` | `<= 0` → queue default, then capped at `max_rating_range` | `queue.go:497-505` |
| `party_id` | validated only when set; without it the entry is a solo search whatever it claims | `match_handler.go:139-142`, `queue.go:467-477` |
| `party_size` | ignored unless `party_id` is set; below 1 counts as 1 | `queue.go:469-477` |

Party semantics, exactly:

- A party larger than the queue's `max_players` is refused at the door:
  `400 party_size exceeds this queue's max_players` (`match_handler.go:144-147`). Without a
  `party_id` the size is never compared (`queue.go:467-471`), so a solo search cannot be refused
  that way.
- Every member sends the same `party_size`. A different one, or one member too many, is
  `409 party is already full or was queued with another party_size`.
- Whoever knows a `party_id` can join the party: make it random, and give it to the members only.
- An incomplete party waits. The matcher folds queue entries into groups by `party_id` and skips
  a seed that is not complete (`matcher/matcher.go:133-137`, `matcher.go:170`), so two friends
  and a missing third sit out rather than being dealt apart.
- A matched `Match` carries `party_ids` parallel to `players` — one entry per player, empty
  string for a solo search — which is how a team game keeps a party on one side
  (`Types.cs:486-488`). A player token sees its own party id and `other-party-1`, `other-party-2`, …
  for the others; the game key sees the real ids.
- A player waits in one queue per game at a time: a second join clears the membership left in the
  previous queue and abandons any code they still held (`queue.go:236-252`).

`LeaveQueueAsync(queueId, playerId = null)` is the way out — `DELETE …/leave` with `player_id` as
a query parameter (`TopClient.cs:251-253`), answer `{ "status": "left" }`
(`match_handler.go:200-230`). A missing or illegal id is `400 player_id is required`
(`match_handler.go:217-220`).

## The phases

`GetMatchStatusAsync(playerId = null)` hits `GET /v1/games/{game}/match-status` once and returns
a `MatchStatus` in one of three shapes (`Types.cs:505-525`, `match_handler.go:235-283`). A
player token may only ask about its own account — the answer carries a code — and gets
`403 this player token belongs to another account` otherwise (`match_handler.go:246-249`).

| `Status` | Fields present | Meaning |
| --- | --- | --- |
| `MatchPhases.Waiting` | `QueueId`, `Position`, `QueueSize`, `WaitMs` | still in the queue; `WaitMs` is time since the join |
| `MatchPhases.Matched` | `QueueId`, `Match` | the whole pairing is inlined; no position or wait fields |
| `MatchPhases.Idle` | none of the above | not queued, past `max_wait_ms`, or the code expired |

`matched` is checked first and wins: a player who holds a live code gets it back even though
their queue entry is gone (`match_handler.go:251-261`). Every field but `status` can be absent on
the wire, which is why the C# record makes them nullable — a `waiting` answer in the first
millisecond can legitimately lack fields, so read them with a fallback.

## WaitForMatchAsync

```csharp
var match = await player.WaitForMatchAsync(
    "duel",
    new JoinRequest { MaxWaitMs = 20_000, PartyId = "squ-42", PartySize = 2 },
    timeout: TimeSpan.FromSeconds(25),      // how long the poll loop runs
    interval: TimeSpan.FromSeconds(1),      // poll spacing
    onStatus: new Progress<MatchStatus>(s => DrawTimer(s.WaitMs)),
    cancellationToken: ct);
JoinRoom(match.Code);
```

Step by step, from `TopClient.cs:282-354`:

1. **Validate `queue_id` locally.** An illegal id throws `ConfigException` before anything is
   sent (`TopClient.cs:293`).
2. **Resolve the account first.** `Player(request.PlayerId)` fills `player_id` from the client's
   token, or throws `ConfigException: player_id is required: pass it, or build the client with a
   player token` with nothing sent (`TopClient.cs:298,385-393`;
   `WaitForMatchTest.AGameKeySearchMustNameTheAccount`). A game key must name the account
   explicitly; the resolved id is written into the join body and reused for every poll.
3. **Set the budget**: `timeout`, else the join's `MaxWaitMs`, else
   `DefaultMatchWait = 60 s` (`TopClient.cs:31-32,302-304`). The budget is deliberately *not*
   the server's clamped value: pass `MaxWaitMs = 7_200_000` and the service caps the entry at
   1 800 000 while the loop would keep polling for two hours — bound it with `timeout` too if you
   want both capped. A `timeout` without a `MaxWaitMs` is also sent as `max_wait_ms`, so the
   service searches for as long as the caller waits.
4. **Join once.** The join is never retried: a fresh join stamps `joined_at` afresh and puts the
   player back at the tail of the FIFO set (`queue.go:218, 255`), so replaying it loses their
   place. A refused join (`404` unregistered queue, `400` oversized party, `403` wrong scope)
   throws at once — nothing was joined, so there is nothing to leave
   (`WaitForMatchTest.StopsAtOnceWhenTheJoinIsRefused`).
   A join that fails without a clear refusal (a 5xx, a dropped connection, an answer that is not
   Top's) may have gone through, so the client leaves the queue before it rethrows
   (`WaitForMatchTest.LeavesWhenTheJoinMayHaveGoneThrough`).
5. **Poll `GetMatchStatusAsync`** every `interval` (default `DefaultPollInterval = 1 s`,
   `TopClient.cs:28-29`). Each *successful* poll is reported to `onStatus` — an
   `IProgress<MatchStatus>`; failed polls report nothing. A `matched` status with a match returns
   the `Match` (`TopClient.cs:325-333`).
6. **Failures split by kind.** A `NetworkException` or an `ApiException` with `IsTransient`
   (5xx) or a `ResponseException` is waited out, because the player stays queued while Top is briefly unreachable
   (`WaitForMatchTest.WaitsOutATransientOutage`). Any other `ApiException` — a 4xx — ends the
   search at once, and it is rethrown as-is, not turned into a timeout. An outage that lasts
   until the deadline is rethrown too, after the client has tried to leave the queue (`TopClient.cs:315-323`).
7. **At the deadline, or after two `idle` answers in a row: leave, then throw.** Two `idle`
   answers mean the service has ended the search, for example at the queue's own default wait. The client calls `LeaveQueueAsync` with
   `CancellationToken.None` (errors swallowed — a queue that will not take the leave is not worth
   a second error, `TopClient.cs:338-345`, `ATimeoutSurvivesAFailingLeave`), then throws
   `ApiException` with `Status = 408`, a message like `no match in duel within 20000ms`, and
   body `{ "status": "timeout", "queue_id": "duel" }` (`TopClient.cs:350-352`). No Go handler
   ever writes 408; it is SDK-synthesized.
8. **Caller cancellation propagates without unjoining.** Cancelling your `CancellationToken`
   surfaces an `OperationCanceledException` — and the client does *not* try to leave the queue,
   because a cancelled task cannot await the leave (`TopClient.cs:275-276, 283`;
   `WaitForMatchTest.ACancelledSearchPropagates`). If the account must disappear from the pool
   at once, call `LeaveQueueAsync` yourself before cancelling. A queued player stays matchable,
   so this is the one place where the difference between "give up" and "vanish" matters.

Note the two timeouts are different animals: the constructor's `timeout` bounds each *HTTP
request*, the `WaitForMatchAsync` `timeout` bounds the *whole search*, and a hard 4xx from a poll
stops the search without leaving the queue — the entry stays until its own server-side deadline.

## The match code

A pairing is a `Match` (`Types.cs:472-502`): `code`, `game`, `queue_id`, `players`,
`party_ids?`, `avg_rating`, `wait_ms`, `created_at`, `expires_at`. Codes live
`MatchTTL = 60 s` (`queue/queue.go:64-65`), and the SDK's test asserts exactly that gap between
`created_at` and `expires_at`. The code is a room id for your realtime layer — not a credential:
anything beyond "read this roster" is your game's authorization to make.

`GetMatchAsync(code)` reads a code back — for a client that reconnected, mostly, since the happy
path already received the `Match` inside its `matched` status. A game key may read any code; a
player token only a match whose `players` includes it, and everyone else gets the same
`404 match not found or expired` a stale code gives (`match_handler.go:285-313`). Reusing a code
after a minute is a 404: it is gone, indistinguishable from one you were never allowed to see.

## How the pool actually pairs

Server-side behavior the client should assume, not implement: the matcher ticks every 500 ms
(`main.go:120`), claims a leader lease for 3× the tick so replicas do not double-match
(`matcher/loop.go:61-69`, `matcher.go:299`), skips a queue with fewer live entries than
`min_players` (`matcher.go:45, 155`), orders groups by the member that joined first, and grows
each group's rating window as it waits: `base × 1.1^(wait_ms / 5000)`, capped at
`max_rating_range` (`matcher.go:264-273`). An entry past `joined_at + max_wait_ms` stops being
matchable; its Redis TTL is `max_wait_ms + 1 min`, floored at 2 min — a leak guard, not the
deadline (`queue.go:67-72, 507-512`). `GetQueueStatsAsync` answers from the queue's own last
hour: `CurrentDepth`, `AvgWaitMs`, `MaxWaitMs`, `MatchesLastHour`, `Window` as `"1h0m0s"`
(`stats_handler.go:10-11`).

## Common mistakes

1. **Joining before the ratings board exists.** Create it first; `leaderboard_id` defaults to
   `queue_id`, so an un-named queue needs a board with the queue's own id.
2. **Reporting a result with a client token.** `ReportMatchAsync` is game key only.
3. **Sending a party of five to a two-player queue.** `400 party_size exceeds this queue's
   max_players` — and with no `party_id`, the same size is simply not looked at.
4. **Wondering why a party never matches.** `party_size` is what makes an incomplete party
   visible; a `party_id` with no size reads as a solo search.
5. **Polling `match-status` with a token for another player.** Reads of rankings are public;
   reads of someone's search are not.
6. **Assuming a queue-definition change is instant everywhere.** Each instance caches definitions
   for 30 s (`queue.go:82-84`); the instance you registered on refreshes immediately.
7. **Catching the 408 and re-joining in a loop.** The client already left the queue at that
   point; re-joining is a new search with a new FIFO place, so do it deliberately.

## Related

- [leaderboards.md](./leaderboards.md) — the `elo` board, and why only the key moves it
- [errors-and-retries.md](./errors-and-retries.md) — the synthesized 408 and what is retry-safe
- [authentication.md](./authentication.md) — which scopes a join needs
