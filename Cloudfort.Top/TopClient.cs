using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Cloudfort.Top;

/// <summary>
/// .NET client for Top: leaderboards, ELO ratings and matchmaking over plain HTTP/JSON, with no
/// dependency beyond the base class library.
///
/// It holds either the game key (a server: create boards, report match results, register queues,
/// mint tokens) or one player token (a shipped build: its own account only). A Unity build holds the
/// token; this class is what mints it.
///
/// <code>
/// using var top = new TopClient("https://top.cloudfort.ir", "piole", credential: Environment.GetEnvironmentVariable("TOP_API_KEY"));
/// await top.SaveLeaderboardAsync(new LeaderboardInput { Id = "daily", Kind = LeaderboardKinds.HighScore, TtlSeconds = 86400 });
/// await top.SubmitScoreAsync("daily", new ScoreSubmission { PlayerId = "uid-1", Value = 4200 });
/// var board = await top.GetRankingsAsync("daily", limit: 50);
/// </code>
/// </summary>
public sealed class TopClient : IDisposable
{
    /// <summary>Per-request ceiling.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>What <see cref="WaitForMatchAsync"/> polls at, which is what <c>match-status</c> is built for.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>What <see cref="WaitForMatchAsync"/> waits for when the join did not ask for longer.</summary>
    public static readonly TimeSpan DefaultMatchWait = TimeSpan.FromSeconds(60);

    /// <summary>The longest <c>max_wait_ms</c> the service honours.</summary>
    private const int MaxServiceWaitMs = 30 * 60 * 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _credential;
    private readonly Func<CancellationToken, ValueTask<string>>? _credentialProvider;
    private readonly Dictionary<string, string> _headers;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string? _assumedPlayerId;

    /// <param name="baseUrl">e.g. <c>https://top.cloudfort.ir</c>, with no trailing path.</param>
    /// <param name="game">The namespace every call uses unless <see cref="WithGame"/> says otherwise.</param>
    /// <param name="credential">A game key, or the player token this account was issued.</param>
    /// <param name="credentialProvider">
    /// Read before every request, so a refreshed token is picked up without building a new client.
    /// Wins over <paramref name="credential"/>.
    /// </param>
    /// <param name="playerId">Account assumed by the player-scoped calls; read from a token when omitted.</param>
    /// <param name="timeout">Per-request ceiling.</param>
    /// <param name="headers">Extra headers on every request.</param>
    /// <param name="handler">
    /// Swap in a stub for tests, or one with your own proxy, cache or certificate policy. The client
    /// does not dispose it, so keep it alive at least as long as any client built with it.
    /// </param>
    /// <exception cref="ConfigException">On a URL or namespace Top cannot address.</exception>
    public TopClient(
        string baseUrl,
        string game,
        string? credential = null,
        Func<CancellationToken, ValueTask<string>>? credentialProvider = null,
        string? playerId = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? headers = null,
        HttpMessageHandler? handler = null)
    {
        // Validated before anything is allocated, so a bad address leaves no client to clean up.
        var trimmed = (baseUrl ?? "").Trim();
        if (trimmed.Length == 0)
        {
            throw new ConfigException("baseUrl is required");
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConfigException($"baseUrl must be an absolute http(s) url: {trimmed}");
        }

        BaseUrl = trimmed.TrimEnd('/');
        Game = Ident.AssertGame(game);
        _credential = credential;
        _credentialProvider = credentialProvider;
        _assumedPlayerId = playerId ?? (credential is null ? null : PlayerToken.Parse(credential, ignoreExpiry: true)?.PlayerId);
        Timeout = timeout ?? DefaultTimeout;
        _headers = headers is null ? new Dictionary<string, string>() : new Dictionary<string, string>(headers);

        // An injected handler stays open after this client is disposed: the caller may share it. When
        // we build the handler ourselves the HttpClient owns it, so disposing the client frees the pool.
        _http = handler is null ? new HttpClient(NewHandler()) : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout;
        _ownsHttp = true;
    }

    /// <summary>Copy of a sibling client, sharing its credential and its connection pool.</summary>
    private TopClient(TopClient parent, string game)
    {
        BaseUrl = parent.BaseUrl;
        Game = Ident.AssertGame(game);
        Timeout = parent.Timeout;
        _credential = parent._credential;
        _credentialProvider = parent._credentialProvider;
        _assumedPlayerId = parent._assumedPlayerId;
        _headers = new Dictionary<string, string>(parent._headers);
        _http = parent._http;
        _ownsHttp = false;
    }

    private static HttpMessageHandler NewHandler() => new SocketsHttpHandler
    {
        // Top sits behind a CDN, so a stalled keep-alive connection should be replaced rather than
        // reused forever, and a connect that never completes should fail as a timeout.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(5),
    };

    /// <summary>The base URL, with no trailing slash.</summary>
    public string BaseUrl { get; }

    /// <summary>The namespace this client's paths are built under.</summary>
    public string Game { get; }

    /// <summary>Per-request ceiling.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The account a player credential stands for, when the client can tell.</summary>
    public string? PlayerId => _assumedPlayerId;

    /// <summary>A sibling client bound to another namespace, sharing the credential and the connection pool.</summary>
    public TopClient WithGame(string game) => new(this, game);

    // ------------------------------------------------------------------ open calls

    /// <summary>Load-balancer probe; needs no credential. <c>GET /health</c>.</summary>
    public Task<HealthResponse> HealthAsync(CancellationToken cancellationToken = default) =>
        SendAsync<HealthResponse>(HttpMethod.Get, "/health", null, null, credential: false, cancellationToken);

    /// <summary>What the presented credential resolves to. <c>GET /v1/whoami</c>.</summary>
    public Task<WhoAmI> WhoAmIAsync(CancellationToken cancellationToken = default) =>
        SendAsync<WhoAmI>(HttpMethod.Get, "/v1/whoami", null, null, credential: true, cancellationToken);

    // ---------------------------------------------------------------- leaderboards

    /// <summary><c>GET /v1/games/{game}/leaderboards</c>.</summary>
    public Task<LeaderboardList> ListLeaderboardsAsync(CancellationToken cancellationToken = default) =>
        SendAsync<LeaderboardList>(HttpMethod.Get, Path("leaderboards"), null, null, true, cancellationToken);

    /// <summary>
    /// Creates a board, or replaces the definition of one that exists. Game key only.
    /// <c>POST /v1/games/{game}/leaderboards</c>.
    /// </summary>
    public Task<Leaderboard> SaveLeaderboardAsync(LeaderboardInput input, CancellationToken cancellationToken = default)
    {
        Ident.AssertId(input.Id, "leaderboard id");

        return SendAsync<Leaderboard>(HttpMethod.Post, Path("leaderboards"), null, input, true, cancellationToken);
    }

    /// <summary><c>GET /v1/games/{game}/leaderboards/{id}</c>.</summary>
    public Task<Leaderboard> GetLeaderboardAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync<Leaderboard>(HttpMethod.Get, BoardPath(id), null, null, true, cancellationToken);

    /// <summary>
    /// Clears values and counters, keeping the definition and the match history. Game key only.
    /// <c>POST …/leaderboards/{id}/reset</c>.
    /// </summary>
    public Task<HealthResponse> ResetLeaderboardAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync<HealthResponse>(HttpMethod.Post, BoardPath(id) + "/reset", null, new { }, true, cancellationToken);

    /// <summary>
    /// The board, best first. A limit outside 1…100 is answered as 50 (<c>handler.go:168-171</c>), so
    /// ask for a page rather than a whole board.
    /// <c>GET …/leaderboards/{id}/rankings</c>.
    /// </summary>
    public Task<RankResponse> GetRankingsAsync(string id, int offset = 0, int? limit = null, CancellationToken cancellationToken = default) =>
        SendAsync<RankResponse>(HttpMethod.Get, BoardPath(id) + "/rankings",
            new Dictionary<string, string?> { ["offset"] = offset.ToString(), ["limit"] = Limit(limit) }, null, true, cancellationToken);

    /// <summary>One player's standing, percentile and counters. Defaults to the client's own account.</summary>
    public Task<PlayerRankResponse> GetPlayerRankAsync(string id, string? playerId = null, CancellationToken cancellationToken = default) =>
        SendAsync<PlayerRankResponse>(HttpMethod.Get,
            BoardPath(id) + "/players/" + Encode(Player(playerId)), null, null, true, cancellationToken);

    /// <summary>
    /// Reports a measured value. Refused on an <c>elo</c> board, where only match outcomes move a rating.
    /// <c>POST …/leaderboards/{id}/scores</c>.
    /// </summary>
    public Task<PlayerRankResponse> SubmitScoreAsync(string id, ScoreSubmission score, CancellationToken cancellationToken = default) =>
        SendAsync<PlayerRankResponse>(HttpMethod.Post, BoardPath(id) + "/scores", null, WithPlayer(score), true, cancellationToken);

    /// <summary>
    /// Applies a result to an <c>elo</c> board; the new ratings come back in the order reported. Game key only.
    /// <c>POST …/leaderboards/{id}/matches</c>.
    /// </summary>
    public Task<MatchReport> ReportMatchAsync(string id, MatchSubmission match, CancellationToken cancellationToken = default) =>
        SendAsync<MatchReport>(HttpMethod.Post, BoardPath(id) + "/matches", null, match, true, cancellationToken);

    /// <summary>
    /// The recorded outcomes of a ratings board. A limit outside 1…100 is answered as 20.
    /// <c>GET …/leaderboards/{id}/matches</c>.
    /// </summary>
    public Task<MatchHistory> GetMatchHistoryAsync(string id, string? playerId = null, int? limit = null, CancellationToken cancellationToken = default) =>
        SendAsync<MatchHistory>(HttpMethod.Get, BoardPath(id) + "/matches",
            new Dictionary<string, string?> { ["player_id"] = playerId, ["limit"] = limit?.ToString() }, null, true, cancellationToken);

    /// <summary>
    /// Renames a player's row. A player token may only rename itself.
    /// <c>PUT …/leaderboards/{id}/players/{player_id}/username</c>.
    /// </summary>
    public Task<HealthResponse> SetUsernameAsync(string id, string username, string? playerId = null, CancellationToken cancellationToken = default) =>
        SendAsync<HealthResponse>(HttpMethod.Put,
            BoardPath(id) + "/players/" + Encode(Player(playerId)) + "/username", null, new { username }, true, cancellationToken);

    // ----------------------------------------------------------------------- queues

    /// <summary>
    /// Declares or replaces a queue, whose ratings board must already exist. Game key only.
    /// <c>POST /v1/games/{game}/queues</c>.
    /// </summary>
    public Task<QueueConfig> RegisterQueueAsync(QueueInput input, CancellationToken cancellationToken = default)
    {
        Ident.AssertId(input.QueueId, "queue_id");

        return SendAsync<QueueConfig>(HttpMethod.Post, Path("queues"), null, input, true, cancellationToken);
    }

    /// <summary><c>GET /v1/games/{game}/queues</c>.</summary>
    public Task<QueueList> ListQueuesAsync(CancellationToken cancellationToken = default) =>
        SendAsync<QueueList>(HttpMethod.Get, Path("queues"), null, null, true, cancellationToken);

    /// <summary>A queue's rules and its depth right now.</summary>
    public Task<QueueDetail> GetQueueAsync(string queueId, CancellationToken cancellationToken = default) =>
        SendAsync<QueueDetail>(HttpMethod.Get, QueuePath(queueId), null, null, true, cancellationToken);

    /// <summary>Wait times and match throughput over the last hour.</summary>
    public Task<QueueStats> GetQueueStatsAsync(string queueId, CancellationToken cancellationToken = default) =>
        SendAsync<QueueStats>(HttpMethod.Get, QueuePath(queueId) + "/stats", null, null, true, cancellationToken);

    /// <summary>
    /// Puts one account into a queue. <c>player_id</c> comes from the client's token when the request
    /// leaves it null.
    /// </summary>
    public Task<JoinResponse> JoinQueueAsync(string queueId, JoinRequest? join = null, CancellationToken cancellationToken = default) =>
        SendAsync<JoinResponse>(HttpMethod.Post, QueuePath(queueId) + "/join", null, WithPlayer(join ?? new JoinRequest()), true, cancellationToken);

    /// <summary>Steps out of the queue. <c>DELETE …/queues/{queue_id}/leave</c>.</summary>
    public Task<HealthResponse> LeaveQueueAsync(string queueId, string? playerId = null, CancellationToken cancellationToken = default) =>
        SendAsync<HealthResponse>(HttpMethod.Delete, QueuePath(queueId) + "/leave",
            new Dictionary<string, string?> { ["player_id"] = Player(playerId) }, null, true, cancellationToken);

    /// <summary><c>waiting</c> with a position, <c>matched</c> with the whole match, or <c>idle</c>.</summary>
    public Task<MatchStatus> GetMatchStatusAsync(string? playerId = null, CancellationToken cancellationToken = default) =>
        SendAsync<MatchStatus>(HttpMethod.Get, Path("match-status"),
            new Dictionary<string, string?> { ["player_id"] = Player(playerId) }, null, true, cancellationToken);

    /// <summary>Reads a code back after a <c>matched</c> status, for a client that reconnected.</summary>
    public Task<Match> GetMatchAsync(string code, CancellationToken cancellationToken = default)
    {
        Ident.AssertId(code, "match code");

        return SendAsync<Match>(HttpMethod.Get, Path("matches/" + Encode(code)), null, null, true, cancellationToken);
    }

    /// <summary>
    /// Joins, then polls until the queue answers <c>matched</c>, so the caller ends with a match or an
    /// exception instead of with a loop of its own.
    ///
    /// A refusal stops at once: the queue is missing, the party is too large, the credential is wrong.
    /// A dropped connection, a 5xx and an unreadable answer are waited out, because the player stays queued
    /// while Top is briefly unreachable. When time runs out, or Top says the search is over
    /// (<c>idle</c> twice in a row), the client leaves the queue before it throws, so a search that
    /// ends does not strand the account in the pool. It also leaves when the join fails without a clear
    /// refusal, since that join may have gone through. Cancelling <paramref name="cancellationToken"/>
    /// propagates and does not unjoin, since a cancelled task cannot await the leave.
    /// </summary>
    /// <param name="queueId">The queue to search.</param>
    /// <param name="join">The join body; its <c>max_wait_ms</c> also sets the ceiling when <paramref name="timeout"/> is null.</param>
    /// <param name="timeout">How long to keep polling. Also sent as <c>max_wait_ms</c> when the join names none, so Top searches for as long.</param>
    /// <param name="interval">Poll spacing.</param>
    /// <param name="onStatus">Reported on every poll, for a search timer.</param>
    /// <param name="cancellationToken">Stops the search; it does not unjoin, so leave the queue yourself if the account must disappear at once.</param>
    /// <exception cref="ApiException">Status 408 when the search ran out of time.</exception>
    public async Task<Match> WaitForMatchAsync(
        string queueId,
        JoinRequest? join = null,
        TimeSpan? timeout = null,
        TimeSpan? interval = null,
        IProgress<MatchStatus>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        Ident.AssertId(queueId, "queue_id");

        // The account is resolved before anything is sent: a search cannot be aimed at nobody, and
        // learning that after the join would leave the account sitting in a queue no one polls.
        var request = join ?? new JoinRequest();
        var body = request with
        {
            PlayerId = Player(request.PlayerId),
            MaxWaitMs = request.MaxWaitMs
                ?? (timeout is { } wait ? (int)Math.Clamp(wait.TotalMilliseconds, 1, MaxServiceWaitMs) : null),
        };
        var poll = interval ?? DefaultPollInterval;
        // The join's own deadline is the ceiling unless the caller names one: a search that outlives
        // the player's patience would keep a slot the service has already given up on.
        var budget = timeout
            ?? (request.MaxWaitMs is int waitMs ? TimeSpan.FromMilliseconds(waitMs) : (TimeSpan?)null)
            ?? DefaultMatchWait;

        try
        {
            await JoinQueueAsync(queueId, body, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is ApiException { IsTransient: true } or NetworkException or ResponseException)
        {
            // Without a clear refusal the join may have gone through, and nobody would poll it.
            await TryLeaveAsync(queueId, body.PlayerId!).ConfigureAwait(false);
            throw;
        }

        var deadline = DateTimeOffset.UtcNow + budget;
        var idlePolls = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MatchStatus? status = null;
            try
            {
                status = await GetMatchStatusAsync(body.PlayerId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is ApiException { IsTransient: true } or NetworkException or ResponseException)
            {
                // Only an outage is waited out: a refused call will not succeed on the next tick.
                if (DateTimeOffset.UtcNow + poll >= deadline)
                {
                    await TryLeaveAsync(queueId, body.PlayerId!).ConfigureAwait(false);
                    throw;
                }
            }

            if (status is not null)
            {
                onStatus?.Report(status);

                if (status.Status == MatchPhases.Matched && status.Match is { } match)
                {
                    return match;
                }
            }

            // Top dropped the search, for example at the queue's own default wait. A pairing takes the
            // player out of the queue as well, so one idle answer alone could be that moment.
            if (status is not null)
            {
                idlePolls = status.Status == MatchPhases.Idle ? idlePolls + 1 : 0;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || idlePolls >= 2)
            {
                await TryLeaveAsync(queueId, body.PlayerId!).ConfigureAwait(false);

                throw new ApiException(408, Path("match-status"),
                    idlePolls >= 2
                        ? $"no match in {queueId}: the search is over on the service"
                        : $"no match in {queueId} within {(int)budget.TotalMilliseconds}ms",
                    new Dictionary<string, object> { ["status"] = "timeout", ["queue_id"] = queueId });
            }

            await Task.Delay(remaining < poll ? remaining : poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Leaves at the end of a search; a queue that will not take the leave is not worth a second error.</summary>
    private async Task TryLeaveAsync(string queueId, string playerId)
    {
        try
        {
            await LeaveQueueAsync(queueId, playerId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TopException)
        {
        }
    }

    // ----------------------------------------------------------------------- tokens

    /// <summary>
    /// Mints a player token through the service, for a backend that would rather not hold
    /// <c>TOP_TOKEN_SECRET</c>. Needs the game key, and only exists when the service was started with
    /// a secret; otherwise this answers 404. <c>POST /v1/games/{game}/tokens</c>.
    /// </summary>
    public Task<MintedToken> MintTokenAsync(string playerId, string? scope = null, int? ttlSeconds = null, CancellationToken cancellationToken = default)
    {
        Ident.AssertId(playerId, "player_id");

        return SendAsync<MintedToken>(HttpMethod.Post, Path("tokens"), null,
            new { player_id = playerId, scope, ttl_seconds = ttlSeconds }, true, cancellationToken);
    }

    /// <summary>Signs a token locally instead of asking the service. Needs <c>TOP_TOKEN_SECRET</c>.</summary>
    public string MintTokenLocally(
        string secret,
        string playerId,
        string scope = TokenScopes.Write,
        int? ttlSeconds = null,
        long? expiresAt = null) => PlayerToken.Mint(secret, Game, playerId, scope, ttlSeconds, expiresAt);

    // ---------------------------------------------------------------------- plumbing

    /// <summary>Fills in the account a player credential stands for, or explains why it cannot.</summary>
    private string Player(string? playerId)
    {
        var resolved = playerId ?? _assumedPlayerId;
        if (string.IsNullOrEmpty(resolved))
        {
            throw new ConfigException("player_id is required: pass it, or build the client with a player token");
        }

        return Ident.AssertId(resolved!, "player_id");
    }

    private ScoreSubmission WithPlayer(ScoreSubmission score) =>
        string.IsNullOrEmpty(score.PlayerId) && _assumedPlayerId is not null ? score with { PlayerId = _assumedPlayerId } : score;

    private JoinRequest WithPlayer(JoinRequest join) =>
        string.IsNullOrEmpty(join.PlayerId) && _assumedPlayerId is not null ? join with { PlayerId = _assumedPlayerId } : join;

    private string Path(string suffix) => $"/v1/games/{Game}/{suffix}";

    private string BoardPath(string id)
    {
        Ident.AssertId(id, "leaderboard id");

        return Path("leaderboards/" + Encode(id));
    }

    private string QueuePath(string queueId)
    {
        Ident.AssertId(queueId, "queue_id");

        return Path("queues/" + Encode(queueId));
    }

    private static string Encode(string value) => Uri.EscapeDataString(value);

    private static string? Limit(int? limit) => limit?.ToString();

    private static Dictionary<string, string> CleanQuery(Dictionary<string, string?> query)
    {
        var kept = new Dictionary<string, string>();

        foreach (var (name, value) in query)
        {
            if (!string.IsNullOrEmpty(value))
            {
                kept[name] = value!;
            }
        }

        return kept;
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        Dictionary<string, string?>? query,
        object? body,
        bool credential,
        CancellationToken cancellationToken)
    {
        var url = BaseUrl + path;
        if (query is not null)
        {
            var kept = CleanQuery(query);
            if (kept.Count > 0)
            {
                url += "?" + string.Join("&", kept.Select(pair => $"{Encode(pair.Key)}={Encode(pair.Value)}"));
            }
        }

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        foreach (var (name, value) in _headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (credential)
        {
            var presented = _credentialProvider is null
                ? _credential
                : await _credentialProvider(cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(presented))
            {
                request.Headers.TryAddWithoutValidation("X-API-Key", presented);
            }
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);

        try
        {
            using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            var payload = Decode(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));

            if (response.IsSuccessStatusCode)
            {
                return Read<T>(payload, path);
            }

            throw new ApiException((int)response.StatusCode, path, Detail(payload, (int)response.StatusCode), payload);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NetworkException(path, $"top request timed out after {(int)Timeout.TotalMilliseconds}ms", timedOut: true);
        }
        catch (HttpRequestException error)
        {
            throw new NetworkException(path, $"top request failed: {error.Message}", timedOut: false, inner: error);
        }
    }

    /// <summary>
    /// A 2xx answer as the type the call promises. An empty body has no fields, but a page that is not
    /// Top's JSON, such as a captive portal's, is an error: read as an answer it would look like a score of 0.
    /// </summary>
    private static T Read<T>(object? payload, string path)
    {
        try
        {
            var value = payload switch
            {
                null => JsonSerializer.Deserialize<T>("{}", JsonOptions),
                JsonElement json => json.Deserialize<T>(JsonOptions),
                _ => default,
            };

            return value ?? throw new ResponseException(path, payload);
        }
        catch (JsonException error)
        {
            throw new ResponseException(path, payload, error);
        }
    }

    /// <summary>The parsed JSON root, the raw text when the answer was not JSON, or null for an empty body.</summary>
    private static object? Decode(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);

            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // A proxy page in place of the service's JSON is worth seeing as it arrived.
            return text;
        }
    }

    /// <summary>
    /// The service's own sentence for a failure, which is what makes a 403 readable in a log: Top
    /// answers every guard with <c>{"error": "…"}</c>.
    /// </summary>
    private static string Detail(object? payload, int status) => payload switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } element
            when element.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            => error.GetString()!,
        _ => $"request failed with status {status}",
    };

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
