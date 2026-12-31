# Errors and retries

This page is for the person writing the `catch` blocks: which five exception types exist, why an
`ApiException.Message` is a sentence you can paste into a bug report, which of the service's
guard texts mean what, and which failures are safe to repeat. The SDK throws and never swallows:
no status is translated away, and nothing retries on its own except the polls inside
`WaitForMatchAsync`.

## The types

All declared in `Cloudfort.Top/Exceptions.cs`; `TopException` is the base, so one `catch (TopException)`
covers the client.

| Type | Thrown when | Own members |
| --- | --- | --- |
| `TopException` | base of everything below | — |
| `ConfigException` (`sealed`) | before a request goes out: a bad address, namespace, id, or token input | — |
| `ApiException` (`sealed`) | Top answered non-2xx (and `408`, synthesized by `WaitForMatchAsync`) | `Status`, `Path`, `Body` |
| `ResponseException` (`sealed`) | a 2xx whose body is not Top's: a captive portal, a proxy page, a wrong base URL | `Path`, `Body` |
| `NetworkException` (`sealed`) | the request never reached Top, or never came back | `Path`, `TimedOut`, `InnerException` |

`ApiException` convenience predicates (`Exceptions.cs:46-53`):

- `IsNotFound` — `Status == 404`. Also the answer to a match code you are not part of, so a code
  is not an oracle (`match_handler.go:306-312`).
- `IsAuth` — `Status is 401 or 403`: the credential is missing, unknown, expired, or not
  privileged for this call.
- `IsTransient` — `Status >= 500`: Top or something in front of it failed, not your request. This
  is the flag `WaitForMatchAsync` uses to decide what to wait out (`TopClient.cs:321`).

`NetworkException.TimedOut` distinguishes the client's own deadline firing from a transport
failure; the underlying `HttpRequestException` stays reachable as `InnerException`
(`TopClient.cs:497-504`, `TopClientTest.MapsATransportFailureToNetworkException`).

## Why the message is the service's own sentence

On any non-2xx the client reads the body, parses it as JSON when it can, and takes the `error`
field as the message (`TopClient.cs:525-535`):

```csharp
try
{
    await player.SubmitScoreAsync("ladder", new ScoreSubmission { Value = 980 });
}
catch (ApiException error) when (error.IsAuth)
{
    Console.Error.WriteLine($"{error.Status} {error.Path}: {error.Message}");
    // 403 /v1/games/piole/leaderboards/ladder/scores: this player token is read only
}
```

`Path` is the request path without the base URL or query (`Exceptions.cs:40-41`). `Body` keeps
the decoded JSON root as a `JsonElement` — the whole payload, not just the sentence — and when
the answer was not JSON at all (a proxy's HTML error page), `Body` keeps the raw text and
`Message` falls back to `request failed with status {status}` (`TopClient.cs:532-538`,
`TopClientTest.ReadsAPlainTextFailureFromAProxy`). Every Go guard answers `{"error": "…"}`
(`handler.go:541-543`), so the message survives end to end.

## The sentences the guards emit

Quoted from the Go source — `internal/api/scope.go` and `internal/api/auth.go` — because when one
of these shows up in a log you know exactly which rule fired.

| Status | `ApiException.Message` | Emitter |
| --- | --- | --- |
| 401 | `api key or player token required` | no credential in any of the four places (`auth.go:38-41`) |
| 403 | `invalid player token` | expired, tampered, or foreign-shape token (`auth.go:46-51`) |
| 403 | `invalid api key` | the resolver returned no tenant for the key (`auth.go:61-63`) |
| 500 | `auth error` | the identity resolver itself failed (`auth.go:56-59`) |
| 403 | `api key is not bound to this game` | the credential's game ≠ the `{game}` path segment (`scope.go:123-126`) |
| 400 | `game must match ^[a-z0-9][a-z0-9_-]{0,31}$` | an illegal namespace in the path (`scope.go:117-120`) |
| 403 | `this call belongs to the game server, not to a player token` | a token on a service-only route (`scope.go:73-79`) |
| 403 | `this player token is read only` | a write with a `read` scope (`scope.go:82-88`) |
| 403 | `this player token belongs to another account` | an action aimed at a foreign `player_id` (`scope.go:93-100`) |

Plus the ones worth recognizing from the leaderboard and queue handlers:
`404 leaderboard not found` (`handler.go:525-527`),
`404 queue is not registered for this game` (`match_handler.go:325-328`),
`404 match not found or expired` (`match_handler.go:302-311`),
`400 this leaderboard ranks match results, report to /matches` (`handler.go:279-281`),
`400 value must be between 0 and 1e12` (`handler.go:293-295`).

Branch on `Status` and the predicates; use the text for logs and user copy. Sentences are stable
but they are prose, not codes.

## Failures that never reach the network

All `ConfigException`, all worth fixing rather than retrying. These are the exact messages the
code throws:

| Message | Cause | Reference |
| --- | --- | --- |
| `baseUrl is required` | empty or whitespace base URL | `TopClient.cs:73-76` |
| `baseUrl must be an absolute http(s) url: {value}` | relative or scheme-less URL | `TopClient.cs:78-82` |
| `game must match ^[a-z0-9][a-z0-9_-]{0,31}$ but was "{value}"` | an illegal namespace at construction or `WithGame` | `Ident.cs:41-49` |
| `{what} must match ^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$ but was "{value}"` | a bad leaderboard id, `queue_id`, `player_id`, match code (what-names: `leaderboard id`, `queue_id`, `player_id`, `match code`) | `Ident.cs:30-38` |
| `player_id is required: pass it, or build the client with a player token` | a player-scoped call with a game key and no explicit id | `TopClient.cs:382-391` |
| `mint: secret is required` / `mint: player_id must not contain a dot, which is the token separator` / `mint: scope must be read or write, got "{scope}"` / `mint: ttlSeconds must be positive, got {ttl}` | local mint inputs the format cannot carry | `PlayerToken.cs:40-63` |

`NetworkException` messages the client composes itself:
`top request timed out after {ms}ms` (`TimedOut = true`) and
`top request failed: {inner message}` (`TimedOut = false`) (`TopClient.cs:499-503`).

## CancellationToken versus timeout

Two mechanisms, deliberately not interchangeable:

- The constructor's **`timeout`** (default 10 s, `TopClient.cs:26,89`) is a per-request ceiling
  the SDK enforces with a linked `CancellationTokenSource.CancelAfter`
  (`TopClient.cs:480-481`). When it fires, you see `NetworkException` with `TimedOut = true` —
  an outage-shaped failure, which is why `WaitForMatchAsync` waits its own polls out and why a
  retry recipe treats it as transient.
- Your **`CancellationToken`** is an order from the caller. Cancelling mid-request throws
  `OperationCanceledException` *unchanged* — the SDK's catch filter skips it precisely because
  you asked (`TopClient.cs:497`; `TopClientTest.LetsACallerCancellationThrough`). Your cancel
  never masquerades as a network problem.

Inside `WaitForMatchAsync` there is a third clock: the `timeout` parameter bounds the whole
search (default: the join's `max_wait_ms`, else 60 s), each individual poll still carries the
request timeout, and cancellation propagates *without* leaving the queue — see
[matchmaking.md](./matchmaking.md).

## A retry recipe

The SDK does not retry for you, because only you know whether the call was safe to repeat. What
belongs in a general helper is exactly what `WaitForMatchAsync` waits out internally: transient
things —

```csharp
static async Task<T> WithRetryAsync<T>(
    Func<CancellationToken, Task<T>> call,
    CancellationToken ct,
    int tries = 3,
    int baseMs = 300)
{
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            return await call(ct);
        }
        catch (Exception error) when (attempt < tries && IsTransient(error))
        {
            // Exponential backoff with jitter, cancellation-aware at every step.
            var delay = TimeSpan.FromMilliseconds(baseMs * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble()));
            await Task.Delay(delay, ct);
        }
    }

    static bool IsTransient(Exception error) => error switch
    {
        NetworkException => true,                    // timed out or never connected
        ApiException { IsTransient: true } => true,  // 5xx
        _ => false,                                  // Config, 4xx, caller cancellation
    };
}

var board = await WithRetryAsync(ct => top.GetRankingsAsync("weekly-2026-49", limit: 50, cancellationToken: ct), ct);
```

Caller cancellation falls outside `IsTransient` by design: `OperationCanceledException` is not an
outage, and retrying it would ignore the order. `ConfigException` never retries — the request did
not leave, and the same inputs fail identically. 401/403 (`IsAuth`) means a credential change is
required — mint or refresh, then call again; if the credential comes from `credentialProvider`,
a 403 can be worth exactly one extra attempt.

Safety differs per call, not per status:

| Call | Replay on a transient failure? | Why |
| --- | --- | --- |
| any GET, `HealthAsync`, `WhoAmIAsync` | yes | nothing was proven written |
| `SaveLeaderboardAsync`, `RegisterQueueAsync` | yes | they replace the definition |
| `SubmitScoreAsync` on `high_score` / `time_best` / `latest` | yes | the stored value keeps the best or the last (`redis.go:138-151`) |
| `SubmitScoreAsync` on `sum` | **not blind** | each accepted call adds the value (`redis.go:146-149`); a replay double-counts |
| `ReportMatchAsync` | **never blind** | ratings move on every accepted report; retry only behind your own idempotency key |
| `JoinQueueAsync` | not a retry — a new search | a re-join re-stamps `joined_at` and moves you to the FIFO tail, and clears any code you still held (`queue.go:215-257`) |

`WaitForMatchAsync` already encodes the split between final and waiting-out: a refusal ends the
search at once (the entry may still sit in the queue until its own server-side deadline), an
outage is waited, and the deadline leaves the queue before raising 408 (`TopClient.cs:306-353`).

## Related

- [authentication.md](./authentication.md) — every guard, and what triggers it
- [matchmaking.md](./matchmaking.md) — the 408 nobody sends but the SDK
- [leaderboards.md](./leaderboards.md) — which writes replay safely
