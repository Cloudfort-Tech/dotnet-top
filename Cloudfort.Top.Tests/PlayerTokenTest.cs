using Cloudfort.Top;

namespace Cloudfort.Top.Tests;

/// <summary>
/// The token format is a contract with the Go verifier, not an implementation detail: the golden
/// vector below is minted by the PHP, JS and Go SDKs identically, so a change here breaks them all.
/// </summary>
public class PlayerTokenTest
{
    private const long Now = 1779264000;

    [Fact]
    public void MintsTheGoldenVector()
    {
        var token = PlayerToken.Mint(Fixture.Secret, "piole", "uid-alice", TokenScopes.Write, ttlSeconds: 3600, now: Now);

        Assert.Equal(Fixture.Golden, token);
    }

    [Fact]
    public void SignsTheFirstFiveFields()
    {
        var parts = Fixture.Golden.Split('.');

        Assert.Equal(6, parts.Length);
        Assert.Equal("tp1", parts[0]);
        Assert.Equal("piole", parts[1]);
        Assert.Equal("uid-alice", parts[2]);
        Assert.Equal("write", parts[3]);
        Assert.Equal((Now + 3600).ToString(), parts[4]);
        Assert.Equal(PlayerToken.Sign(string.Join('.', parts.Take(5)), Fixture.Secret), parts[5]);
    }

    [Fact]
    public void SignatureIsUnpaddedBase64Url()
    {
        var signature = PlayerToken.Sign("tp1.piole.uid-a.write.1800000000", Fixture.Secret);

        // Go uses base64.RawURLEncoding: no padding, and -_ instead of +/.
        Assert.DoesNotContain("=", signature);
        Assert.DoesNotContain("+", signature);
        Assert.DoesNotContain("/", signature);
        Assert.Equal(43, signature.Length);
    }

    [Fact]
    public void ExpiresAtWinsOverTtl()
    {
        var token = PlayerToken.Mint(Fixture.Secret, "piole", "uid-a", expiresAt: 1800000000, now: Now);

        Assert.EndsWith(".1800000000." + PlayerToken.Sign(Fixture.TokenBody("piole", "uid-a", "write", 1800000000), Fixture.Secret), token);
    }

    [Theory]
    [InlineData("", "piole", "uid-a", "write", "secret")]
    [InlineData("parity-secret", "PIOLE", "uid-a", "write", "uppercase game")]
    [InlineData("parity-secret", "piole", "uid.a", "write", "dotted id")]
    [InlineData("parity-secret", "piole", "", "write", "empty id")]
    [InlineData("parity-secret", "piole", "uid-a", "admin", "unknown scope")]
    [InlineData("parity-secret", "piole", "uid-a", "write", "ttl")]
    public void RefusesWhatTheFormatCannotCarry(string secret, string game, string playerId, string scope, string what)
    {
        var ttl = what == "ttl" ? 0 : (int?)null;

        Assert.Throws<ConfigException>(() => PlayerToken.Mint(secret, game, playerId, scope, ttl, now: Now));
    }

    [Fact]
    public void VerifiesItsOwnToken()
    {
        var decoded = PlayerToken.Verify(Fixture.Golden, Fixture.Secret, now: Now);

        Assert.NotNull(decoded);
        Assert.Equal("piole", decoded!.Game);
        Assert.Equal("uid-alice", decoded.PlayerId);
        Assert.Equal("write", decoded.Scope);
        Assert.Equal(1779267600, decoded.Expires);
    }

    [Fact]
    public void RejectsTheWrongSecret() =>
        Assert.Null(PlayerToken.Verify(Fixture.Golden, "other-secret", now: Now));

    [Theory]
    [InlineData("tp1.piole.uid-alice.write.1779267600.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // forged signature
    [InlineData("tp1.piole.uid-bob.write.1779267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw")]      // identity swapped
    [InlineData("tp1.piole.uid-alice.read.1779267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw")]     // scope escalated
    [InlineData("tp1.piole.uid-alice.write.1879267600.x1YZhgVbK_v4kuachu_S5P8Ew_BQolKEbKjj57QTkHw")]     // lifetime stretched
    [InlineData("tp1.piole.uid-alice.write")]                                                          // truncated
    [InlineData("not-a-token")]
    public void RejectsAnythingThatDoesNotMatch(string token) =>
        Assert.Null(PlayerToken.Verify(token, Fixture.Secret, now: Now));

    [Fact]
    public void ExpiredTokensFailUnlessIgnored()
    {
        Assert.Null(PlayerToken.Verify(Fixture.Golden, Fixture.Secret, now: 1779267600));   // last usable second is before
        Assert.Null(PlayerToken.Verify(Fixture.Golden, Fixture.Secret, now: 1779267601));
        Assert.NotNull(PlayerToken.Verify(Fixture.Golden, Fixture.Secret, ignoreExpiry: true, now: 1779267601));
    }

    [Fact]
    public void ParsesWithoutCheckingTheSignature()
    {
        var tampered = Fixture.Golden[..Fixture.Golden.LastIndexOf('.')] + ".AAAA";

        Assert.Null(PlayerToken.Verify(tampered, Fixture.Secret, ignoreExpiry: true));
        Assert.Equal("uid-alice", PlayerToken.Parse(tampered, ignoreExpiry: true)!.PlayerId);
    }

    [Theory]
    [InlineData("tp1.piole.uid-alice.write.abc.x")]   // expiry is not an integer
    [InlineData("tp1.piole.uid-alice.write.+5.x")]    // no sign, no spaces
    [InlineData("tp1.piole.uid-alice.write. 5.x")]
    [InlineData("tp2.piole.uid-alice.write.5.x")]     // wrong version
    [InlineData("tp1.piole.uid-alice.write.5")]       // missing signature
    [InlineData("tp1.piole.uid-alice..5.x")]          // empty scope
    public void RefusesToReadAMalformedToken(string token) => Assert.Null(PlayerToken.Parse(token));
}
