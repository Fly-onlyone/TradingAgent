using System.Buffers;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TradingAgent.Core.Logging;

/// <summary>Removes credentials and personal paths from text before it is logged or reported.</summary>
/// <remarks>
/// Every log sink and the crash reporter pass their text through here, so a key that ends up in an error
/// message or in a child process's output is never written to disk or sent anywhere.
/// </remarks>
/// <example>
/// <c>Redact("api_key=\"a1b2c3d4e5f6g7\" loading")</c> returns <c>api_key=&lt;redacted:14&gt;" loading</c>.
/// </example>
public static partial class Redactor
{
    private const string JwtMarker = "<jwt:redacted>";

    private static readonly SearchValues<char> _hexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    // The alphabet LongCredentialPattern accepts as a value.
    private static readonly SearchValues<char> _keyCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=_-");

    private static readonly string? _userProfile = NormalizeProfile(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string Redact(string? text) => Redact(text, _userProfile);

    /// <summary>Redacts <paramref name="text"/>, treating <paramref name="userProfile"/> as the home folder.</summary>
    public static string Redact(string? text, string? userProfile)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Order matters: a JWT also looks like a long token value, and must keep its own marker.
        var result = JwtPattern().Replace(text, JwtMarker);
        result = BearerPattern().Replace(result, "$1***");
        result = LongCredentialPattern().Replace(
            result,
            match => string.Create(
                CultureInfo.InvariantCulture,
                $"{match.Groups[1].Value}=<redacted:{match.Groups[2].Length}>"));
        result = AssignedCredentialPattern().Replace(result, "$1=<redacted>");

        var profile = NormalizeProfile(userProfile);
        if (profile is not null)
        {
            result = result.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    /// <summary>True when <paramref name="text"/> holds something <see cref="Redact(string?)"/> treats as a credential.</summary>
    /// <remarks>
    /// The same patterns as the redaction, read more strictly. Redacting one word too many in a log
    /// costs nothing; refusing a sentence a person wants kept does. So a keyword alone is not enough:
    /// <list type="bullet">
    /// <item>"token", "sign" and "bearer" are ordinary words where people talk about coins ("the token
    /// Chainlink", "a bearer instrument"). After them only a value that looks generated counts.</item>
    /// <item>The other keywords name a secret and nothing else. After them a value that is assigned
    /// ("password: abc") counts whatever it looks like.</item>
    /// </list>
    /// </remarks>
    public static bool ContainsCredential(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (JwtPattern().IsMatch(text))
        {
            return true;
        }

        foreach (Match match in BearerPattern().Matches(text))
        {
            if (LooksGenerated(match.ValueSpan[match.Groups[1].Length..]))
            {
                return true;
            }
        }

        foreach (Match match in LongCredentialPattern().Matches(text))
        {
            var keyword = match.Groups[1];
            var value = match.Groups[2];
            var separator = text.AsSpan(keyword.Index + keyword.Length, value.Index - keyword.Index - keyword.Length);
            if (LooksGenerated(value.ValueSpan) || (NamesOnlyASecret(keyword.ValueSpan) && separator.ContainsAny(':', '=')))
            {
                return true;
            }
        }

        foreach (Match match in AssignedCredentialPattern().Matches(text))
        {
            if (NamesOnlyASecret(match.Groups[1].ValueSpan) || LooksGenerated(match.Groups[2].ValueSpan))
            {
                return true;
            }
        }

        return false;
    }

    private static bool NamesOnlyASecret(ReadOnlySpan<char> keyword) =>
        !keyword.Equals("token", StringComparison.OrdinalIgnoreCase)
        && !keyword.StartsWith("sign", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a value a program made: long, or letters and digits mixed through each other.
    /// A ticker changes between letters and digits once or twice ("1000SATS-USDT-SWAP"); a key does all the time.
    /// </summary>
    /// <remarks>
    /// A contract address ("the token 0x6982...1933") is as mixed as a key, and is public. Only the
    /// 40-digit form is let through: 64 hex digits can be a private key.
    /// </remarks>
    private static bool LooksGenerated(ReadOnlySpan<char> value)
    {
        const int MinLength = 8;
        const int LongEnough = 32;
        const int MinSwitches = 3;
        const int AddressDigits = 40;

        value = value.TrimEnd(".,;:!?)]");
        if (value.Length < MinLength)
        {
            return false;
        }

        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && value.Length == AddressDigits + 2
            && !value[2..].ContainsAnyExcept(_hexDigits))
        {
            return false;
        }

        // A long address of a web page is not a key; a long run of key characters is.
        if (value.Length >= LongEnough && !value.ContainsAnyExcept(_keyCharacters))
        {
            return true;
        }

        var switches = 0;
        var lastWasDigit = false;
        var seen = false;
        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character))
            {
                continue;
            }

            var isDigit = char.IsAsciiDigit(character);
            if (seen && isDigit != lastWasDigit)
            {
                switches++;
            }

            lastWasDigit = isDigit;
            seen = true;
        }

        return switches >= MinSwitches;
    }

    private static string? NormalizeProfile(string? path)
    {
        var trimmed = path?.TrimEnd('\\', '/');
        // A root such as "C:" would rewrite every path on the drive.
        return trimmed is { Length: > 3 } ? trimmed : null;
    }

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}")]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"(?i)\b(bearer\s+)(?!<jwt:redacted>)\S+")]
    private static partial Regex BearerPattern();

    // A credential keyword followed, within three separator characters, by a long token-like value:
    // secretKey: aBcDeFgH..., --token abcdefgh..., "passphrase": "..."
    [GeneratedRegex(
        @"(?i)(?<![A-Za-z])(api[_-]?key|secret[_-]?key|passphrase|password|sign(?:ature)?|token)\W{1,3}[""']?(?!<)([A-Za-z0-9+/=_-]{8,})")]
    private static partial Regex LongCredentialPattern();

    // The same keywords with an explicit assignment and a value of any length or alphabet: password=abc
    [GeneratedRegex(
        @"(?i)(?<![A-Za-z])(api[_-]?key|secret[_-]?key|passphrase|password|token)\s*[:=]\s*[""']?(?!<redacted|<jwt:redacted>)([^\s""',;]+)")]
    private static partial Regex AssignedCredentialPattern();
}
