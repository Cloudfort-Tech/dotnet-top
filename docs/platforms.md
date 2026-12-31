# Platforms

This page is for whoever has to decide whether this SDK fits a given runtime: an ASP.NET Core
backend (its home ground, verified), or a Unity or Godot client (where the honest answer is
"not verified — here is what to do instead"). Everything below distinguishes what the 107 tests
and the parity proof actually demonstrate from what they do not.

The package is a plain .NET 10 class library targeting `net10.0` with no dependency beyond the
base class library (`Cloudfort.Top.csproj`). That single sentence is the source of every engine caveat
on this page.

## ASP.NET Core

`TopClient` is safe to share and cheap to keep: it wraps one `HttpClient` with a pooled
`SocketsHttpHandler`, and every call is a plain `async` request. Register it as a singleton per
namespace and inject it — one client for the game key, kept alive for the process:

```csharp
builder.Services.AddSingleton(_ => new Cloudfort.Top.TopClient(
    baseUrl: builder.Configuration["Top:Url"] ?? "https://top.cloudfort.ir",
    game: builder.Configuration["Top:Game"]!,
    credential: builder.Configuration["Top:ApiKey"],
    timeout: TimeSpan.FromSeconds(5)));
```

The container disposes it: `TopClient` implements `IDisposable`, and a client that built its own
handler disposes the handler with it (`TopClient.cs:92-96,537-543`). In an endpoint, hand each
call the request's cancellation token so a client disconnect stops the upstream call:

```csharp
app.MapGet("/api/board", async (Cloudfort.Top.TopClient top, CancellationToken ct) =>
    await top.GetRankingsAsync("weekly-2026-49", limit: 50, cancellationToken: ct));
```

A backend that proxies on behalf of many players (a BFF) wants one client, not one per request:
register a singleton whose credential is resolved per call through `credentialProvider`, a
`Func<CancellationToken, ValueTask<string>>` read before every request
(`TopClient.cs:49-52,460-470`). Because it receives the caller's token, it can await your own
refresh logic — or fail with the request:

```csharp
builder.Services.AddSingleton(_ => new Cloudfort.Top.TopClient(
    baseUrl: topUrl,
    game: topGame,
    credentialProvider: ct => new ValueTask<string>(TokenCache.GameKeyAsync(ct))));
```

If you mint per-session player tokens, mint them at login with `MintTokenAsync` (or
`MintTokenLocally` when this host holds `TOP_TOKEN_SECRET`) and hand the string to your client —
the same `TopClient` type works in the web tier and in the game, which is the point.

### IHttpClientFactory, honestly

The constructor takes an `HttpMessageHandler`, not an `HttpClient` — so the usual
`AddHttpClient<TopClient>()` / `factory.CreateClient()` flow does not apply: the factory hands
out `HttpClient` instances and keeps their handlers private. That is not a gap so much as a
choice to be explicit about:

- The default internal handler already does the main thing people reach for the factory to fix:
  `PooledConnectionLifetime = 5 min`, so a CDN's DNS rotation is picked up instead of being
  pinned by a keep-alive forever (`TopClient.cs:113-119`).
- If you *do* want factory-style central control — a shared proxy, a certificate policy, one
  pool across many clients — construct a single long-lived `HttpMessageHandler` yourself,
  register it as a singleton, and pass it to every client. An injected handler stays open when
  the client is disposed, and disposing the client will not touch it; you own its lifetime
  (`TopClient.cs:56-59,92-94`).
- `WithGame` is the sharing primitive for the common case: a sibling namespace reuses the same
  credential and the same pool, so you need one client per namespace, not per call site
  (`TopClient.cs:100-111,134`).

Do not build a client per request in hot paths. A short-lived `HttpClient` is the classic socket
exhaustion pattern, and nothing in this SDK wants that lifecycle.

## Unity

State it plainly: **this SDK is a `net10.0` library; Unity support is not verified.** Unity's
NuGet bridge consumes assemblies that target .NET Standard (2.0/2.1-era), and a `net10.0` class
library should not be assumed to load there. What *is* verified is the wire contract — the
routes, headers, token format and limits in these docs — and the token format itself, which
`scripts/verify-token-parity.ps1` proves byte-for-byte against the Go verifier. So:

- **For a Unity game use the [Unity SDK](https://github.com/Cloudfort-Tech/unity-top-matchmaking-leaderboard).**
  To write your own client instead, talk to Top with `System.Net.Http.HttpClient` directly,
  following the same contract, or ask the SDK maintainers for a `netstandard2.1` target. Nothing
  in `TopClient.cs` needs runtime features newer than that except `Ident.cs`'s `GeneratedRegex`
  source generation, which has obvious non-source-gen replacements — but that is a future
  change, not a present guarantee.
- **What ships to a build: the player token. Never the game key, never `TOP_TOKEN_SECRET`.** A
  key in a shipped bundle is a leaderboard anyone can reset and a rating system anyone can feed
  fake wins to; a token buys an attacker exactly one account, within its scope
  ([authentication.md](./authentication.md)). Mint server-side — `MintTokenAsync` on the backend,
  or `PlayerToken.Mint` inside the login response — and hand the Unity build the result string.
- **IL2CPP:** the SDK deserializes with reflection-based `System.Text.Json`
  (`JsonSerializer` / `Deserialize<T>` in `TopClient.cs:490-492`) and no source-generation
  context. IL2CPP with aggressive code stripping and runtime JSON reflection is a known failure
  area in Unity generally; this combination has not been tested here, so treat carrying the
  sources into a Unity project as unproven ground.
- **WebGL:** the build runs in a browser, so Top must answer CORS preflight for the game's
  origin. The service reflects `Access-Control-Allow-Origin` from its `ALLOWED_ORIGINS` list and
  allows `Content-Type, Authorization, X-API-Key` on GET/POST/PUT/DELETE/OPTIONS
  (`main.go:155,202-217`) — unset means any origin, which is why a local deployment works and a
  locked-down one returns nothing to your page. Set `ALLOWED_ORIGINS` for your hosted game's
  exact origins.
- The engine-shaped JSON is on your side here: lists are wrapped in objects on the wire ("the
  Unity SDK cannot decode a top-level JSON array", `handler.go:144-146`) and ratings come back as
  ordered lists, not player-keyed maps (`handler.go:367-373`).

A minimal honest Unity-side join, for teams taking the `HttpClient` route today — same header,
same route, same snake_case body as the SDK sends (`TopClient.cs:180-250,460-475`):

```csharp
using var http = new System.Net.Http.HttpClient { BaseAddress = new System.Uri("https://top.cloudfort.ir") };
http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", playerToken);
var playerId = "uid-alice"; // the SDK reads this from the token itself; a hand-rolled client must send it

var join = await http.PostAsync(
    "/v1/games/piole/queues/duel/join",
    new System.Net.Http.StringContent(
        $$"""{"player_id":"{{playerId}}","max_wait_ms":20000}""", System.Text.Encoding.UTF8, "application/json"));
// 202 Accepted: {"status":"queued","position":…,"queue_size":…,"estimated_wait_ms":…}

var status = await http.GetStringAsync($"/v1/games/piole/match-status?player_id={playerId}");
// the server validates player_id on the query (match_handler.go:241-245); the SDK fills it from the token
// poll about 1s: {"status":"waiting",…} | {"status":"matched","match":{…}} | {"status":"idle"}
```

This is a contract sketch, not shipped Unity-tested code; the SDK's own equivalents are verified
by `TopClientTest` and `WaitForMatchTest` on desktop .NET.

## Godot C#

Godot 4's .NET edition runs its own bundled .NET/Mono runtime, and whether it loads a `net10.0`
assembly depends on the exact edition — **this has not been tested.** The same two rules apply as
everywhere: the shipped build holds only a player token, and the behavior contract is the plain
HTTP contract in these pages. If the reference does not load in your edition, the fallback is the
same as for Unity: a thin `HttpClient` wrapper per the documented routes. If you are tempted to
carry `PlayerToken.cs` in to mint inside the game, remember what that means — the signing secret
now ships with the code, which is precisely the thing the token system exists to prevent. Mint
on your server.

## What is verified, and where

| Claim | Evidence |
| --- | --- |
| Routes, verbs, headers, query and body shapes | `TopClientTest.CallsTheRoutesTheServiceExposes`, `WritesTheWireNamesTopExpects`, `SkipsEmptyQueryParameters` — stub-handler tests, no server needed |
| `tp1.…` token byte-compatibility with the Go verifier, both directions | `PlayerTokenTest` (golden vector) + `scripts/verify-token-parity.ps1` (real Go code) |
| The search loop's stop/wait/leave behavior | `WaitForMatchTest`, 12 tests |
| Live service answers | `Cloudfort.Top.Tools live` against a real deployment (`dotnet run --project Cloudfort.Top.Tools -- live`) |
| ASP.NET Core long-lived client | the client is one `HttpClient` with a pooled handler (`TopClient.cs:94,113-119`) — ordinary .NET, exercised by all of the above |
| Unity / Godot runtime loading | **not verified — see the honest sections above** |

## Related

- [getting-started.md](./getting-started.md) — the client and its two clocks
- [authentication.md](./authentication.md) — what each credential may carry into a build
- [matchmaking.md](./matchmaking.md) — the polling contract a hand-rolled engine client must match
