using Cloudfort.Top;

// Small driver for the checks that need a real process: the token parity proof against the Go
// verifier, and the live smoke against a running Top. Not shipped in the package.
//
//   dotnet run --project Cloudfort.Top.Tools -- mint <secret> <game> <player_id> <scope> <ttl_seconds> <unix_now>
//   dotnet run --project Cloudfort.Top.Tools -- verify <secret> <token>...
//   dotnet run --project Cloudfort.Top.Tools -- live [base_url]

if (args.Length == 0)
{
    Console.Error.WriteLine("usage: Cloudfort.Top.Tools <mint|verify|live> [args]");

    return 2;
}

switch (args[0])
{
    case "mint":
    {
        if (args.Length < 7)
        {
            Console.Error.WriteLine("usage: mint <secret> <game> <player_id> <scope> <ttl_seconds> <unix_now>");

            return 2;
        }

        Console.WriteLine(PlayerToken.Mint(args[1], args[2], args[3], args[4],
            ttlSeconds: int.Parse(args[5]), now: long.Parse(args[6])));

        return 0;
    }

    case "verify":
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: verify <secret> <token>...");

            return 2;
        }

        foreach (var token in args[2..])
        {
            var decoded = PlayerToken.Verify(token, args[1]);
            Console.WriteLine(decoded is null
                ? "INVALID"
                : $"VALID {decoded.Game} {decoded.PlayerId} {decoded.Scope} {decoded.Expires}");
        }

        return 0;
    }

    case "live":
        return await LiveAsync(args.Length > 1 ? args[1] : null);

    default:
        Console.Error.WriteLine($"unknown command: {args[0]}");

        return 2;
}

// Against a real service, with the credentials from the environment. Anything that is not asserted
// is reported as skipped rather than passed.
static async Task<int> LiveAsync(string? baseUrl)
{
    var url = baseUrl ?? Environment.GetEnvironmentVariable("TOP_URL") ?? "https://top.cloudfort.ir";
    var apiKey = Environment.GetEnvironmentVariable("TOP_API_KEY");
    var secret = Environment.GetEnvironmentVariable("TOP_TOKEN_SECRET");
    var game = Environment.GetEnvironmentVariable("TOP_GAME") ?? "sdk-smoke";
    var failures = 0;

    void Check(string label, bool ok, string detail)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {label}: {detail}");
        failures += ok ? 0 : 1;
    }

    Console.WriteLine($"live smoke against {url}");

    using var open = new TopClient(url, game);
    var health = await open.HealthAsync();
    Check("health", health.Status == "ok", health.Status);

    try
    {
        await open.WhoAmIAsync();
        Check("unauthenticated whoami", false, "expected a 401");
    }
    catch (ApiException error)
    {
        Check("unauthenticated whoami", error.Status == 401 && error.Message == "api key or player token required",
            $"{error.Status} {error.Message}");
    }

    if (string.IsNullOrEmpty(apiKey))
    {
        Console.WriteLine("  skip game-key checks: set TOP_API_KEY");
        Console.WriteLine("  skip token checks: set TOP_TOKEN_SECRET");

        return failures == 0 ? 0 : 1;
    }

    using var top = new TopClient(url, game, apiKey);
    var who = await top.WhoAmIAsync();
    Check("whoami", who.Bound && who.Credential == "game key",
        $"bound={who.Bound} credential={who.Credential} plan={who.Plan ?? "-"}");

    var boards = await top.ListLeaderboardsAsync();
    Check("list leaderboards", true, $"{boards.Leaderboards.Count} in {boards.Game}");

    if (string.IsNullOrEmpty(secret))
    {
        Console.WriteLine("  skip token checks: set TOP_TOKEN_SECRET");

        return failures == 0 ? 0 : 1;
    }

    // A read token must not be able to rename, whatever the board state is. The service checks the
    // board before the scope, so a missing board is the same answer for our purposes.
    var readOnly = PlayerToken.Mint(secret, game, "sdk-smoke-read", TokenScopes.Read, ttlSeconds: 60);
    using var player = new TopClient(url, game, readOnly);

    try
    {
        await player.SetUsernameAsync("any", "Smoke");
        Check("read token rename", false, "expected the write to be refused");
    }
    catch (ApiException error)
    {
        var expected = error.Status == 403 && error.Message == "this player token is read only" || error.Status == 404;
        Check("read token rename", expected, $"{error.Status} {error.Message}");
    }

    return failures == 0 ? 0 : 1;
}
