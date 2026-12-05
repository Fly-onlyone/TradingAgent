using System.Text;
using System.Text.Json;

namespace TradingAgent.Agent.Knowledge;

/// <summary>
/// Cuts a long text into pieces that overlap. One vector for a long text says little about any part of
/// it; a piece has its own words and its own vector, so a search can find the part that answers.
/// </summary>
public static class Chunker
{
    /// <summary>Longest piece, in characters. About 400 tokens: every embedding model reads that much.</summary>
    public const int PieceLength = 1600;

    /// <summary>
    /// How many characters a piece repeats from the end of the piece before it, at most. A sentence cut
    /// by a boundary is then whole in one of the two.
    /// </summary>
    public const int Overlap = 320;

    /// <summary>
    /// The pieces of <paramref name="text"/>, in its order. A text that fits one piece is one piece; a
    /// text without a word is none.
    /// </summary>
    /// <param name="text">The text to cut.</param>
    /// <param name="length">Longest piece, in characters.</param>
    /// <param name="overlap">Most characters repeated from the piece before. Less than half of <paramref name="length"/>.</param>
    /// <remarks>
    /// A piece ends at the last end of a paragraph in its second half; without one, at the last end of
    /// a sentence; without one, at the last space. Only a run of letters longer than half a piece is cut
    /// inside a word.
    /// </remarks>
    public static IReadOnlyList<string> Split(string? text, int length = PieceLength, int overlap = Overlap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        // Each piece must begin after the one before it began, or the cutting would not end.
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(overlap, length / 2);

        var whole = (text ?? string.Empty).ReplaceLineEndings("\n").Trim();
        if (whole.Length == 0)
        {
            return [];
        }

        var pieces = new List<string>();
        var start = 0;
        while (whole.Length - start > length)
        {
            var end = BreakBefore(whole, start + (length / 2), start + length);
            if (whole[start..end].Trim() is { Length: > 0 } piece)
            {
                pieces.Add(piece);
            }

            start = WordStartAfter(whole, end - overlap, end);
        }

        pieces.Add(whole[start..].Trim());
        return pieces;
    }

    /// <summary>The best place to end a piece: after <paramref name="from"/>, at or before <paramref name="to"/>.</summary>
    private static int BreakBefore(string text, int from, int to)
    {
        var window = text.AsSpan(from, to - from);
        var paragraph = window.LastIndexOf("\n\n");
        if (paragraph >= 0)
        {
            return from + paragraph;
        }

        for (var index = window.Length - 1; index > 0; index--)
        {
            // The end of a sentence is a mark followed by a space, so that "0.05" is not cut in two.
            if (window[index] == '\n' || (char.IsWhiteSpace(window[index]) && window[index - 1] is '.' or '!' or '?' or ';' or ':'))
            {
                return from + index;
            }
        }

        var space = window.LastIndexOfAny(' ', '\t');
        return space >= 0 ? from + space : to;
    }

    /// <summary>
    /// The start of the first word at or after <paramref name="from"/>, so that a piece does not begin
    /// inside a word. <paramref name="from"/> itself when no word begins before <paramref name="before"/>.
    /// </summary>
    private static int WordStartAfter(string text, int from, int before)
    {
        if (from == 0 || char.IsWhiteSpace(text[from - 1]))
        {
            return from;
        }

        for (var index = from; index < before; index++)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                while (index < before && char.IsWhiteSpace(text[index]))
                {
                    index++;
                }

                return index;
            }
        }

        return from;
    }
}

/// <summary>The text of a strategy that is cut into pieces: what it is, and its rules as sentences.</summary>
/// <remarks>
/// The rules are stored as JSON a model or a person wrote, in no fixed form. Their words are what a
/// search looks for, so the names and values are kept and the brackets are not.
/// </remarks>
public static class StrategyText
{
    /// <summary>
    /// The text to cut into pieces; empty when the strategy needs no piece.
    /// </summary>
    /// <remarks>
    /// A strategy without rules whose description fits one piece needs none: the full-text index and the
    /// vector of the strategy itself stand for exactly that text. Any rule makes at least one piece,
    /// because the rules are in neither.
    /// </remarks>
    public static string ForPieces(string description, string? entryRulesJson, string? exitRulesJson, string? riskParamsJson)
    {
        ArgumentNullException.ThrowIfNull(description);
        var text = new StringBuilder(description.Trim());
        var rules = false;
        foreach (var (label, json) in new[] { ("Entry rules", entryRulesJson), ("Exit rules", exitRulesJson), ("Risk", riskParamsJson) })
        {
            if (Readable(json) is { Length: > 0 } part)
            {
                text.Append("\n\n").Append(label).Append(": ").Append(part);
                rules = true;
            }
        }

        return rules || text.Length > Chunker.PieceLength ? text.ToString().Trim() : string.Empty;
    }

    /// <summary>
    /// A stored JSON value as words: "name: value" for a member, the items of a list one after another.
    /// Text that is not JSON is returned as it is.
    /// </summary>
    public static string Readable(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var text = new StringBuilder();
            Append(text, document.RootElement);
            return text.ToString();
        }
        catch (JsonException)
        {
            return json.Trim();
        }
    }

    private static void Append(StringBuilder text, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in element.EnumerateObject())
                {
                    var value = new StringBuilder();
                    Append(value, member.Value);
                    if (value.Length == 0)
                    {
                        continue;
                    }

                    Separate(text);
                    // "text" is the name JsonText.ValidOrWrapped gives to what a person typed: it says nothing.
                    if (member.Name != "text")
                    {
                        text.Append(member.Name.Replace('_', ' ')).Append(": ");
                    }

                    text.Append(value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var value = new StringBuilder();
                    Append(value, item);
                    if (value.Length > 0)
                    {
                        Separate(text);
                        text.Append(value);
                    }
                }

                break;
            case JsonValueKind.String:
                text.Append(element.GetString()!.Trim());
                break;
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                text.Append(element.GetRawText());
                break;
            default:
                break;
        }
    }

    private static void Separate(StringBuilder text)
    {
        if (text.Length == 0)
        {
            return;
        }

        // A rule that ends its own sentence needs no second mark.
        text.Append(text[^1] is '.' or '!' or '?' or ';' or ':' ? " " : "; ");
    }
}
