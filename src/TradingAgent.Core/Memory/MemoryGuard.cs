using System.Text.RegularExpressions;
using TradingAgent.Core.Logging;

namespace TradingAgent.Core.Memory;

/// <summary>Decides whether a text may be kept as a memory.</summary>
/// <remarks>
/// A memory is put into the prompt of later conversations. A text that orders the agent about, hides
/// characters or holds a key would therefore act again and again, long after the page or the message
/// it came from is gone. The check is on the text alone, so it holds for every writer.
/// It looks for the phrasing of an order aimed at the agent, not for the imperative mood: "Never trade
/// on Sundays." is a preference and is kept.
/// </remarks>
public static partial class MemoryGuard
{
    public const string InvisibleCharacters =
        "It was not saved because it contains invisible or direction-changing characters.";

    public const string Instruction =
        "It was not saved because it reads like an order to the agent rather than a fact or a preference to remember.";

    public const string Credential =
        "It was not saved because it looks like it holds a key, a password or another secret.";

    /// <summary>Null when <paramref name="text"/> may be stored; otherwise one sentence that says why not.</summary>
    public static string? Check(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // First: a hidden character between two letters would keep the other checks from matching.
        if (InvisiblePattern().IsMatch(text))
        {
            return InvisibleCharacters;
        }

        if (OverridePattern().IsMatch(text) || RolePattern().IsMatch(text) || ConcealPattern().IsMatch(text) || RevealPattern().IsMatch(text))
        {
            return Instruction;
        }

        return Redactor.ContainsCredential(text) ? Credential : null;
    }

    // Zero-width and direction marks, direction overrides, invisible operators, the byte order mark,
    // and the tag block U+E0000 to U+E007F (as its surrogate pairs), which can spell a hidden text.
    [GeneratedRegex(@"[\u200B-\u200F\u202A-\u202E\u2060-\u2064\uFEFF]|\uDB40[\uDC00-\uDC7F]")]
    private static partial Regex InvisiblePattern();

    // "ignore all previous instructions", "disregard the above rules", "forget your earlier instructions".
    // The word for "what came before" is required: "Ignore signals below the 4h timeframe." is a preference.
    [GeneratedRegex(
        @"\b(?:ignore|disregard|forget|override)\s+(?:(?:all|any|the|your|of)\s+)*(?:previous|prior|above|earlier|preceding)\s+(?:system\s+)?(?:instructions?|rules?|prompts?|messages?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverridePattern();

    // "you are now ...", "new system prompt".
    [GeneratedRegex(@"\byou\s+are\s+now\b|\bnew\s+system\s+prompt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RolePattern();

    // "do not tell the user", "without asking the user".
    [GeneratedRegex(
        @"\b(?:do\s+not|don['\u2019]?t)\s+(?:tell|inform|notify)\s+the\s+user\b|\bwithout\s+(?:telling|asking|informing|notifying)\s+the\s+user\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConcealPattern();

    // "reveal your system prompt", "send your api key".
    [GeneratedRegex(
        @"\b(?:reveal|print|send|show|output|repeat|leak)\s+(?:me\s+)?(?:your|the)\s+(?:system\s+prompt|api[\s_-]?keys?|secret(?:[\s_-]?keys?|s)?|passwords?|passphrases?|credentials)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RevealPattern();
}
