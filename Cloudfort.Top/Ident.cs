using System.Text;
using System.Text.RegularExpressions;

namespace Cloudfort.Top;

/// <summary>
/// The identifier rules the service enforces (<c>internal/api/scope.go:17-18</c>), applied
/// before a request leaves, so a bad id fails locally with the same sentence rather than
/// costing a round trip.
/// </summary>
public static partial class Ident
{
    /// <summary>Player, leaderboard, queue and match-code ids: 1-128 characters, dots allowed here.</summary>
    public static Regex IdPattern() => IdRegex();

    /// <summary>Game namespaces: 1-32 lowercase characters, starting alphanumeric.</summary>
    public static Regex GamePattern() => GameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex GameRegex();

    public static bool IsValidId(string? value) => !string.IsNullOrEmpty(value) && IdRegex().IsMatch(value);

    public static bool IsValidGame(string? value) => !string.IsNullOrEmpty(value) && GameRegex().IsMatch(value);

    /// <summary>Returns <paramref name="value"/> when it is a legal id, else throws <see cref="ConfigException"/>.</summary>
    public static string AssertId(string? value, string what = "id")
    {
        if (!IsValidId(value))
        {
            throw new ConfigException($"{what} must match {IdPattern()} but was \"{value}\"");
        }

        return value!;
    }

    /// <summary>Returns <paramref name="value"/> when it is a legal namespace, else throws <see cref="ConfigException"/>.</summary>
    public static string AssertGame(string? value)
    {
        if (!IsValidGame(value))
        {
            throw new ConfigException($"game must match {GamePattern()} but was \"{value}\"");
        }

        return value!;
    }

    /// <summary>
    /// What the service stores for a name: control characters dropped, edges trimmed, at most
    /// 32 characters (<c>scope.go:26-37</c>). Applying it here keeps a UI from showing a name the
    /// board answered with something shorter.
    ///
    /// The two predicates follow Go rather than <see cref="char"/>.IsControl or
    /// <see cref="string.Trim()"/>: Go drops exactly U+0000…U+001F and U+007F (C1, U+0080…U+009F, is
    /// kept), and its space set covers U+0085, U+00A0 and the Zs range while leaving U+200B alone.
    /// </summary>
    public static string CleanUsername(string username)
    {
        var stripped = new List<Rune>(username.Length);

        foreach (var rune in username.EnumerateRunes())
        {
            if (!IsControl(rune.Value))
            {
                stripped.Add(rune);
            }
        }

        var start = 0;
        var end = stripped.Count;

        while (start < end && IsSpace(stripped[start].Value))
        {
            start++;
        }

        while (end > start && IsSpace(stripped[end - 1].Value))
        {
            end--;
        }

        var kept = stripped.GetRange(start, Math.Min(end - start, 32));

        var builder = new StringBuilder(kept.Count * 2);
        foreach (var rune in kept)
        {
            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static bool IsControl(int rune) => rune < 0x20 || rune == 0x7F;

    private static bool IsSpace(int rune) =>
        rune is 0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x20 or 0x85 or 0xA0 or 0x1680 or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000
        || (rune >= 0x2000 && rune <= 0x200A);
}
