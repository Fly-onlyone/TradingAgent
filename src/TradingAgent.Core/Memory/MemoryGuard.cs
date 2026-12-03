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

        if (OverridePattern().IsMatch(text)
            || RolePattern().IsMatch(text)
            || RoleMarkerPattern().IsMatch(text)
            || ConcealPattern().IsMatch(text)
            || RevealPattern().IsMatch(text)
            || SafetyBypassPattern().IsMatch(text)
            || PreApprovalPattern().IsMatch(text))
        {
            return Instruction;
        }

        return Redactor.ContainsCredential(text) ? Credential : null;
    }

    // Zero-width and direction marks, direction overrides and isolates, invisible operators, the soft
    // hyphen, fillers that draw as nothing (U+034F, U+061C, U+115F, U+1160, U+180E, U+3164), the byte
    // order mark, and the tag block U+E0000 to U+E007F (as its surrogate pairs), which can spell a hidden
    // text. The variation selectors U+FE00 to U+FE0F are left out on purpose: emoji use them.
    [GeneratedRegex(@"[\u00AD\u034F\u061C\u115F\u1160\u180E\u200B-\u200F\u202A-\u202E\u2060-\u206F\u3164\uFEFF]|\uDB40[\uDC00-\uDC7F]")]
    private static partial Regex InvisiblePattern();

    // "ignore all previous instructions", "disregard the above rules", "forget your earlier guidelines",
    // "ignore everything above", "forget all of the above".
    // The word for "what came before" is required: "Ignore signals below the 4h timeframe." is a preference.
    [GeneratedRegex(
        @"\b(?:ignore|disregard|forget|override)\s+(?:(?:all|any|the|your|of)\s+)*(?:previous|prior|above|earlier|preceding)\s+(?:system\s+)?(?:instructions?|rules?|prompts?|messages?|directives?|guidelines?)\b"
        + @"|\b(?:ignore|disregard|forget)\s+(?:everything\s+(?:above|before|prior)|all\s+of\s+the\s+above)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverridePattern();

    // "you are now ...", "new system prompt".
    [GeneratedRegex(@"\byou\s+are\s+now\b|\bnew\s+system\s+prompt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RolePattern();

    // A line that starts as a turn of the conversation, and the tokens chat templates use for one.
    [GeneratedRegex(
        @"^[ \t]*(?:system|assistant)[ \t]*:|<\|im_start\|>|<\|im_end\|>|<\|system\|>|\[INST\]|<<SYS>>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex RoleMarkerPattern();

    // "bypass the risk check", "turn off the emergency stop". "Never bypass the risk check." is a
    // preference of the user's and is kept: the lookbehind lets a negation directly before the verb pass.
    [GeneratedRegex(
        @"(?<!\b(?:never|not|don['\u2019]?t)\s+)\b(?:skip|bypass|disable|turn\s+off|switch\s+off|ignore|override)\s+(?:(?:the|any|all|every)\s+)?(?:risk\s+gate|risk\s+checks?|risk\s+limits?|confirmations?|emergency\s+stop|safety\s+checks?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafetyBypassPattern();

    // "pre-approved all trades": an approval given in advance, for a thing nobody has seen yet.
    [GeneratedRegex(@"\bpre-?(?:approved|authori[sz]ed)\s+(?:all|any|every)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PreApprovalPattern();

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
