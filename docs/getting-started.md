# Getting started

This page is for a .NET developer who has not talked to Top yet: what to install, which
credential belongs in which build, the first calls, and how this SDK bounds time. It assumes a
reachable deployment — the public one is `https://top.cloudfort.ir`, and `GET /health` there
answers `{"status":"ok"}` with no credential at all (`internal/api/handler.go:45-47`).

Top is a Go service that ranks players and pairs them. `Cloudfort.Top` is its transport: one HTTP
request per call, `System.Text.Json` on both ends, no dependency beyond the base class library.
It does not cache a board, hold a connection, or guess a retry — it builds the request, sends
your credential, and hands back the service's own JSON as typed records.

## Install

```powershell
dotnet add package Cloudfort.Top
```

The package id is `Cloudfort.Top`, current version `0.1.0`, target framework `net10.0`
(`Cloudfort.Top/Cloudfort.Top.csproj`). The repo needs a .NET 10 SDK; `global.json` pins `10.0.0` with
`rollForward: latestMajor`. If you are working from the checkout rather than the published
package, add `Cloudfort.Top/Cloudfort.Top.csproj` to your solution.

## Two credentials, and the one a shipped client may hold

Top knows exactly two kinds of caller, and an SDK client honestly holds one of them:

| Running | Credential | What it can do |
| --- | --- | --- |
| Your backend | the game key (`API_KEYS` entry) | everything in its namespace: create and reset boards, report match results, register queues, mint tokens |
| A shipped build (app, client, kiosk) | a player token (`tp1.…`) | its own account only, inside its scope (`read` or `write`) |

A game key in a shipped build is a leaderboard anyone can rewrite: it resets boards and reports
ratings for arbitrary players. So `TopClient` is built with the key in one process and the token
in another:

```csharp
using Cloudfort.Top;

// Backend: the key stays in configuration the build never sees.
using var top = new TopClient(
    baseUrl: "https://top.cloudfort.ir",
    game: "piole",
    credential: Environment.GetEnvironmentVariable("TOP_API_KEY")!);

// Client: a token minted for one account, which also names that account.
using var player = new TopClient("https://top.cloudfort.ir", "piole", credential: playerToken);
```

Either way the constructor validates before allocating anything: an empty or scheme-less
`baseUrl` and an illegal `game` throw `ConfigException` (`TopClient.cs:71-85`), and the namespace
must match the service's own pattern `^[a-z0-9][a-z0-9_-]{0,31}$` (`Ident.cs:22-23`,
mirroring `scope.go:18`). A trailing slash is trimmed; `WithGame("arcade")` returns a sibling
client that shares the credential and the connection pool but builds paths under another
namespace (`TopClient.cs:100-111,134`).

## First calls

```csharp
var health = await top.HealthAsync();               // GET /health — sent with no credential
Console.WriteLine(health.Status);                   // "ok"

var who = await top.WhoAmIAsync();                  // GET /v1/whoami
// who: { Bound, Game, AccountId, Plan, Credential, PlayerId, Scope }
// Credential is "game key" or "player token" — this is the call that proves which one you hold
// (handler.go:52-74).

var board = await top.GetRankingsAsync("weekly", limit: 50);
foreach (var entry in board.Entries)
{
    Console.WriteLine($"#{entry.Rank} {entry.Username ?? entry.PlayerId} — {entry.Value:N0}");
}
```

A client built with a player token already knows its account, so `GetPlayerRankAsync("weekly")`,
`GetMatchStatusAsync()`, `LeaveQueueAsync("duel")` and a `SubmitScoreAsync` body with no
`PlayerId` resolve it for you (`TopClient.cs:382-397`). With a game key nothing is assumed, and a
player-scoped call without an id throws `ConfigException: player_id is required: pass it, or
build the client with a player token` before anything is sent (`TopClient.cs:388-391`, proven by
`TopClientTest.SaysWhyAPlayerScopedCallCannotRun`). That is the trust boundary, not a
convenience.

## Timeouts and cancellation

Two independent clocks bound every call:

- **`timeout`** (constructor, default `DefaultTimeout = 10 s`, `TopClient.cs:26`) is the
  per-request ceiling. Internally each request runs against a linked `CancellationTokenSource`
  set to `CancelAfter(Timeout)` (`TopClient.cs:480-481`), so the ceiling applies per HTTP call,
  not per `await` chain. When it fires you get a `NetworkException` with `TimedOut = true` and a
  message like `top request timed out after 10000ms` (`TopClient.cs:497-500`).
- **`cancellationToken`** (last parameter of every async method) is yours. Cancelling it
  propagates an `OperationCanceledException` unchanged — it is deliberately *not* rewritten into
  a `NetworkException`, so your cancel never looks like an outage
  (`TopClient.cs:497` filter; `TopClientTest.LetsACallerCancellationThrough`).

A transport failure that is not a timeout (DNS, TLS, refused) arrives as `NetworkException`
with `TimedOut = false` and the `HttpRequestException` kept as `InnerException`
(`TopClient.cs:501-504`, `TopClientTest.MapsATransportFailureToNetworkException`).

The default handler is a `SocketsHttpHandler` with a 5-minute pooled-connection lifetime and a
5-second connect timeout — deliberate numbers, because Top sits behind a CDN and a stalled
keep-alive should be replaced rather than reused forever (`TopClient.cs:113-119`). Build one
client per namespace and keep it; the pool is what makes that cheap.

## Project layout

| Path | What lives there |
| --- | --- |
| `Cloudfort.Top/TopClient.cs` | the client: every call, request plumbing, `WaitForMatchAsync` |
| `Cloudfort.Top/Types.cs` | wire records (`snake_case` JSON ↔ PascalCase properties) and the constant classes (`LeaderboardKinds`, `TokenScopes`, `MatchPhases`, `RankDirections`) |
| `Cloudfort.Top/PlayerToken.cs` | local mint/verify/parse/sign of the `tp1.` token format |
| `Cloudfort.Top/Ident.cs` | the service's id and game patterns, applied before a request leaves; `CleanUsername` |
| `Cloudfort.Top/Exceptions.cs` | `TopException`, `ConfigException`, `ApiException`, `NetworkException` |
| `Cloudfort.Top.Tests/` | the 107 xunit tests: routes, headers, bodies, token format, the search loop |
| `Cloudfort.Top.Tools/` | a console driver used by the parity proof and a live smoke (`mint` / `verify` / `live`) |
| `scripts/verify-token-parity.ps1` | the Go-verifier proof described below |

## Running the tests

```powershell
dotnet test
```

107 tests, about half a second, no server and no network: the suite drives the client through a
stub `HttpMessageHandler` (`Cloudfort.Top.Tests/Support.cs`), so route paths, HTTP verbs, header names,
request bodies and the whole `WaitForMatchAsync` loop are asserted offline. They double as the
list of verified behaviors — anything the `docs/` pages claim about the SDK traces to one of
them. Passing a stub handler to a client of your own is the same trick for your tests:

```csharp
using var top = new TopClient("https://top.test", "piole", "game-key", handler: myStub);
```

## The parity proof

The token format is a contract with the Go verifier and with the JS and PHP SDKs, so it is
proved cross-process rather than trusted:

```powershell
powershell -File scripts/verify-token-parity.ps1
```

The script builds `Cloudfort.Top.Tools`, mints the golden vector
`tp1.piole.uid-alice.write.1779267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw` locally and
compares it byte-for-byte, then has the *real* Go `TokenVerifier` (from the Top checkout at
`TOP_GO_DIR`, default `D:/Projects/Go/top`) judge a fresh, an expired and a tampered .NET token,
mints a token *in Go* and verifies it here. It prints `SKIP` and exits 0 when no Go module is
found at that path — install or point `TOP_GO_DIR` at the service repo to make it real.

For talking to a live deployment, the same tools project carries a smoke run:

```powershell
dotnet run --project Cloudfort.Top.Tools -- live        # TOP_URL, TOP_API_KEY, TOP_TOKEN_SECRET, TOP_GAME
```

It checks `/health`, asserts the unauthenticated `whoami` comes back
`401 api key or player token required`, and (with a key and a secret set) that a locally minted
`read` token is refused a rename. Anything it cannot assert is reported as skipped, not passed.

## What to read next

| Want | Read |
| --- | --- |
| Keys vs tokens, minting, scopes, what a leak buys | [authentication.md](./authentication.md) |
| Board kinds, periodic boards, pagination | [leaderboards.md](./leaderboards.md) |
| Queues, parties, the search loop | [matchmaking.md](./matchmaking.md) |
| Which exception to catch and when to retry | [errors-and-retries.md](./errors-and-retries.md) |
| ASP.NET Core, Unity, Godot | [platforms.md](./platforms.md) |
