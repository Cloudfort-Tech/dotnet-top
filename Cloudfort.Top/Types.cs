using System.Text.Json.Serialization;

namespace Cloudfort.Top;

/// <summary>The value kinds a leaderboard ranks by (<c>internal/models/models.go:34-44</c>).</summary>
public static class LeaderboardKinds
{
    /// <summary>Rating ladder moved only by <see cref="TopClient.ReportMatchAsync"/>.</summary>
    public const string Elo = "elo";

    public const string HighScore = "high_score";
    public const string Sum = "sum";
    public const string Latest = "latest";

    /// <summary>Lowest value wins, and the default direction is <c>lower</c>.</summary>
    public const string TimeBest = "time_best";
}

/// <summary>Which end of a board is first (<c>models.go:46-50</c>).</summary>
public static class RankDirections
{
    public const string Higher = "higher";
    public const string Lower = "lower";
}

/// <summary>What a player token may do (<c>internal/api/playertoken.go</c>).</summary>
public static class TokenScopes
{
    public const string Read = "read";
    public const string Write = "write";
}

/// <summary>The three states a matchmaking search is in.</summary>
public static class MatchPhases
{
    public const string Waiting = "waiting";
    public const string Matched = "matched";
    public const string Idle = "idle";
}

/// <summary>One leaderboard inside a game namespace.</summary>
public sealed record Leaderboard
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "";

    [JsonPropertyName("direction")]
    public string Direction { get; init; } = "";

    [JsonPropertyName("season")]
    public string? Season { get; init; }

    [JsonPropertyName("ttl_seconds")]
    public int? TtlSeconds { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Body of <c>POST /v1/games/{game}/leaderboards</c>.</summary>
public sealed record LeaderboardInput
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>Defaults to <c>elo</c> on the server.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    /// <summary>Omit to let the server derive it from <see cref="Kind"/>.</summary>
    [JsonPropertyName("direction")]
    public string? Direction { get; init; }

    [JsonPropertyName("season")]
    public string? Season { get; init; }

    /// <summary>At most one year, counted from the last save of the board; scores do not extend it.</summary>
    [JsonPropertyName("ttl_seconds")]
    public int? TtlSeconds { get; init; }
}

/// <summary>One player's row.</summary>
public sealed record Entry
{
    [JsonPropertyName("player_id")]
    public string PlayerId { get; init; } = "";

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    [JsonPropertyName("value")]
    public double Value { get; init; }

    [JsonPropertyName("rank")]
    public int Rank { get; init; }

    [JsonPropertyName("tier")]
    public string? Tier { get; init; }

    [JsonPropertyName("wins")]
    public int Wins { get; init; }

    [JsonPropertyName("losses")]
    public int Losses { get; init; }

    /// <summary>Drawn matches on an <c>elo</c> board.</summary>
    [JsonPropertyName("draws")]
    public int Draws { get; init; }

    [JsonPropertyName("streak")]
    public int Streak { get; init; }

    [JsonPropertyName("best_streak")]
    public int BestStreak { get; init; }

    [JsonPropertyName("games")]
    public int Games { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Paginated body of a rankings query.</summary>
public sealed record RankResponse
{
    [JsonPropertyName("leaderboard_id")]
    public string LeaderboardId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "";

    [JsonPropertyName("direction")]
    public string Direction { get; init; } = "";

    [JsonPropertyName("season")]
    public string? Season { get; init; }

    [JsonPropertyName("entries")]
    public IReadOnlyList<Entry> Entries { get; init; } = Array.Empty<Entry>();

    [JsonPropertyName("total")]
    public int Total { get; init; }

    [JsonPropertyName("page")]
    public int Page { get; init; }

    [JsonPropertyName("page_size")]
    public int PageSize { get; init; }
}

/// <summary>One player's standing, including where that leaves them in the field.</summary>
public sealed record PlayerRankResponse
{
    [JsonPropertyName("leaderboard_id")]
    public string LeaderboardId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "";

    [JsonPropertyName("player_id")]
    public string PlayerId { get; init; } = "";

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    [JsonPropertyName("rank")]
    public int Rank { get; init; }

    [JsonPropertyName("value")]
    public double Value { get; init; }

    [JsonPropertyName("total_players")]
    public int TotalPlayers { get; init; }

    /// <summary><c>(1 - (rank - 1) / total) * 100</c>.</summary>
    [JsonPropertyName("percentile")]
    public double Percentile { get; init; }

    [JsonPropertyName("tier")]
    public string? Tier { get; init; }

    [JsonPropertyName("wins")]
    public int Wins { get; init; }

    [JsonPropertyName("losses")]
    public int Losses { get; init; }

    /// <summary>Drawn matches on an <c>elo</c> board.</summary>
    [JsonPropertyName("draws")]
    public int Draws { get; init; }

    [JsonPropertyName("streak")]
    public int Streak { get; init; }

    [JsonPropertyName("best_streak")]
    public int BestStreak { get; init; }

    [JsonPropertyName("games")]
    public int Games { get; init; }
}

/// <summary>Body of <c>POST …/leaderboards/{id}/scores</c> for a non-<c>elo</c> board.</summary>
public sealed record ScoreSubmission
{
    /// <summary>Filled in from the client's token when null.</summary>
    [JsonPropertyName("player_id")]
    public string? PlayerId { get; init; }

    /// <summary>0 … 1e12.</summary>
    [JsonPropertyName("value")]
    public double Value { get; init; }

    [JsonPropertyName("streak")]
    public int? Streak { get; init; }

    [JsonPropertyName("won")]
    public bool? Won { get; init; }

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    /// <summary>Unix seconds; the server stamps the current time when null.</summary>
    [JsonPropertyName("played_at")]
    public long? PlayedAt { get; init; }
}

/// <summary>Body of <c>POST …/leaderboards/{id}/matches</c>, which is how an <c>elo</c> rating moves.</summary>
public sealed record MatchSubmission
{
    /// <summary>2 … 16 ids, in the order the new ratings come back.</summary>
    [JsonPropertyName("players")]
    public IReadOnlyList<string> Players { get; init; } = Array.Empty<string>();

    /// <summary>One of <see cref="Players"/>; empty for a draw.</summary>
    [JsonPropertyName("winner")]
    public string? Winner { get; init; }

    [JsonPropertyName("draw")]
    public bool? Draw { get; init; }

    /// <summary>Seconds, kept for the history query.</summary>
    [JsonPropertyName("duration")]
    public int? Duration { get; init; }

    [JsonPropertyName("played_at")]
    public long? PlayedAt { get; init; }
}

/// <summary>One player with the rating the server computed for them.</summary>
public sealed record PlayerValue
{
    [JsonPropertyName("player_id")]
    public string PlayerId { get; init; } = "";

    [JsonPropertyName("value")]
    public double Value { get; init; }
}

/// <summary>Ratings returned by <see cref="TopClient.ReportMatchAsync"/>.</summary>
public sealed record MatchReport
{
    [JsonPropertyName("leaderboard_id")]
    public string LeaderboardId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("ratings")]
    public IReadOnlyList<PlayerValue> Ratings { get; init; } = Array.Empty<PlayerValue>();
}

/// <summary>A recorded outcome, as the history endpoint returns it.</summary>
public sealed record MatchResult
{
    [JsonPropertyName("leaderboard_id")]
    public string LeaderboardId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("players")]
    public IReadOnlyList<string> Players { get; init; } = Array.Empty<string>();

    [JsonPropertyName("winner")]
    public string Winner { get; init; } = "";

    [JsonPropertyName("duration")]
    public int? Duration { get; init; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; init; }
}

/// <summary>Body of <c>GET …/leaderboards/{id}/matches</c>.</summary>
public sealed record MatchHistory
{
    [JsonPropertyName("leaderboard_id")]
    public string LeaderboardId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("matches")]
    public IReadOnlyList<MatchResult> Matches { get; init; } = Array.Empty<MatchResult>();

    [JsonPropertyName("total")]
    public int Total { get; init; }
}

/// <summary>A queue's matchmaking rules, as stored.</summary>
public sealed record QueueConfig
{
    [JsonPropertyName("queue_id")]
    public string QueueId { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Where ratings are read from; falls back to <see cref="QueueId"/>.</summary>
    [JsonPropertyName("leaderboard_id")]
    public string? LeaderboardId { get; init; }

    [JsonPropertyName("min_players")]
    public int MinPlayers { get; init; }

    [JsonPropertyName("max_players")]
    public int MaxPlayers { get; init; }

    [JsonPropertyName("default_wait_ms")]
    public int DefaultWaitMs { get; init; }

    [JsonPropertyName("default_rating_range")]
    public int DefaultRatingRange { get; init; }

    [JsonPropertyName("max_rating_range")]
    public int MaxRatingRange { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Body of <c>POST /v1/games/{game}/queues</c>.</summary>
public sealed record QueueInput
{
    [JsonPropertyName("queue_id")]
    public string QueueId { get; init; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("leaderboard_id")]
    public string? LeaderboardId { get; init; }

    [JsonPropertyName("min_players")]
    public int? MinPlayers { get; init; }

    [JsonPropertyName("max_players")]
    public int? MaxPlayers { get; init; }

    [JsonPropertyName("default_wait_ms")]
    public int? DefaultWaitMs { get; init; }

    [JsonPropertyName("default_rating_range")]
    public int? DefaultRatingRange { get; init; }

    [JsonPropertyName("max_rating_range")]
    public int? MaxRatingRange { get; init; }
}

/// <summary>Body of <c>GET /v1/games/{game}/queues/{queue_id}</c>.</summary>
public sealed record QueueDetail
{
    [JsonPropertyName("config")]
    public QueueConfig Config { get; init; } = new();

    [JsonPropertyName("queue_depth")]
    public int QueueDepth { get; init; }
}

/// <summary>Body of <c>GET …/queues/{queue_id}/stats</c>, over a one-hour window.</summary>
public sealed record QueueStats
{
    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("queue_id")]
    public string QueueId { get; init; } = "";

    [JsonPropertyName("current_depth")]
    public int CurrentDepth { get; init; }

    [JsonPropertyName("window")]
    public string Window { get; init; } = "";

    [JsonPropertyName("avg_wait_ms")]
    public double AvgWaitMs { get; init; }

    [JsonPropertyName("max_wait_ms")]
    public double MaxWaitMs { get; init; }

    [JsonPropertyName("matches_last_hour")]
    public int MatchesLastHour { get; init; }
}

/// <summary>Body of <c>POST …/queues/{queue_id}/join</c>.</summary>
public sealed record JoinRequest
{
    /// <summary>Filled in from the client's token when null.</summary>
    [JsonPropertyName("player_id")]
    public string? PlayerId { get; init; }

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    /// <summary>The caller's own deadline: 1 s minimum, 30 min maximum.</summary>
    [JsonPropertyName("max_wait_ms")]
    public int? MaxWaitMs { get; init; }

    [JsonPropertyName("rating_range")]
    public int? RatingRange { get; init; }

    /// <summary>Whoever knows it can join the party, so make it random and give it to the members only.</summary>
    [JsonPropertyName("party_id")]
    public string? PartyId { get; init; }

    /// <summary>0 and 1 both mean a solo search. Every member sends the same number; another one is refused with 409.</summary>
    [JsonPropertyName("party_size")]
    public int? PartySize { get; init; }
}

/// <summary>The answer to a successful join.</summary>
public sealed record JoinResponse
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = "";

    [JsonPropertyName("queue_id")]
    public string QueueId { get; init; } = "";

    [JsonPropertyName("position")]
    public int Position { get; init; }

    [JsonPropertyName("queue_size")]
    public int QueueSize { get; init; }

    [JsonPropertyName("estimated_wait_ms")]
    public int EstimatedWaitMs { get; init; }
}

/// <summary>A pairing. <see cref="Code"/> is a room id for the realtime layer, not a credential.</summary>
public sealed record Match
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = "";

    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("queue_id")]
    public string QueueId { get; init; } = "";

    [JsonPropertyName("players")]
    public IReadOnlyList<string> Players { get; init; } = Array.Empty<string>();

    /// <summary>
    /// One entry per player, empty for a solo search: keep a party on one side. A player token sees its own
    /// party id and a stand-in (<c>other-party-1</c>) for everybody else's.
    /// </summary>
    [JsonPropertyName("party_ids")]
    public IReadOnlyList<string>? PartyIds { get; init; }

    [JsonPropertyName("avg_rating")]
    public double AvgRating { get; init; }

    [JsonPropertyName("wait_ms")]
    public long WaitMs { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Sixty seconds after it was formed (<c>queue.MatchTTL</c>).</summary>
    [JsonPropertyName("expires_at")]
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Body of <c>GET /v1/games/{game}/match-status</c>.</summary>
public sealed record MatchStatus
{
    /// <summary><c>waiting</c>, <c>matched</c> or <c>idle</c>.</summary>
    [JsonPropertyName("status")]
    public string Status { get; init; } = "";

    [JsonPropertyName("queue_id")]
    public string? QueueId { get; init; }

    [JsonPropertyName("position")]
    public int? Position { get; init; }

    [JsonPropertyName("queue_size")]
    public int? QueueSize { get; init; }

    [JsonPropertyName("match")]
    public Match? Match { get; init; }

    [JsonPropertyName("wait_ms")]
    public long? WaitMs { get; init; }
}

/// <summary>Body of <c>POST /v1/games/{game}/tokens</c>.</summary>
public sealed record MintedToken
{
    [JsonPropertyName("token")]
    public string Token { get; init; } = "";

    [JsonPropertyName("scope")]
    public string Scope { get; init; } = "";

    [JsonPropertyName("player_id")]
    public string PlayerId { get; init; } = "";

    [JsonPropertyName("expires_at")]
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>What the service thinks the presented credential is.</summary>
public sealed record WhoAmI
{
    [JsonPropertyName("bound")]
    public bool Bound { get; init; }

    [JsonPropertyName("game")]
    public string? Game { get; init; }

    [JsonPropertyName("account_id")]
    public long? AccountId { get; init; }

    [JsonPropertyName("plan")]
    public string? Plan { get; init; }

    /// <summary><c>game key</c> or <c>player token</c>.</summary>
    [JsonPropertyName("credential")]
    public string? Credential { get; init; }

    [JsonPropertyName("player_id")]
    public string? PlayerId { get; init; }

    [JsonPropertyName("scope")]
    public string? Scope { get; init; }
}

/// <summary>Health probe body.</summary>
public sealed record HealthResponse
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = "";
}

/// <summary>A leaderboard list.</summary>
public sealed record LeaderboardList
{
    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("leaderboards")]
    public IReadOnlyList<Leaderboard> Leaderboards { get; init; } = Array.Empty<Leaderboard>();
}

/// <summary>A queue list.</summary>
public sealed record QueueList
{
    [JsonPropertyName("game")]
    public string Game { get; init; } = "";

    [JsonPropertyName("queues")]
    public IReadOnlyList<QueueConfig> Queues { get; init; } = Array.Empty<QueueConfig>();
}

/// <summary>The identity a player token proves.</summary>
public sealed record DecodedToken
{
    public required string Game { get; init; }

    public required string PlayerId { get; init; }

    /// <summary><c>read</c> or <c>write</c>.</summary>
    public required string Scope { get; init; }

    /// <summary>Unix seconds; the last usable second is the one before it.</summary>
    public required long Expires { get; init; }
}
