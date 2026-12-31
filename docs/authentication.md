# Authentication

This page is for whoever decides which credential goes into which build, and for the person who
will debug a `403` at two in the morning. Top knows exactly two kinds of caller. One string
rides in the `X-API-Key` header, and the `tp1.` prefix decides which credential it is —
everything else here follows from that.

| | game key | player token |
| --- | --- | --- |
| Proves | you are the server that owns game `piole` | you are account `uid-alice` inside `piole` |
| Held by | your backend (env, secret manager) | a shipped build |
| Format | opaque, whatever `API_KEYS` lists | `tp1.<game>.<player_id>.<scope>.<expires_unix>.<signature>` |
| Checked against | the key resolver (env entries, or MySQL in `AUTH_MODE=callum`) | one HMAC-SHA256 against `TOP_TOKEN_SECRET` — no storage read |
| Reaches | everything inside its game namespace | one account, and only what its scope allows |

The .NET client sends whichever it was given and adds nothing else: the credential lands in
`X-API-Key` (`TopClient.cs:463-472`, `TopClientTest.SendsTheCredentialAsXApiKey`), and
`HealthAsync` sends none at all (`TopClient.cs:139-140`). The service reads a credential from
four places, in this order: `?api_key=`, `Authorization: Bearer`, `X-API-Key`, `?key=`
(`internal/api/auth.go:96-107`) — it does not care which one you used. A string beginning with
`tp1.` goes to the token verifier and never reaches the key resolver; anything else is treated as
a key and never parsed as a token (`auth.go:44-54`). `/health`, `/openapi.json` and the `/docs`
bundle are served without either (`auth.go:84-94`).

## The wire format

Six dot-separated parts; the last one signs the other five, joined by the same dots
(`PlayerToken.cs:9-10`, `internal/api/playertoken.go:28-33`):

```
tp1 . piole . uid-alice . write . 1779267600 . x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw
 ^     ^          ^          ^          ^                 ^
 |     |       no dots   read|write  unix seconds   HMAC-SHA256(secret, the five parts
 version  namespace                 (expiry, > now)  joined by dots), base64url, unpadded
```

Three details are load-bearing, because they are where a hand-rolled implementation breaks:

- **The signature covers the string `"tp1." + game + "." + player_id + "." + scope + "." +
  expires_unix`** — no spaces, no trailing newline (`PlayerToken.cs:66-68`).
- **The encoding is unpadded base64url**, matching Go's `base64.RawURLEncoding`
  (`playertoken.go:115-119`). `PlayerToken.Sign` does it by trimming `=` from standard base64 and
  swapping `+`→`-`, `/`→`_` (`PlayerToken.cs:134-139`); `PlayerTokenTest` asserts a 43-character
  signature with no `=`, `+` or `/`. The server compares the encoded strings, so padded or
  `+`/`/` output simply will not verify.
- **The dot is the field separator.** A `player_id` containing one cannot be represented:
  `Mint` refuses it locally (`PlayerToken.cs:49-52`) and the service refuses it at the mint
  endpoint (`playertoken.go:74-76`). Ids with dots are otherwise legal on the wire — the pattern
  `^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$` (`Ident.cs:19`, `scope.go:17`) allows them. A platform uid
  that carries a dot needs a mapping in your login.

### The golden vector

Every Top SDK mints this token identically — it is the fixed point the parity proof checks:

```csharp
var token = PlayerToken.Mint(
    secret: "parity-secret-0123456789abcdef",
    game: "piole", playerId: "uid-alice", scope: TokenScopes.Write,
    ttlSeconds: 3600,
    now: 1779264000);
// token == "tp1.piole.uid-alice.write.1779267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw"
```

`PlayerTokenTest.MintsTheGoldenVector` asserts it, and
`powershell -File scripts/verify-token-parity.ps1` re-checks it against the real Go verifier in
both directions. If your tokens do not reproduce this string, your secret, alphabet, or signed
body is wrong.

## Scopes, and what each one refuses

A token carries `read` or `write` (`TokenScopes.Read`, `TokenScopes.Write`;
`playertoken.go:37-38`). Three guards inside the service decide what it may do, each with its own
exact 403 sentence — quote them from the Go source, because matching on the text is the fastest
way to find the guard that fired:

| Guard | Refuses | The service's sentence | File |
| --- | --- | --- | --- |
| `requireService` | any player token at all | `this call belongs to the game server, not to a player token` | `scope.go:73-79` |
| `requireReadScope` | a token whose scope is not `write` | `this player token is read only` | `scope.go:82-88` |
| `samePlayer` | a `player_id` that is not the token's own | `this player token belongs to another account` | `scope.go:93-100` |

Which `TopClient` methods can hit which:

- `requireService`: `SaveLeaderboardAsync`, `ResetLeaderboardAsync`, `ReportMatchAsync`,
  `RegisterQueueAsync`, `MintTokenAsync`. A token on these routes gets the 403 above.
- `requireReadScope` **and** `samePlayer`: `SubmitScoreAsync`, `SetUsernameAsync`,
  `JoinQueueAsync` (`handler.go:299`, `handler.go:461`, `match_handler.go:152`). So these need a
  `write` token aimed at its own account.
- `samePlayer` only: `LeaveQueueAsync`, `GetMatchStatusAsync` (`match_handler.go:221`,
  `match_handler.go:247`). A `read` token may cancel its own search and poll for its own match —
  verifying a token is one HMAC, so polling is cheap by design.
- `GetMatchAsync` has a fourth rule: a code held by a token that is not one of the two players it
  paired returns the same answer as a code that never existed — `404 match not found or expired`
  (`match_handler.go:306-312`) — so a short code is not a yes/no oracle over who is searching.

Reads of public rows stay open to any valid token: `ListLeaderboardsAsync`, `GetLeaderboardAsync`,
`GetRankingsAsync`, `GetPlayerRankAsync` for anybody, `GetMatchHistoryAsync`, `ListQueuesAsync`,
`GetQueueAsync`, `GetQueueStatsAsync`. What the guards close is anything that writes, and
`match-status`, which carries a code.

Bad-credential answers, all from `auth.go` and `scope.go`:

| What you sent | Status | Body | File |
| --- | --- | --- | --- |
| nothing | 401 | `api key or player token required` | `auth.go:38-42` |
| an expired or tampered token, or any part changed | 403 | `invalid player token` | `auth.go:44-51`, `playertoken.go:89-113` |
| a key the resolver does not know | 403 | `invalid api key` | `auth.go:61-64` |
| a key bound to another game | 403 | `api key is not bound to this game` | `scope.go:123-126` |
| the resolver itself failed | 500 | `auth error` | `auth.go:56-60` |

A note on the key side: an `API_KEYS` entry written `key:game` is bound to one namespace; a bare
`key` reaches any (`auth.go:16-20,109-123`). Bind every key — `whoami()` reports what you
actually carry (`bound`, `game`, `credential`).

## Minting

### 1. Locally — `PlayerToken.Mint` / `TopClient.MintTokenLocally`

Needs `TOP_TOKEN_SECRET`, which must never reach a client. Costs no network, so mint it inside
the login response you already send. `MintTokenLocally` is `Mint` with the client's `Game` filled
in (`TopClient.cs:371-377`):

```csharp
var token = top.MintTokenLocally(secret, playerId: "uid-alice",
    scope: TokenScopes.Write, ttlSeconds: 43_200);   // 12 h, the shared default
```

`Mint` throws `ConfigException` before signing anything the format cannot carry:
`mint: secret is required`, `mint: player_id must not contain a dot, which is the token
separator`, `mint: scope must be read or write, got "admin"`, `mint: ttlSeconds must be positive,
got 0`, plus the id/game pattern messages (`PlayerToken.cs:40-63`, `PlayerTokenTest`).
`expiresAt` wins over `ttlSeconds` when both are given; `now` exists for tests
(`PlayerToken.cs:59-65`). Local minting is not capped; the service's mint endpoint is
(`PlayerToken.cs:20-21`).

### 2. Through the service — `TopClient.MintTokenAsync`

For a backend that would rather not hold the secret. `POST /v1/games/{game}/tokens`, answered
only to a game key — and only when the service was started with `TOP_TOKEN_SECRET`: the route is
*not registered at all* without it (`playertoken.go:125-128`), so this call answers **404** in
that deployment.

```csharp
var minted = await top.MintTokenAsync(playerId: "uid-alice",
    scope: TokenScopes.Read, ttlSeconds: 3600);
// minted: { Token, Scope, PlayerId, ExpiresAt } — 201 on the wire
```

The server's own rules: an omitted `scope` becomes `write`, an omitted or non-positive
`ttl_seconds` becomes 12 h, and more than 30 days is refused with
`400 ttl_seconds must be at most 30 days` (`playertoken.go:149-158`). Mint failures worth
handling by text: `player_id must not contain a dot, which is the token separator` and
`game and player_id must be valid identifiers and scope must be read or write`
(`playertoken.go:18-21`).

### 3. In another language

Sign this exact string:

```
string_to_sign = "tp1." + game + "." + player_id + "." + scope + "." + expires_unix
token          = string_to_sign + "." + base64url_nopad(HMAC_SHA256(secret, string_to_sign))
```

That is what the JS, PHP and Go sides do, and what the parity script proves from both ends.

## Reading a token: `Parse`, `Verify`, `Sign`

`Parse` splits the fields without touching the signature — enough for a client holding a token to
see who it is for and when it dies, with no secret and no request. It returns `null` for a
foreign format, a bad scope, a non-integer expiry (`+5`, `" 5"`, `abc` are all rejected — plain
unsigned integer or nothing) or an expired token (`PlayerToken.cs:95-131`, `PlayerTokenTest`):

```csharp
var me = PlayerToken.Parse(token);                  // DecodedToken? — proves nothing about the signature
if (me is null || me.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds() < 300)
{
    await RefreshLogin();
}
```

`Verify(token, secret)` checks the same fields *and* the signature with a fixed-time comparison
(`PlayerToken.cs:75-89`) — it is what the service runs, so use it only on a trusted host. Both
honor the service's expiry rule `expires <= now` (`playertoken.go:101`): the last usable second
is the one before the number in the token. There is no grace and no refresh endpoint; an expired
token is simply an unknown credential. `TopClient` itself parses your credential with
`ignoreExpiry: true` to fill `PlayerId` (`TopClient.cs:88`), so a stale token still names an
account locally — the server will refuse it regardless.

## Rotation

Mint per login, not per install, and keep the lifetime near your session. A token can die
mid-session, which is what the `credentialProvider` hook is for: a
`Func<CancellationToken, ValueTask<string>>` read **before every request**, winning over the
static `credential` (`TopClient.cs:49-52,460-470`; `TopClientTest.ReadsAProviderBeforeEveryRequest`
shows two calls picking up two fresh values):

```csharp
var top = new TopClient("https://top.cloudfort.ir", "piole",
    credentialProvider: async ct =>
    {
        if (TokenStore.ExpiresSoon())
        {
            await TokenStore.RefreshAsync(ct);
        }

        return TokenStore.Current;
    });
```

Rotate within one account: the client's assumed `PlayerId` is fixed at construction. A token for
a *different* account means a new client — that is a logout, and rebuilding is the honest
expression of it.

## What a leak buys

| Leak | Attacker gets | Attacker still cannot |
| --- | --- | --- |
| a `read` token | every read in the game, and its own `match-status` | any write, at all |
| a `write` token | one account: its scores, its name, its searches | another player's rows, any rating, board creation or reset, match results, minting |
| a game key | the whole namespace: `ResetLeaderboardAsync`, `ReportMatchAsync` for arbitrary players, `RegisterQueueAsync`, `MintTokenAsync` for any id | another game, if the entry is bound `key:game` |

A leaked token is a support ticket; a leaked key is a rollback. Which is why the shipped build
gets the token, and this SDK's README leads with the same rule.

## Related

- [getting-started.md](./getting-started.md) — install, first calls, the two clocks
- [errors-and-retries.md](./errors-and-retries.md) — how these 403s arrive in C#
- [leaderboards.md](./leaderboards.md) — what the write scope lets a token report
- [matchmaking.md](./matchmaking.md) — what a read token may still do in a queue
