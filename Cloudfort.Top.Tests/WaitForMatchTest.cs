using System.Net;
using System.Text;
using Cloudfort.Top;

namespace Cloudfort.Top.Tests;

/// <summary>
/// The search loop is the part of the SDK a game cannot rewrite around us, so the interesting cases
/// here are what stops the polling and what does not: a refusal ends it, an outage does not, and a
/// timeout must not leave the account in the queue.
/// </summary>
public class WaitForMatchTest
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    private sealed class Recorder : IProgress<MatchStatus>
    {
        public List<MatchStatus> Values { get; } = [];

        public void Report(MatchStatus value) => Values.Add(value);
    }

    private static string Waiting(int position) =>
        $$"""{"status":"waiting","queue_id":"duel","position":{{position}},"queue_size":3}""";

    private const string Matched = """
        {"status":"matched","queue_id":"duel","wait_ms":900,
         "match":{"code":"m-9","game":"piole","queue_id":"duel","players":["uid-a","uid-b"],"avg_rating":1200,"wait_ms":900,
                  "created_at":"2026-12-05T10:00:00Z","expires_at":"2026-12-05T10:01:00Z"}}
        """;

    [Fact]
    public async Task ReturnsTheMatchAfterPolling()
    {
        var handler = new FakeHandler()
            .Json("""{"status":"queued","queue_id":"duel","position":1,"queue_size":1,"estimated_wait_ms":400}""")
            .Json(Waiting(1))
            .Json(Waiting(1))
            .Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var match = await client.WaitForMatchAsync("duel", interval: Tick);

        Assert.Equal("m-9", match.Code);
        Assert.Equal(new[] { "uid-a", "uid-b" }, match.Players.ToList());
        Assert.Equal("/v1/games/piole/queues/duel/join", handler.PathOf(0));
        Assert.Equal("uid-alice", Fixture.Json(handler.Bodies[0]).GetProperty("player_id").GetString());
        Assert.Equal(3, handler.CountOf("/match-status"));
    }

    [Fact]
    public async Task ReportsEveryPollToTheCaller()
    {
        var seen = new Recorder();
        var handler = new FakeHandler().Json("{}").Json(Waiting(2)).Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        await client.WaitForMatchAsync("duel", interval: Tick, onStatus: seen);

        Assert.Equal(new[] { "waiting", "matched" }, seen.Values.Select(s => s.Status).ToList());
        Assert.Equal(2, seen.Values[0].Position);
        Assert.Equal("duel", seen.Values[1].QueueId);
    }

    [Fact]
    public async Task StopsAtOnceWhenTheJoinIsRefused()
    {
        var handler = new FakeHandler().Status(HttpStatusCode.BadRequest, """{"error":"party_size exceeds max_players"}""");
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", new JoinRequest { PartySize = 4 }, interval: Tick, timeout: TimeSpan.FromSeconds(2)));

        Assert.Equal(400, error.Status);
        Assert.Equal("party_size exceeds max_players", error.Message);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task DoesNotWaitOutARefusedPoll()
    {
        var handler = new FakeHandler()
            .Json("{}")
            .Json("""{"error":"player is not in a queue"}""", HttpStatusCode.Forbidden);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromSeconds(2)));

        Assert.Equal(403, error.Status);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task WaitsOutATransientOutage()
    {
        var handler = new FakeHandler()
            .Json("{}")
            .Json("""{"error":"upstream unavailable"}""", (HttpStatusCode)503)
            .Fail()
            .Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var match = await client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("m-9", match.Code);
        Assert.Equal(4, handler.Urls.Count);
    }

    [Fact]
    public async Task LeavesTheQueueWhenTheSearchRunsOut()
    {
        var handler = new FakeHandler().Json("{}").Json(Waiting(4)).Json("""{"status":"ok"}""");
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromMilliseconds(60)));

        Assert.Equal(408, error.Status);
        Assert.Contains("no match in duel", error.Message);
        Assert.Equal("/v1/games/piole/queues/duel/leave", handler.PathOf(handler.Urls.Count - 1));
        Assert.Equal(HttpMethod.Delete, handler.Requests[^1].Method);
        Assert.Contains("player_id=uid-alice", handler.Urls[^1]);
    }

    [Fact]
    public async Task ATimeoutSurvivesAFailingLeave()
    {
        // The polls repeat the waiting answer, so the only request left is the leave, and that one fails.
        var handler = new FakeHandler()
            .Json("{}")
            .Json(Waiting(1))
            .On("/leave", _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":"queue not found"}""", Encoding.UTF8, "application/json"),
            });
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromMilliseconds(60)));

        Assert.Equal(408, error.Status);
        Assert.Contains("no match in duel", error.Message);
    }

    [Fact]
    public async Task UsesTheJoinsOwnDeadlineAsTheCeiling()
    {
        var handler = new FakeHandler().Json("{}").Json(Waiting(1));
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);
        var started = DateTimeOffset.UtcNow;

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", new JoinRequest { MaxWaitMs = 120 }, interval: Tick));

        var elapsed = DateTimeOffset.UtcNow - started;
        Assert.Equal(408, error.Status);
        Assert.InRange(elapsed.TotalMilliseconds, 100, 1000);
        Assert.Contains("120ms", error.Message);
    }

    [Fact]
    public async Task AGameKeySearchMustNameTheAccount()
    {
        var handler = new FakeHandler();
        using var client = new TopClient(Fixture.BaseUrl, "piole", "game-key", handler: handler);

        var error = await Assert.ThrowsAsync<ConfigException>(() => client.WaitForMatchAsync("duel", interval: Tick));

        Assert.Contains("player_id is required", error.Message);

        // Nothing was sent, so no account is stranded in the queue.
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task TheAccountIsWrittenIntoTheJoin()
    {
        var handler = new FakeHandler().Json("{}").Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        await client.WaitForMatchAsync("duel", interval: Tick);

        Assert.Equal("uid-alice", Fixture.Json(handler.Bodies[0]).GetProperty("player_id").GetString());
    }

    [Fact]
    public async Task AGameKeyThatNamesTheAccountWorks()
    {
        var handler = new FakeHandler().Json("{}").Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", "game-key", handler: handler);

        var match = await client.WaitForMatchAsync("duel", new JoinRequest { PlayerId = "uid-b" }, interval: Tick);

        Assert.Equal("m-9", match.Code);
        Assert.Contains("player_id=uid-b", handler.Urls[1]);
    }

    [Fact]
    public async Task ACancelledSearchPropagates()
    {
        var handler = new FakeHandler().Json("{}").Json(Waiting(1));
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancel.Token));
    }

    [Fact]
    public async Task LeavesTheQueueWhenAnOutageLastsUntilTheDeadline()
    {
        var handler = new FakeHandler().Json("{}").Json("""{"error":"down"}""", (HttpStatusCode)503);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.WaitForMatchAsync("duel", interval: Tick, timeout: TimeSpan.FromMilliseconds(60)));

        Assert.Equal(503, error.Status);
        Assert.Equal(1, handler.CountOf("/leave"));
    }

    [Theory]
    [InlineData("5xx", 1)]
    [InlineData("dropped", 1)]
    [InlineData("page", 1)]
    [InlineData("refused", 0)]
    public async Task LeavesWhenTheJoinMayHaveGoneThrough(string join, int leaves)
    {
        var handler = new FakeHandler();
        _ = join switch
        {
            "5xx" => handler.Status(HttpStatusCode.BadGateway),
            "dropped" => handler.Fail(),
            "page" => handler.Text("<html>sign in</html>"),
            _ => handler.Status(HttpStatusCode.Conflict),
        };
        handler.Json("{}");
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        await Assert.ThrowsAnyAsync<TopException>(() => client.WaitForMatchAsync("duel", interval: Tick));

        Assert.Equal(leaves, handler.CountOf("/leave"));
        Assert.Equal(0, handler.CountOf("/match-status"));
    }

    [Fact]
    public async Task EndsWhenTheServiceDropsTheSearch()
    {
        const string idle = """{"status":"idle"}""";
        var handler = new FakeHandler().Json("{}").Json(Waiting(1)).Json(idle);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        var error = await Assert.ThrowsAsync<ApiException>(() => client.WaitForMatchAsync("duel", interval: Tick));

        Assert.Equal(408, error.Status);
        Assert.Contains("the search is over", error.Message);
        Assert.Equal(3, handler.CountOf("/match-status"));
        Assert.Equal(1, handler.CountOf("/leave"));
    }

    [Fact]
    public async Task OneIdleAnswerIsNotTheEnd()
    {
        var handler = new FakeHandler().Json("{}").Json("""{"status":"idle"}""").Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        Assert.Equal("m-9", (await client.WaitForMatchAsync("duel", interval: Tick)).Code);
    }

    [Fact]
    public async Task WaitsOutAPageThatIsNotTops()
    {
        var handler = new FakeHandler().Json("{}").Text("<html>sign in</html>").Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        Assert.Equal("m-9", (await client.WaitForMatchAsync("duel", interval: Tick)).Code);
    }

    [Theory]
    [InlineData(null, 5_000, 5_000)]
    [InlineData(9_000, 5_000, 9_000)]
    [InlineData(null, 7_200_000, 1_800_000)]
    public async Task AsksTheServiceToSearchForAsLongAsTheCallerWaits(int? maxWaitMs, int timeoutMs, int sent)
    {
        var handler = new FakeHandler().Json("{}").Json(Matched);
        using var client = new TopClient(Fixture.BaseUrl, "piole", Fixture.Golden, handler: handler);

        await client.WaitForMatchAsync("duel", new JoinRequest { MaxWaitMs = maxWaitMs }, TimeSpan.FromMilliseconds(timeoutMs), Tick);

        Assert.Equal(sent, Fixture.Json(handler.Bodies[0]).GetProperty("max_wait_ms").GetInt32());
    }
}
