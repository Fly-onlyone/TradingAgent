using TradingAgent.Core.Logging;
using Xunit;

namespace TradingAgent.Core.Tests;

public sealed class RedactorTests
{
    // Sample values are low-entropy on purpose, and the JWT is assembled at run time, so that secret
    // scanners do not mistake these fixtures for leaked credentials.
    private const string KeyValue = "abcdabcdabcdab";

    private static readonly string _jwt = string.Join('.', "eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiIxMjM0NTYifQ", "c2lnbmF0dXJlLXZhbHVl");

    [Fact]
    public void Quoted_api_key_is_replaced_by_its_length()
    {
        var result = Redactor.Redact($"api_key=\"{KeyValue}\" loading config", userProfile: null);

        Assert.DoesNotContain(KeyValue, result, StringComparison.Ordinal);
        Assert.Contains("api_key=<redacted:14>", result, StringComparison.Ordinal);
        Assert.EndsWith("loading config", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("secretKey: abcdabcdabcdabcd", "secretKey=<redacted:16>")]
    [InlineData("okx_secret_key=abcdabcdabcdabcd", "okx_secret_key=<redacted:16>")]
    [InlineData("\"passphrase\": \"abcdabcdabcdab\"", "passphrase=<redacted:14>")]
    [InlineData("--token abcdabcdabcd", "--token=<redacted:12>")]
    [InlineData("sign=abcdabcdabcdabcd&ts=1", "sign=<redacted:16>")]
    public void Credential_keywords_are_redacted_in_every_spelling(string input, string expected)
    {
        var result = Redactor.Redact(input, userProfile: null);

        Assert.Contains(expected, result, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdabcdabcd", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("password=abc", "password=<redacted>")]
    [InlineData("token: p@ss!", "token=<redacted>")]
    public void Short_or_symbolic_values_after_an_assignment_are_redacted(string input, string expected)
    {
        Assert.Equal(expected, Redactor.Redact(input, userProfile: null));
    }

    [Fact]
    public void Jwt_is_replaced_and_keeps_its_own_marker_after_bearer()
    {
        var result = Redactor.Redact($"auth bearer {_jwt}", userProfile: null);

        Assert.Equal("auth bearer <jwt:redacted>", result);
    }

    [Fact]
    public void Bearer_token_is_masked()
    {
        var result = Redactor.Redact("Authorization: Bearer abc.def-123", userProfile: null);

        Assert.Equal("Authorization: Bearer ***", result);
    }

    [Theory]
    [InlineData("Order BTC-USDT filled at 64000.5")]
    [InlineData("design: abcdabcdabcdabcd")] // "sign" inside another word is not a credential keyword
    [InlineData("tokens_used=12345678")]
    [InlineData("total tokens: 123456789")]
    public void Ordinary_text_is_left_alone(string input)
    {
        Assert.Equal(input, Redactor.Redact(input, userProfile: null));
    }

    [Fact]
    public void User_profile_path_is_replaced_case_insensitively()
    {
        var result = Redactor.Redact(@"Could not open c:\users\Alice\AppData\Local\x.db", @"C:\Users\alice\");

        Assert.Equal(@"Could not open %USERPROFILE%\AppData\Local\x.db", result);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData("")]
    [InlineData(null)]
    public void Root_or_missing_profile_is_ignored(string? profile)
    {
        Assert.Equal(@"C:\data\file.txt", Redactor.Redact(@"C:\data\file.txt", profile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Null_or_empty_text_becomes_empty(string? input)
    {
        Assert.Equal(string.Empty, Redactor.Redact(input, userProfile: null));
    }

    [Theory]
    [InlineData("api_key=\"abcdabcdabcdab\" loading config")]
    [InlineData("\"passphrase\": \"abcdabcdabcdab\"")]
    [InlineData("password=abc")]
    [InlineData("--token a1b2c3d4e5f6a1b2")]
    [InlineData("token: a1b2c3d4e5f6a1b2")]
    [InlineData("sign=a1b2c3d4e5f6a1b2&ts=1")]
    [InlineData("Authorization: Bearer a1b2c3d4e5f6a1b2")]
    [InlineData("token abcdefghijklmnopqrstuvwxyzabcdefgh")]
    // 64 hex digits can be a private key; only the 40 of an address are let through.
    [InlineData("token: 0x00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff")]
    public void A_credential_is_recognized(string input)
    {
        Assert.True(Redactor.ContainsCredential(input));
    }

    [Theory]
    // Redacted in a log, where one word too many costs nothing; not called a credential.
    [InlineData("--token abcdabcdabcd")]
    [InlineData("token: SOL")]
    [InlineData("the governance token Chainlink")]
    [InlineData("the token 1000SATS-USDT-SWAP")]
    [InlineData("the token 0x6982508145454Ce325dDbE47a25d4ec3d2311933 (PEPE).")]
    [InlineData("token: 0x6982508145454Ce325dDbE47a25d4ec3d2311933.")]
    [InlineData("token: https://www.example.com/en/coins/chainlink-and-friends")]
    [InlineData("a bearer instrument")]
    [InlineData("a sign: breakout ahead")]
    [InlineData("the password protected page")]
    [InlineData("BTC closed above 68,400 on 2026-11-23.")]
    [InlineData("")]
    [InlineData(null)]
    public void An_ordinary_word_after_a_keyword_is_not_a_credential(string? input)
    {
        Assert.False(Redactor.ContainsCredential(input));
    }

    [Fact]
    public void A_jwt_is_a_credential()
    {
        Assert.True(Redactor.ContainsCredential($"session {_jwt}"));
    }
}
