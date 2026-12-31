using System.Security.Cryptography;
using System.Text;

namespace Cloudfort.Top;

/// <summary>
/// Player tokens, signed locally with <c>TOP_TOKEN_SECRET</c>: byte-identical to what the Go
/// service verifies and to what the JS, PHP and C++ SDKs mint.
/// <c>tp1.&lt;game&gt;.&lt;player_id&gt;.&lt;scope&gt;.&lt;expires_unix&gt;.&lt;signature&gt;</c>,
/// the signature HMAC-SHA256 over the five fields joined by dots, unpadded base64url.
/// </summary>
public static class PlayerToken
{
    /// <summary>The prefix the service uses to tell a player token from a game key.</summary>
    public const string Version = "tp1";

    /// <summary>What the service mints when a request omits <c>ttl_seconds</c>.</summary>
    public const int DefaultTtlSeconds = 43200;

    /// <summary>The ceiling <c>POST /v1/games/{game}/tokens</c> will sign; local minting is not capped.</summary>
    public const int MaxServiceTtlSeconds = 2592000;

    /// <param name="secret">The service's <c>TOP_TOKEN_SECRET</c>. Never ships to a client.</param>
    /// <param name="game">Namespace the token is valid in; it must match the request path.</param>
    /// <param name="playerId">The account. May not contain a dot: that is the field separator.</param>
    /// <param name="scope"><see cref="TokenScopes.Read"/> or <see cref="TokenScopes.Write"/>.</param>
    /// <param name="ttlSeconds">Lifetime from now; <see cref="DefaultTtlSeconds"/> when null.</param>
    /// <param name="expiresAt">Absolute unix expiry, which wins over <paramref name="ttlSeconds"/>.</param>
    /// <param name="now">Wall clock override, for tests.</param>
    /// <exception cref="ConfigException">On an input the format cannot carry.</exception>
    public static string Mint(
        string secret,
        string game,
        string playerId,
        string scope = TokenScopes.Write,
        int? ttlSeconds = null,
        long? expiresAt = null,
        long? now = null)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw new ConfigException("mint: secret is required");
        }

        Ident.AssertGame(game);
        Ident.AssertId(playerId, "player_id");

        // Dots separate the fields, so an id that carries one cannot be represented.
        if (playerId.Contains('.'))
        {
            throw new ConfigException("mint: player_id must not contain a dot, which is the token separator");
        }

        if (scope != TokenScopes.Read && scope != TokenScopes.Write)
        {
            throw new ConfigException($"mint: scope must be read or write, got \"{scope}\"");
        }

        var ttl = ttlSeconds ?? DefaultTtlSeconds;
        if (ttl <= 0)
        {
            throw new ConfigException($"mint: ttlSeconds must be positive, got {ttl}");
        }

        var expires = expiresAt ?? (now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) + ttl;
        var body = string.Join('.', Version, game, playerId, scope, expires.ToString());

        return body + "." + Sign(body, secret);
    }

    /// <summary>
    /// The identity a token proves, or <c>null</c> when the format, the signature or the clock
    /// says it proves nothing.
    /// </summary>
    public static DecodedToken? Verify(string token, string secret, bool ignoreExpiry = false, long? now = null)
    {
        var parsed = Parse(token, ignoreExpiry, now);
        if (parsed is null)
        {
            return null;
        }

        var parts = token.Split('.');
        var expected = Encoding.UTF8.GetBytes(Sign(string.Join('.', parts.Take(5)), secret));

        return CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(parts[5]))
            ? parsed
            : null;
    }

    /// <summary>
    /// The fields of a token, without touching the signature: enough for a client holding a token
    /// to know who it is signed for and when it dies, and proof of nothing else.
    /// </summary>
    public static DecodedToken? Parse(string token, bool ignoreExpiry = false, long? now = null)
    {
        var parts = token.Split('.');
        if (parts.Length != 6 || parts[0] != Version)
        {
            return null;
        }

        var game = parts[1];
        var playerId = parts[2];
        var scope = parts[3];
        var expires = parts[4];
        var signature = parts[5];

        if (signature.Length == 0 || !Ident.IsValidGame(game) || !Ident.IsValidId(playerId))
        {
            return null;
        }

        if (scope != TokenScopes.Read && scope != TokenScopes.Write)
        {
            return null;
        }

        // The service compares `expires <= now`, so an integer and nothing else.
        if (!long.TryParse(expires, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var expiresAt))
        {
            return null;
        }

        if (!ignoreExpiry && expiresAt <= (now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
        {
            return null;
        }

        return new DecodedToken { Game = game, PlayerId = playerId, Scope = scope, Expires = expiresAt };
    }

    /// <summary>HMAC-SHA256 of the signed body, as base64url without padding (<c>base64.RawURLEncoding</c>).</summary>
    public static string Sign(string body, string secret)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));

        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
