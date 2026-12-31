using System.Net;
using Cloudfort.Top;

namespace Cloudfort.Top.Tests;

public class TopClientTest
{
    // ---------------------------------------------------------------- construction

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("top.cloudfort.ir")]
    [InlineData("ftp://top.cloudfort.ir")]
    public void RefusesAnAddressItCannotCall(string baseUrl) =>
        Assert.Throws<ConfigException>(() => new TopClient(baseUrl, "piole", "game-key"));

    [Theory]
    [InlineData("Piole")]
    [InlineData("_piole")]
    [InlineData("")]
    [InlineData("a game")]
    public void RefusesANamespaceTopCannotStore(string game) =>
        Assert.Throws<ConfigException>(() => new TopClient(Fixture.BaseUrl, game, "game-key"));

    [Fact]
    public void StripsTrailingSlashesFromTheBaseUrl()
    {
        using var client = new TopClient(Fixture.BaseUrl + "/v1//", "piole", "game-key");

        Assert.Equal(Fixture.BaseUrl + "/v1", client.BaseUrl);
    }

    [Fact]
    public void ReadsTheAccountFromItsOwnToken()
    {
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden);

        Assert.Equal("uid-alice", client.PlayerId);
    }

    [Fact]
    public void AnExplicitPlayerIdWinsOverTheToken()
    {
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, playerId: "uid-bob");

        Assert.Equal("uid-bob", client.PlayerId);
    }

    [Fact]
    public void AGameKeyCarriesNoAccount()
    {
        using var client = new TopClient(Fixture.BaseUrl, "piole", "game-key");

        Assert.Null(client.PlayerId);
    }

    // -------------------------------------------------------------------- routing

    [Fact]
    public async Task CallsTheRoutesTheServiceExposes()
    {
        var cases = new (string Label, Func<TopClient, Task> Call, HttpMethod Verb, string Path)[]
        {
            ("whoami", c => c.WhoAmIAsync(), HttpMethod.Get, "/v1/whoami"),
            ("leaderboards", c => c.ListLeaderboardsAsync(), HttpMethod.Get, "/v1/games/piole/leaderboards"),
            ("create", c => c.SaveLeaderboardAsync(new LeaderboardInput { Id = "daily" }), HttpMethod.Post, "/v1/games/piole/leaderboards"),
            ("board", c => c.GetLeaderboardAsync("daily"), HttpMethod.Get, "/v1/games/piole/leaderboards/daily"),
            ("reset", c => c.ResetLeaderboardAsync("daily"), HttpMethod.Post, "/v1/games/piole/leaderboards/daily/reset"),
            ("rankings", c => c.GetRankingsAsync("daily"), HttpMethod.Get, "/v1/games/piole/leaderboards/daily/rankings"),
            ("player rank", c => c.GetPlayerRankAsync("daily", "uid-a"), HttpMethod.Get, "/v1/games/piole/leaderboards/daily/players/uid-a"),
            ("score", c => c.SubmitScoreAsync("daily", new ScoreSubmission { PlayerId = "uid-a", Value = 10 }), HttpMethod.Post, "/v1/games/piole/leaderboards/daily/scores"),
            ("match", c => c.ReportMatchAsync("daily", new MatchSubmission { Players = ["a", "b"], Winner = "a" }), HttpMethod.Post, "/v1/games/piole/leaderboards/daily/matches"),
            ("history", c => c.GetMatchHistoryAsync("daily"), HttpMethod.Get, "/v1/games/piole/leaderboards/daily/matches"),
            ("username", c => c.SetUsernameAsync("daily", "Alice", "uid-a"), HttpMethod.Put, "/v1/games/piole/leaderboards/daily/players/uid-a/username"),
            ("register queue", c => c.RegisterQueueAsync(new QueueInput { QueueId = "duel" }), HttpMethod.Post, "/v1/games/piole/queues"),
            ("queues", c => c.ListQueuesAsync(), HttpMethod.Get, "/v1/games/piole/queues"),
            ("queue", c => c.GetQueueAsync("duel"), HttpMethod.Get, "/v1/games/piole/queues/duel"),
            ("queue stats", c => c.GetQueueStatsAsync("duel"), HttpMethod.Get, "/v1/games/piole/queues/duel/stats"),
            ("join", c => c.JoinQueueAsync("duel", new JoinRequest { PlayerId = "uid-a" }), HttpMethod.Post, "/v1/games/piole/queues/duel/join"),
            ("leave", c => c.LeaveQueueAsync("duel", "uid-a"), HttpMethod.Delete, "/v1/games/piole/queues/duel/leave"),
            ("match-status", c => c.GetMatchStatusAsync("uid-a"), HttpMethod.Get, "/v1/games/piole/match-status"),
            ("match read", c => c.GetMatchAsync("m-1"), HttpMethod.Get, "/v1/games/piole/matches/m-1"),
            ("mint", c => c.MintTokenAsync("uid-a"), HttpMethod.Post, "/v1/games/piole/tokens"),
        };

        foreach (var (label, call, verb, path) in cases)
        {
            var handler = new FakeHandler().Json("{}");
            using var client = Fixture.Client(handler);

            await call(client);

            Assert.Equal(verb, handler.Requests[0].Method);
            Assert.Equal(path, handler.PathOf(0));
        }
    }

    [Fact]
    public async Task HealthNeedsNoCredential()
    {
        var handler = new FakeHandler().Json("""{"status":"ok"}""");
        using var client = new TopClient(Fixture.BaseUrl, "piole", handler: handler);

        var health = await client.HealthAsync();

        Assert.Equal("ok", health.Status);
        Assert.False(handler.Requests[0].Headers.Contains("X-API-Key"));
        Assert.Equal(Fixture.BaseUrl + "/health", handler.Urls[0]);
    }

    [Fact]
    public async Task SendsTheCredentialAsXApiKey()
    {
        var handler = new FakeHandler().Json("""{"bound":true}""");
        using var client = Fixture.Client(handler, credential: "sekret");

        await client.WhoAmIAsync();

        Assert.Equal("sekret", handler.Requests[0].Headers.GetValues("X-API-Key").Single());
        Assert.Equal("application/json", handler.Requests[0].Headers.Accept.Single().MediaType);
    }

    [Fact]
    public async Task ReadsAProviderBeforeEveryRequest()
    {
        var calls = 0;
        var handler = new FakeHandler().Json("{}");
        using var client = new TopClient(Fixture.BaseUrl, "piole",
            credentialProvider: _ => new ValueTask<string>($"token-{++calls}"), handler: handler);

        await client.ListLeaderboardsAsync();
        await client.ListLeaderboardsAsync();

        Assert.Equal(new[] { "token-1", "token-2" }, handler.Requests.Select(r => r.Headers.GetValues("X-API-Key").Single()));
    }

    [Fact]
    public async Task AddsExtraHeaders()
    {
        var handler = new FakeHandler().Json("{}");
        using var client = new TopClient(Fixture.BaseUrl, "piole", "k",
            headers: new Dictionary<string, string> { ["X-Trace"] = "abc" }, handler: handler);

        await client.WhoAmIAsync();

        Assert.Equal("abc", handler.Requests[0].Headers.GetValues("X-Trace").Single());
    }

    // ----------------------------------------------------------------------- bodies

    [Fact]
    public async Task WritesTheWireNamesTopExpects()
    {
        var handler = new FakeHandler().Json("{}").Json("{}").Json("{}");
        using var client = Fixture.Client(handler);

        await client.SubmitScoreAsync("daily", new ScoreSubmission
        {
            PlayerId = "uid-a",
            Value = 4200,
            Streak = 3,
            Won = true,
            Username = "Alice",
            PlayedAt = 1779264000,
        });

        var score = Fixture.Json(handler.Bodies[0]);
        Assert.Equal("uid-a", score.GetProperty("player_id").GetString());
        Assert.Equal(4200, score.GetProperty("value").GetInt32());
        Assert.Equal(3, score.GetProperty("streak").GetInt32());
        Assert.True(score.GetProperty("won").GetBoolean());
        Assert.Equal(1779264000, score.GetProperty("played_at").GetInt64());
        Assert.False(score.TryGetProperty("PlayerId", out _));

        await client.ReportMatchAsync("daily", new MatchSubmission { Players = ["a", "b"], Winner = "a", Duration = 90 });
        var match = Fixture.Json(handler.Bodies[1]);
        Assert.Equal(new[] { "a", "b" }, match.GetProperty("players").EnumerateArray().Select(p => p.GetString()!).ToList());
        Assert.Equal(90, match.GetProperty("duration").GetInt32());

        await client.JoinQueueAsync("duel", new JoinRequest { PlayerId = "uid-a", MaxWaitMs = 5000, PartyId = "p1", PartySize = 2 });
        var join = Fixture.Json(handler.Bodies[2]);
        Assert.Equal(5000, join.GetProperty("max_wait_ms").GetInt32());
        Assert.Equal("p1", join.GetProperty("party_id").GetString());
        Assert.Equal(2, join.GetProperty("party_size").GetInt32());
    }

    [Fact]
    public async Task OmitsFieldsThatWereNotSet()
    {
        var handler = new FakeHandler().Json("{}");
        using var client = Fixture.Client(handler);

        await client.SaveLeaderboardAsync(new LeaderboardInput { Id = "daily", Kind = LeaderboardKinds.HighScore });
        var body = Fixture.Json(handler.Bodies[0]);

        Assert.Equal("daily", body.GetProperty("id").GetString());
        Assert.False(body.TryGetProperty("ttl_seconds", out _));
        Assert.False(body.TryGetProperty("season", out _));
    }

    [Fact]
    public async Task FillsTheAccountFromTheToken()
    {
        var handler = new FakeHandler().Json("{}").Json("{}");
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        await client.SubmitScoreAsync("daily", new ScoreSubmission { Value = 10 });
        await client.JoinQueueAsync("duel");

        Assert.Equal("uid-alice", Fixture.Json(handler.Bodies[0]).GetProperty("player_id").GetString());
        Assert.Equal("uid-alice", Fixture.Json(handler.Bodies[1]).GetProperty("player_id").GetString());
    }

    [Fact]
    public async Task SendsAnEmptyJsonObjectWhenThereIsNothingToSend()
    {
        var handler = new FakeHandler().Json("{}");
        using var client = Fixture.Client(handler);

        await client.JoinQueueAsync("duel");

        Assert.Equal("{}", handler.Bodies[0]);
    }

    [Fact]
    public async Task SkipsEmptyQueryParameters()
    {
        var handler = new FakeHandler().Json("{}").Json("{}").Json("{}");
        using var client = Fixture.Client(handler);

        await client.GetRankingsAsync("daily");
        await client.GetRankingsAsync("daily", offset: 50, limit: 25);
        await client.GetMatchHistoryAsync("daily", limit: 5);

        Assert.Equal("offset=0", handler.QueryOf(0));
        Assert.Equal("offset=50&limit=25", handler.QueryOf(1));
        Assert.Equal("limit=5", handler.QueryOf(2));
    }

    [Fact]
    public async Task KeepsDotsAndDashesInAnId()
    {
        var handler = new FakeHandler().Json("{}");
        using var client = Fixture.Client(handler);

        await client.GetLeaderboardAsync("season.2026-final");

        Assert.Equal("/v1/games/piole/leaderboards/season.2026-final", handler.PathOf(0));
    }

    // ---------------------------------------------------------------------- results

    [Fact]
    public async Task MapsAPaginatedBoard()
    {
        var handler = new FakeHandler().Json("""
            {"leaderboard_id":"daily","game":"piole","kind":"high_score","direction":"higher","total":2,"page":1,"page_size":50,
             "entries":[{"player_id":"a","username":"Ann","value":90,"rank":1,"tier":"gold","wins":3,"losses":1,"streak":2,"best_streak":4,"games":4,"updated_at":"2026-12-05T10:00:00Z"}]}
            """);
        using var client = Fixture.Client(handler);

        var board = await client.GetRankingsAsync("daily");

        Assert.Equal("high_score", board.Kind);
        Assert.Equal(2, board.Total);
        var entry = Assert.Single(board.Entries);
        Assert.Equal("Ann", entry.Username);
        Assert.Equal(90, entry.Value);
        Assert.Equal("gold", entry.Tier);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), entry.UpdatedAt);
    }

    [Fact]
    public async Task MapsAMatchedStatus()
    {
        var handler = new FakeHandler().Json("""
            {"status":"matched","queue_id":"duel","wait_ms":1200,
             "match":{"code":"m-1","game":"piole","queue_id":"duel","players":["a","b"],"party_ids":["","p1"],"avg_rating":1200.5,"wait_ms":1200,
                      "created_at":"2026-12-05T10:00:00Z","expires_at":"2026-12-05T10:01:00Z"}}
            """);
        using var client = Fixture.Client(handler);

        var status = await client.GetMatchStatusAsync("a");

        Assert.Equal(MatchPhases.Matched, status.Status);
        Assert.Equal("m-1", status.Match!.Code);
        Assert.Equal(["a", "b"], status.Match.Players);
        Assert.Equal(new[] { "", "p1" }, status.Match.PartyIds!.ToList());
        Assert.Equal(60, (int)(status.Match.ExpiresAt - status.Match.CreatedAt).TotalSeconds);
    }

    [Fact]
    public async Task ReadsWhoamiWithoutAnAccount()
    {
        var handler = new FakeHandler().Json("""
            {"bound":true,"game":"piole","account_id":7,"plan":"pro","credential":"game key","player_id":"uid-a","scope":"write"}
            """);
        using var client = Fixture.Client(handler);

        var who = await client.WhoAmIAsync();

        Assert.True(who.Bound);
        Assert.Equal(7, who.AccountId);
        Assert.Equal("game key", who.Credential);
    }

    [Fact]
    public async Task TreatsAnEmptyBodyAsNoFields()
    {
        var handler = new FakeHandler().Json("", HttpStatusCode.Accepted);
        using var client = Fixture.Client(handler);

        Assert.Equal("", (await client.HealthAsync()).Status);
    }

    // ----------------------------------------------------------------------- errors

    [Theory]
    [InlineData("<html>sign in to the wifi</html>")]
    [InlineData("[1]")]
    [InlineData("null")]
    [InlineData("""{"value":"many"}""")]
    public async Task ASuccessThatIsNotTopsAnswerIsAnError(string body)
    {
        using var client = Fixture.Client(new FakeHandler().Text(body));

        var error = await Assert.ThrowsAsync<ResponseException>(() =>
            client.SubmitScoreAsync("daily", new ScoreSubmission { PlayerId = "uid-a", Value = 5 }));

        Assert.IsAssignableFrom<TopException>(error);
        Assert.Equal("/v1/games/piole/leaderboards/daily/scores", error.Path);
        Assert.NotNull(error.Body);
    }

    [Theory]
    [InlineData(401, "api key or player token required")]
    [InlineData(403, "this endpoint needs the game key")]
    [InlineData(403, "you cannot report for another player")]
    [InlineData(403, "this player token is read only")]
    [InlineData(403, "unknown api key")]
    [InlineData(404, "leaderboard not found")]
    [InlineData(404, "queue not found")]
    [InlineData(409, "player is already in a queue")]
    [InlineData(400, "value must be between 0 and 1e12")]
    public async Task CarriesTheServiceSentenceOnApiException(int status, string message)
    {
        var handler = new FakeHandler().Json($$"""{"error":"{{message}}"}""", (HttpStatusCode)status);
        using var client = Fixture.Client(handler);

        var error = await Assert.ThrowsAsync<ApiException>(() => client.WhoAmIAsync());

        Assert.Equal(status, error.Status);
        Assert.Equal(message, error.Message);
        Assert.Equal("/v1/whoami", error.Path);
        Assert.Equal(status is 401 or 403, error.IsAuth);
        Assert.Equal(status == 404, error.IsNotFound);
        Assert.False(error.IsTransient);
    }

    [Fact]
    public async Task ReadsAPlainTextFailureFromAProxy()
    {
        var handler = new FakeHandler().Text("<html>502 Bad Gateway</html>", (HttpStatusCode)502);
        using var client = Fixture.Client(handler);

        var error = await Assert.ThrowsAsync<ApiException>(() => client.HealthAsync());

        Assert.Equal(502, error.Status);
        Assert.Equal("request failed with status 502", error.Message);
        Assert.True(error.IsTransient);
        Assert.Equal("<html>502 Bad Gateway</html>", error.Body);
    }

    [Fact]
    public async Task MapsATransportFailureToNetworkException()
    {
        var handler = new FakeHandler().Fail();
        using var client = Fixture.Client(handler);

        var error = await Assert.ThrowsAsync<NetworkException>(() => client.HealthAsync());

        Assert.False(error.TimedOut);
        Assert.Contains("connection refused", error.Message);
        Assert.IsType<HttpRequestException>(error.InnerException);
    }

    [Fact]
    public async Task ReportsItsOwnTimeoutAsNetworkException()
    {
        var handler = new FakeHandler().Hang();
        using var client = new TopClient(Fixture.BaseUrl, "piole", timeout: TimeSpan.FromMilliseconds(50), handler: handler);

        var error = await Assert.ThrowsAsync<NetworkException>(() => client.HealthAsync());

        Assert.True(error.TimedOut);
        Assert.Equal(50, (int)client.Timeout.TotalMilliseconds);
    }

    [Fact]
    public async Task LetsACallerCancellationThrough()
    {
        var handler = new FakeHandler().Hang();
        using var client = Fixture.Client(handler);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.HealthAsync(cancel.Token));
    }

    // ------------------------------------------------------------------- validation

    [Fact]
    public async Task ChecksIdentifiersBeforeSpendingARequest()
    {
        var handler = new FakeHandler();
        using var client = Fixture.Client(handler);

        await Assert.ThrowsAsync<ConfigException>(() => client.GetLeaderboardAsync("has space"));
        await Assert.ThrowsAsync<ConfigException>(() => client.JoinQueueAsync(""));
        await Assert.ThrowsAsync<ConfigException>(() => client.MintTokenAsync("uid;drop"));
        await Assert.ThrowsAsync<ConfigException>(() => client.GetMatchAsync(new string('x', 129)));
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task SaysWhyAPlayerScopedCallCannotRun()
    {
        var handler = new FakeHandler();
        using var client = Fixture.Client(handler, credential: "game-key");

        var error = await Assert.ThrowsAsync<ConfigException>(() => client.GetPlayerRankAsync("daily"));
        Assert.Contains("player_id is required", error.Message);
        Assert.Empty(handler.Urls);
    }

    [Theory]
    [InlineData("  Alice  ", "Alice")]
    [InlineData("tab\tsep", "tabsep")]
    [InlineData("new\nline", "newline")]
    [InlineData("bell\u0007hop", "bellhop")]
    [InlineData("del\u007fte", "delte")]
    [InlineData("\u00a0Ann\u00a0", "Ann")]
    [InlineData("\u0085Ann\u0085", "Ann")]
    // scope.go:29 drops r < 0x20 || r == 0x7f, so C1 stays in the middle and at the edges.
    [InlineData("a\u0080b", "a\u0080b")]
    [InlineData("\u009fAnn\u009f", "\u009fAnn\u009f")]
    // unicode.IsSpace has no U+200B: a zero-width space is not trimmed and not dropped.
    [InlineData("a\u200Bb", "a\u200Bb")]
    [InlineData("   ", "")]
    public void CleansAUsernameTheWayTheServiceDoes(string input, string expected) =>
        Assert.Equal(expected, Ident.CleanUsername(input));

    [Fact]
    public void CapsAUsernameAtThirtyTwoRunesNotBytes()
    {
        Assert.Equal(32, Ident.CleanUsername(new string('e', 40)).Length);

        // A count of runes, so an emoji is one character and the cut never leaves half of one.
        var capped = Ident.CleanUsername(string.Concat(Enumerable.Repeat("\U0001F3AE", 40)));
        Assert.Equal(32, capped.EnumerateRunes().Count());
        Assert.Equal(64, capped.Length);
    }

    // ---------------------------------------------------------------------- withGame

    [Fact]
    public async Task WithGameRebindsTheNamespaceOnly()
    {
        var handler = new FakeHandler().Json("{}").Json("{}");
        using var client = new TopClient(Fixture.BaseUrl, "piole", "game-key", playerId: "uid-a",
            timeout: TimeSpan.FromSeconds(3), headers: new Dictionary<string, string> { ["X-Trace"] = "t" }, handler: handler);
        using var other = client.WithGame("other_game");

        await other.GetMatchStatusAsync();

        Assert.Equal("/v1/games/other_game/match-status", handler.PathOf(0));
        Assert.Equal("game-key", handler.Requests[0].Headers.GetValues("X-API-Key").Single());
        Assert.Equal("t", handler.Requests[0].Headers.GetValues("X-Trace").Single());
        Assert.Equal(TimeSpan.FromSeconds(3), other.Timeout);
        Assert.Equal("uid-a", other.PlayerId);
        Assert.Equal("piole", client.Game);
    }

    [Fact]
    public void WithGameRefusesABadNamespace()
    {
        using var client = Fixture.Client(new FakeHandler());

        Assert.Throws<ConfigException>(() => client.WithGame("Bad Game"));
    }

    // ----------------------------------------------------------------------- tokens

    [Fact]
    public void MintsLocallyInTheClientsNamespace()
    {
        using var client = new TopClient(Fixture.BaseUrl, "piole", "game-key");

        var token = client.MintTokenLocally(Fixture.Secret, "uid-alice", ttlSeconds: 3600);
        var decoded = PlayerToken.Verify(token, Fixture.Secret);

        Assert.Equal("piole", decoded!.Game);
        Assert.Equal("uid-alice", decoded.PlayerId);
    }

    [Fact]
    public async Task PostsToTheTokenEndpointAndReadsTheResult()
    {
        var handler = new FakeHandler().Json("""
            {"token":"tp1.piole.uid-a.read.1800000000.abc","scope":"read","player_id":"uid-a","expires_at":"2026-12-05T11:00:00Z"}
            """);
        using var client = Fixture.Client(handler);

        var minted = await client.MintTokenAsync("uid-a", scope: TokenScopes.Read, ttlSeconds: 600);

        Assert.Equal("read", minted.Scope);
        var body = Fixture.Json(handler.Bodies[0]);
        Assert.Equal(600, body.GetProperty("ttl_seconds").GetInt32());
        Assert.False(body.TryGetProperty("username", out _));
    }

}
