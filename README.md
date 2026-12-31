# Cloudfort.Top

The .NET client for **Top** — a hosted leaderboard, ELO-rating and matchmaking service
([live docs](https://top.cloudfort.ir/docs) · [`/openapi.json`](https://top.cloudfort.ir/openapi.json)).
Plain `HttpClient` over the service's JSON, one assembly, no dependency beyond the base class
library: it runs wherever .NET 10 does, such as an ASP.NET backend or a console tool. For a Unity
game use the [Unity SDK](https://github.com/Cloudfort-Tech/unity-top-matchmaking-leaderboard) instead.

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://opensource.org/licenses/MIT)
![target: net10.0](https://img.shields.io/badge/net10.0-512BD4)
![deps: none](https://img.shields.io/badge/dependencies-0-green)

- **Async throughout** — every call takes a `CancellationToken` and every answer is a typed record
  from `Cloudfort.Top.Types`; nothing blocks a thread and no caller parses JSON.
- **Two credentials, one constructor** — `credential` holds either the game key or a `tp1.…` player
  token, sent as `X-API-Key`. A token also names its account, so `SubmitScoreAsync` needs no
  explicit `PlayerId`.
- **Token minting both ways** — `PlayerToken.Mint` signs locally (backend-owned secret),
  `MintTokenAsync` asks the service so no secret ships in a build.
- **`WaitForMatchAsync`** — joins, polls on the interval you give it, reports each tick through
  `IProgress<MatchStatus>`, and leaves the queue on the way out, so a timeout cannot strand an
  account in the pool.
- **Errors as the service words them** — `ApiException` keeps the status, path, parsed body and the
  server's sentence verbatim, with `IsNotFound`, `IsAuth` and `IsTransient` for the three decisions
  a caller actually makes.
- **Token parity, proven** — `scripts/verify-token-parity.ps1` mints here and verifies with the
  service's own Go `api.TokenVerifier`, then the other way round; the golden vector is shared with
  the JS, PHP and Unreal SDKs.

## Install

The library has not been pushed to a registry yet, so consume the source:

```powershell
dotnet add reference path\to\dotnet-top\Cloudfort.Top\Cloudfort.Top.csproj
```

or pack it and point a feed at the folder:

```powershell
dotnet pack path\to\dotnet-top\Cloudfort.Top -c Release -o .\nupkgs
dotnet nuget add source .\nupkgs -name top-local
dotnet add package Cloudfort.Top --source top-local
```

> [!IMPORTANT]
> The package id is **`Cloudfort.Top`**, checked free on nuget.org (the registry answers 404 for it).
> `publish-nuget.ps1` re-checks it on every run. What still stands between here and a real push:
> a `NUGET_API_KEY`.

## Quick start

```csharp
using Cloudfort.Top;

// Your backend, holding the game key.
using var top = new TopClient(
    baseUrl: "https://top.cloudfort.ir",
    game: "piole",
    credential: Environment.GetEnvironmentVariable("TOP_API_KEY")!);

await top.SaveLeaderboardAsync(new LeaderboardInput
{
    Id = "weekly-2026-49",
    Name = "Weekly high scores",
    Kind = LeaderboardKinds.HighScore,
    TtlSeconds = 604_800,              // expires on its own; there is no reset job
});

var board = await top.GetRankingsAsync("weekly-2026-49", limit: 50);
foreach (var entry in board.Entries)
{
    Console.WriteLine($"#{entry.Rank} {entry.Username ?? entry.PlayerId} — {entry.Value:N0}");
}
```

```csharp
// A shipped client: the token is the credential, and it also names the account.
using var player = new TopClient("https://top.cloudfort.ir", "piole", credential: mintedToken);

await player.SubmitScoreAsync("weekly-2026-49", new ScoreSubmission { Value = 42_000 });
var mine = await player.GetPlayerRankAsync("weekly-2026-49");
Console.WriteLine($"{mine.Rank}/{mine.TotalPlayers} — top {mine.Percentile:N1}%");
```

## Which credential

| Credential | Who holds it | What it can do |
| --- | --- | --- |
| **game key** | your server | everything: create and reset boards, report match results, register queues, mint tokens |
| **player token** | a shipped app | its own account: read boards, submit its own score, rename itself, queue and match |

A key in a client build is a leaderboard anyone can rewrite. Hand out a token instead:

```csharp
// Ask the service, so the signing secret never leaves it:
var minted = await top.MintTokenAsync(playerId: "uid-17", scope: TokenScopes.Write, ttlSeconds: 43_200);

// Or sign it here, when this process already holds TOP_TOKEN_SECRET:
var signed = PlayerToken.Mint(secret: Environment.GetEnvironmentVariable("TOP_TOKEN_SECRET")!,
    game: "piole", playerId: "uid-17", scope: TokenScopes.Write, ttlSeconds: 43_200);
```

A `read` token sees boards and cannot post a score; a `write` token posts only for its own account.
The service enforces this, so a client cannot talk its way past it —
[docs/authentication.md](docs/authentication.md) names the Go guard and the refusal sentence behind
each row.

## Leaderboards

Five value kinds, and the kind decides how a reported number becomes the stored one:

| `LeaderboardKinds` | How the value moves | Fits |
| --- | --- | --- |
| `Elo` | match outcomes only — `ReportMatchAsync`, never a score post | 1v1 and team ladders |
| `HighScore` | `max(current, submitted)`; a lower submit is ignored | arcade, puzzle |
| `Sum` | `current + submitted` | total wins, coins, XP |
| `Latest` | whatever was last submitted | current level, last run |
| `TimeBest` | lowest wins (`direction: lower` by default) | lap time, survival |

```csharp
// A ratings ladder: the game reports who won, Top does the arithmetic.
await top.SaveLeaderboardAsync(new LeaderboardInput { Id = "ladder", Kind = LeaderboardKinds.Elo });

var after = await top.ReportMatchAsync("ladder", new MatchSubmission
{
    Players = ["uid-17", "uid-42"],     // 2..16 ids
    Winner = "uid-17",                  // omit it, or set Draw = true, for a tie
    Duration = 214,
});

foreach (var rating in after.Ratings)
{
    Console.WriteLine($"{rating.PlayerId}: {rating.Value:N0}");
}
```

A daily, weekly or seasonal board is **a distinct id plus `TtlSeconds`**, not a reset flag: Redis
expiry is the reset, so next week is simply `weekly-2026-50`.

## Matchmaking

```csharp
await top.RegisterQueueAsync(new QueueInput
{
    QueueId = "duel",
    LeaderboardId = "ladder",           // ratings are read from here; defaults to the queue id
    MinPlayers = 2,
    MaxPlayers = 2,
    DefaultWaitMs = 15_000,
    DefaultRatingRange = 120,
    MaxRatingRange = 400,               // the window widens with the wait, up to this
});

var match = await player.WaitForMatchAsync("duel", onStatus: new Progress<MatchStatus>(s =>
{
    if (s.Status == MatchPhases.Waiting) Console.WriteLine($"position {s.Position} of {s.QueueSize}");
}));

Console.WriteLine($"room {match.Code} vs {string.Join(", ", match.Players)}");
```

Top pairs players; it does not run the match. `match.Code` is a room id for your realtime layer and
it lives 60 seconds — it is not a credential. A refusal (unknown queue, oversized party, wrong
scope) stops `WaitForMatchAsync` at once; a dropped connection or a 5xx is waited out, because the
player stays queued while the service is briefly unreachable.

## Errors

```csharp
try
{
    var board = await top.GetRankingsAsync("weekly-2026-49");
}
catch (ApiException error) when (error.IsNotFound)   // 404: no such board in this namespace
{
}
catch (ApiException error) when (error.IsAuth)       // 401/403: Message is Top's own sentence
{
    Console.Error.WriteLine(error.Message);          // e.g. "this player token is read only"
}
catch (ApiException error) when (error.IsTransient)  // 5xx: worth a retry with backoff
{
}
catch (NetworkException error)                       // never reached the service
{
}
catch (ResponseException error)                      // a 2xx that is not Top's, e.g. a wifi sign-in page
{
}
```

`TopException` is the base; `ConfigException` covers a bad `baseUrl`, game namespace or id, raised
before any request is sent. `ApiException.Body` keeps the decoded JSON when there was more to read,
and the `408` of an exhausted search is generated by `WaitForMatchAsync` itself.

## Reuse, timeouts, refresh

Every call is bounded by `timeout` (10 s by default) and takes a `CancellationToken`. Build one
client per namespace and keep it: `HttpClient` pools connections and `WithGame` shares both the
credential and the pool with a sibling namespace.

```csharp
using var top = new TopClient(baseUrl, "piole", apiKey, timeout: TimeSpan.FromSeconds(3));
using var arcade = top.WithGame("arcade");

// A token that expires mid-session: the provider is read before every request.
var live = new TopClient(baseUrl, "piole",
    credentialProvider: async ct => await TokenStore.CurrentAsync(ct));
```

## Testing

The client never insists on the network — pass a stub handler:

```csharp
using var top = new TopClient("https://top.test", "piole", "game-key", handler: new StubHandler());
```

The SDK's own 107 tests do exactly that. `Ident.CleanUsername` is the local preview of the service's
display-name rule (control characters dropped, Go's space set trimmed, 32 characters counted as
code points) so a settings UI shows what will be stored; the server's answer stays the truth.

## Layout

| Path | Contents |
| --- | --- |
| `Cloudfort.Top/` | the library: `TopClient.cs`, `Types.cs`, `PlayerToken.cs`, `Ident.cs`, `Exceptions.cs` |
| `docs/` | six guides: getting started, authentication, leaderboards, matchmaking, errors and retries, platforms |
| `Cloudfort.Top.Tests/` | 107 xUnit tests over a stub handler — no server, no network |
| `Cloudfort.Top.Tools/` | `mint` / `verify` / `live` driver for the checks that need a real process |
| `scripts/verify-token-parity.ps1` | the two-direction Go proof; skips cleanly without a Go checkout |
| `publish-nuget.ps1` | build, test, docs, parity, pack, then push — `-DryRun` stops before the push |

The `file.go:line` references in the guides are to service commit `4c345c3`.

## Validation status

- **Compiled and tested on this machine**: 107 tests pass against a stub handler on `net10.0`.
- **Token: byte-compatible with the service**, both directions, against the real `api.TokenVerifier`.
- **Package**: `publish-nuget.ps1 -DryRun` runs every gate, packs cleanly and reads the `.nupkg`
  contents out loud: this readme, the six guides under `docs/`, the dll and its
  IntelliSense XML. The same run confirms `Cloudfort.Top` is free on nuget.org.
- **Not verified against a live Top**: the suite is offline by design.
  `dotnet run --project Cloudfort.Top.Tools -- live` is the one path that talks to a running service, and it
  needs a real key.

## Develop

```powershell
dotnet build Cloudfort.Top -c Release
dotnet test Cloudfort.Top.Tests -c Release                  # 107 tests, no network
powershell -File scripts/verify-token-parity.ps1           # wants TOP_GO_DIR pointing at the service source
powershell -File publish-nuget.ps1 -DryRun                 # every gate, then stops before the push
```

`publish-nuget.ps1` refuses to pack before the build, the tests and the parity proof pass, prints the
`.nupkg` entries, and requires `NUGET_API_KEY` for the push itself.

## Compatibility

`net10.0`, zero package references. The two identifier patterns are `[GeneratedRegex]`
(`Cloudfort.Top/Ident.cs:19-22`), so a call compiles the regex instead of parsing one at run time. What that
means for Unity's IL2CPP, Godot and browser-WASM is reasoned from the dependency surface rather than
measured — [docs/platforms.md](docs/platforms.md) marks which claim is which.

## License

MIT © CloudFort Tech
