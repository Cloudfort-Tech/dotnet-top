# Leaderboards

This page is for the developer designing the boards of a game: which value kind fits the
question you are asking, what the service does with a reported value, how a weekly board expires,
and which of these calls a player token is even allowed to make. A board is one ranking table
inside one game namespace; `TopClient` only builds the request — the ranking, the value rules and
the counters are computed by the Go service, in Redis, per call.

## The board row

`Leaderboard` (`Types.cs:42-73`) is what `GetLeaderboardAsync`, `SaveLeaderboardAsync` and
`ListLeaderboardsAsync` hand back. The C# properties are PascalCase; the wire names are
snake_case and are what the service stores.

| Field (wire) | Meaning | Grounded |
| --- | --- | --- |
| `id` | the table's name inside the game; must match the id pattern | `handler.go:92-95` |
| `game` | the namespace, taken from the path, never from the body | `handler.go:91` |
| `name` | display name; set to `id` when omitted | `handler.go:96-98` |
| `kind` | how a submitted value becomes the stored value; defaults to `elo` | `models.go:50-52` |
| `direction` | `higher` or `lower`; derived from `kind` when omitted | `models.go:53-59` |
| `season` | free-text label the service echoes back in rankings | `handler.go:185` |
| `ttl_seconds` | expiry of the whole board; absent means keep forever | `models.go:42` |
| `created_at` / `updated_at` | RFC 3339, decoded to `DateTimeOffset` by the SDK | `models.go:43-44` |

## The five kinds, and which direction each ranks

`LeaderboardKinds` names the five values the service accepts (`Types.cs:6-17`,
`models.go:9-13`). `direction` is derived once, at save time, and stored: `time_best` becomes
`lower`, every other kind `higher` (`models.go:53-59`). Passing `Direction` explicitly wins — a
`high_score` board ranked ascending is allowed and the service will not argue.

| `LeaderboardKinds` | Wire `kind` | Derived direction | Fits |
| --- | --- | --- | --- |
| `Elo` | `elo` | `higher` | rating ladders, 1v1 and team |
| `HighScore` | `high_score` | `higher` | arcade, puzzle — personal best |
| `Sum` | `sum` | `higher` | accumulated coins, XP, wins |
| `Latest` | `latest` | `higher` | last run, current level |
| `TimeBest` | `time_best` | `lower` | lap time, survival length |

## How a reported value becomes a stored value

`SubmitScoreAsync` writes to the board's sorted set. What your `value` becomes depends only on
the kind — this is the switch in `internal/store/redis.go:137-154`, verified against the source:

| Kind | Stored value after a submit | Reference |
| --- | --- | --- |
| `elo` | **refused on `/scores`** — see below | `handler.go:279-282` |
| `high_score` | `max(current, value)` — a lower submit is ignored | `redis.go:138-141` |
| `sum` | `current + value` (first submit of a new row stores the value) | `redis.go:146-149` |
| `latest` | `value`, whatever it is | `redis.go:150-151` |
| `time_best` | keeps `current` when `0 < current < value` — lowest wins | `redis.go:142-145` |

An `elo` board rejects scores outright:

```
400 this leaderboard ranks match results, report to /matches
```

(`handler.go:279-281`). That is deliberate: a rating a client could write is not a rating. The
only path onto an `elo` board is `ReportMatchAsync`, which only a game key can call
(`handler.go:324`):

```csharp
var after = await top.ReportMatchAsync("ladder", new MatchSubmission
{
    Players = ["uid-17", "uid-42"],      // 2..16 ids, in the order results come back
    Winner = "uid-17",                   // omit it, or set Draw = true, for a tie
    Duration = 214,
});
foreach (var rating in after.Ratings)    // { PlayerId, Value } — the new ratings
{
    Console.WriteLine($"{rating.PlayerId}: {rating.Value:N0}");
}
```

The server checks 2–16 different players and that the winner is one of them before doing any
arithmetic, and answers `400` otherwise. A draw counts under `Draws` and ends a streak; a player with no row on the board seeds at 1000.

### The optional fields on a score submission

`ScoreSubmission` (`Types.cs:222-244`) carries more than the value, and the counters move on
every accepted submit (`redis.go:172-207`):

| Field | What the service does |
| --- | --- |
| `player_id` | required, id pattern, and never inferred: an absent one is `400 player_id is invalid` (`handler.go:289-292`). `SubmitScoreAsync` fills it from the client's own account when you leave it null |
| `value` | must be `0 … 1e12` or `400 value must be between 0 and 1e12` (`handler.go:293-296`, `handler.go:533`) |
| `won` | `true` increments `wins`, `false` increments `losses`, absent increments neither |
| `streak` | written over the stored streak, and raises `best_streak` when larger |
| `username` | cleaned and stored when non-empty |
| `games` | increments on every submit, win or not |
| `played_at` | unix seconds; becomes the row's `updated_at` when it lies in the past |

`SubmitScoreAsync` returns `201` with the same `PlayerRankResponse` as `GetPlayerRankAsync`,
except `Value`, which is the value that now stands in the ranking — on a `high_score` board that
is your old best, not what you just sent (`handler.go:304-316`).

## Periodic boards are a distinct id, not a flag

A daily, weekly or seasonal board is another leaderboard with its own `id` and a `TtlSeconds`.
The models file says the why outright: periodic boards are
"separate leaderboards with a distinct ID and an optional TTL, so they expire on their own
instead of relying on a reset job" (`models.go:31-33`). There is no cron, no rollover worker, no
`resetLeaderboard` timer — Redis expiry is the reset:

```csharp
await top.SaveLeaderboardAsync(new LeaderboardInput
{
    Id = "weekly-2026-49",                  // next week is weekly-2026-50
    Kind = LeaderboardKinds.Sum,
    TtlSeconds = 604_800,                   // seven days
});
```

`ttl_seconds` is validated at save: more than one year is `400 ttl_seconds must be at most one
year` (cap `60*60*24*366`, `handler.go:103-106`), and a negative value is floored to 0 on the
model (`models.go:60-61`). An unknown kind is `400 unsupported kind` (`handler.go:99-102`).
The period counts from the last save of the board, scores do not extend it, and values, counters and
history expire together with it. After expiry the board is simply gone: `404 leaderboard not found` is the expected answer, not an
outage. Your code picks the id for the current period; minting that id on first write of the week
is a `SaveLeaderboardAsync` away.

`ResetLeaderboardAsync` is a different tool: a game-key call that clears values and counters
while keeping the definition and the match history (`handler.go:485-509`, answer
`{"status":"reset"}`).

## Reading a page

```csharp
var page = await top.GetRankingsAsync("weekly-2026-49", offset: 50, limit: 50);
```

`GetRankingsAsync(id, offset = 0, limit = null)` sends `GET …/rankings` with the query it builds
(`TopClient.cs:179-181`); a null `limit` is omitted and the server decides. What the server does
with each parameter, from `handler.go:164-190`:

| Query | Behaviour |
| --- | --- |
| `offset` | unparseable or negative → `0`; ranks are `offset + i + 1`, so a page starts where you asked |
| `limit` | `<= 0` **or `> 100`** → `50`. A page of 250 comes back as 50, not as 100 |
| `page` | computed as `offset / limit + 1` after the clamp |
| `total` | the size of the whole board, not of the page |

`RankResponse` (`Types.cs:141-169`) carries `LeaderboardId`, `Game`, `Kind`, `Direction`,
`Season`, `Entries`, `Total`, `Page`, `PageSize`. Each `Entry` is
`{ PlayerId, Username?, Value, Rank, Tier?, Wins, Losses, Draws, Streak, BestStreak, Games, UpdatedAt }`.
`Tier` is filled only on an `elo` board, from the rating (`handler.go:245-247`). An empty board
answers `200` with `Entries: []`, `Total: 0`; a board that does not exist answers
`404 leaderboard not found` (`handler.go:514-529`).

## One player's standing

```csharp
var mine = await player.GetPlayerRankAsync("weekly-2026-49");          // token names the account
var rival = await top.GetPlayerRankAsync("weekly-2026-49", "uid-bob"); // reads are public, even with a token
Console.WriteLine($"{mine.Rank}/{mine.TotalPlayers} — top {mine.Percentile:N1}%");
```

The interesting numbers in `PlayerRankResponse` (`Types.cs:172-219`):

- **`percentile`** — `(1 - (rank - 1) / total) * 100`, so rank 1 is `100` (`handler.go:239-243`).
- **`tier`** — `elo` boards only.
- **`streak` / `best_streak` / `wins` / `losses` / `games`** — the counters the game reported on
  score submissions and match reports.
- An unranked player is not an error: `200` with `Rank: 0`, `Value: 0`, `Percentile: 0` and
  zeroed counters — the response only fills rank and percentile when the player is actually on
  the board (`handler.go:224-263`).

## Renaming

`SetUsernameAsync(id, username, playerId = null)` answers `{"status":"ok"}`. The server runs the
name through one rule before storing it (`scope.go:24-38`): characters below `0x20` and `0x7F`
are dropped, the result is trimmed, and it is capped at 32 characters counted as runes — a
Persian name is never cut in half. An empty result is refused:
`400 username must be 1-32 characters` (`handler.go:472-476`). A player token may rename only
itself (`handler.go:461`). `Ident.CleanUsername` is the SDK's local preview of the same shape
(`Ident.cs:60-94`) for a settings form that wants to show what will likely be stored — the
server's answer stays the truth.

## Match history

```csharp
var history = await top.GetMatchHistoryAsync("ladder", playerId: "uid-alice", limit: 20);
```

`GET …/leaderboards/{id}/matches` answers `{ leaderboard_id, game, matches, total }`, newest
first, where `total` is the length of the returned list, not the size of the history
(`handler.go:401-438`). A `limit` of `<= 0` or `> 100` falls back to `20` (`handler.go:422-425`).
Only `ReportMatchAsync` writes history; a score submit never appears here.

## What a player token may do

On a board, a `write` token aimed at its own account may: `SubmitScoreAsync` (own `player_id`),
`SetUsernameAsync` (itself), and every read on the page — rankings, standings, history, board
definitions. It may not: create or replace a board, reset one, or report a match; those are
`requireService` calls and the answer is
`403 this call belongs to the game server, not to a player token` (`scope.go:73-79`). A `read`
token keeps the reads and loses `submitScore`/`setUsername` with
`403 this player token is read only` (`scope.go:82-88`). The full token story, including which
guard says what, is in [authentication.md](./authentication.md).

## Identifiers

`TopClient` checks ids before spending a request: `Ident.AssertId` enforces
`^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$` and `AssertGame` the namespace pattern, both as
`ConfigException` with the pattern spelled out (`Ident.cs:19-49`,
`TopClientTest.ChecksIdentifiersBeforeSpendingARequest` — a rejected call sends nothing). Dots
and dashes survive into the path untouched (`KeepsDotsAndDashesInAnId`), because the service
accepts them in ids; only tokens forbid the dot.

## Common mistakes

1. **Posting a score to an `elo` board.** `400 this leaderboard ranks match results, report to
   /matches`. Use `ReportMatchAsync` with the game key.
2. **Asking for 250 rankings.** `limit` above 100 is reset to 50, not clamped to 100; page in
   steps of 100.
3. **Treating a `high_score` submit as an update.** A lower value is ignored and the response
   carries your old best.
4. **Replaying a `sum` submit after a timeout.** Each accepted call adds the value, so a blind
   retry double-counts — see [errors-and-retries.md](./errors-and-retries.md).
5. **Reading `percentile` for a player with no row.** It is 0, and so is `rank`; that means
   "unranked", not "last".
6. **Expecting `ResetLeaderboardAsync` to clear history or the definition.** It clears values and
   counters only.
7. **Building a weekly board around a reset job.** The periodic board *is* the id plus
   `TtlSeconds`; there is no server-side schedule to wait for.

## Related

- [authentication.md](./authentication.md) — scopes and the three guards
- [matchmaking.md](./matchmaking.md) — the `elo` board a queue reads ratings from
- [errors-and-retries.md](./errors-and-retries.md) — which 400/403/404 belongs to which rule
