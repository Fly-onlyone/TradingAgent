using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TradingAgent.Agent.Atk;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Runs;
using TradingAgent.Core.Agent;
using TradingAgent.Data.Agent;

namespace TradingAgent.Agent.Memory;

/// <summary>
/// What the two runs that write memories by themselves have in common: <see cref="MemoryAutoSaver"/>
/// and <see cref="MemoryConsolidator"/>. Each gives the model text to read in blocks, asks for JSON,
/// and trusts nothing of the answer.
/// </summary>
/// <remarks>
/// Kept in one place on purpose. A fix to how a text is fenced, or to how the hidden session is
/// cleaned up, must reach both runs; with two copies one of them would be forgotten.
/// </remarks>
internal static partial class MemoryRun
{
    /// <summary>The first line of the turn.</summary>
    internal const string Opening = "This is an automatic step of the app. Nobody is watching and no tool can be called.";

    /// <summary>The most tags one memory written by the app carries.</summary>
    internal const int MaxTags = 5;

    /// <summary>The longest tag a memory written by the app carries.</summary>
    internal const int MaxTagCharacters = 40;

    /// <summary>How many objects of a reply are tried before it counts as unreadable.</summary>
    private const int MaxObjectsTried = 20;

    /// <summary>
    /// One turn in a hidden session that cannot trade and can call no tool. Returns the reply, or null
    /// when the run did not complete. The session is deleted whatever happened.
    /// </summary>
    /// <param name="sessions">Creates and deletes the hidden session.</param>
    /// <param name="blocks">Keeps the session from trading for the time of the run.</param>
    /// <param name="runner">Runs the turn.</param>
    /// <param name="purpose">
    /// <see cref="SessionPurpose.Memory"/> or <see cref="SessionPurpose.Consolidation"/>: the two
    /// purposes <see cref="Tools.SessionToolGate"/> refuses every tool call of.
    /// </param>
    /// <param name="title">The session's title. No screen shows it.</param>
    /// <param name="blockReason">Why the run may not trade, for the risk gate to say.</param>
    /// <param name="prompt">The whole turn.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    internal static async Task<string?> AskAsync(
        AgentSessionRepository sessions,
        SessionWriteBlocks blocks,
        AgentRunner runner,
        SessionPurpose purpose,
        string title,
        string blockReason,
        string prompt,
        CancellationToken cancellationToken)
    {
        if (purpose is not (SessionPurpose.Memory or SessionPurpose.Consolidation))
        {
            // Any other purpose could call tools, and the text of the turn could ask it to.
            throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "A hidden memory run needs a purpose that can call no tool.");
        }

        // A helper's session: the chat list leaves those out, and so does the search of past chats.
        var hidden = sessions.Create(SessionKind.Subagent, title, purpose: purpose);
        try
        {
            blocks.Block(hidden.Id, blockReason);
            var result = await runner.RunAsync(hidden.Id, prompt, cancellationToken).ConfigureAwait(false);
            return result.Reply is { Status: MessageStatus.Complete } reply ? reply.Content : null;
        }
        finally
        {
            blocks.Release(hidden.Id);
            // It holds a copy of what the model was given and no screen shows it.
            sessions.Delete(hidden.Id);
        }
    }

    /// <summary>
    /// Reads the list named <paramref name="listName"/> of the first object of a reply that has one.
    /// Null when the reply holds no such object.
    /// </summary>
    /// <remarks>
    /// The reply was written by a model: it may stand in a Markdown code fence and have prose before or
    /// after it. One value is tried from each <c>{</c> on, so a brace in the prose does no harm.
    /// </remarks>
    internal static T? ReadList<T>(string? reply, string listName, Func<JsonElement, T> read)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(reply);
        var tried = 0;
        for (var start = Array.IndexOf(bytes, (byte)'{'); start >= 0 && tried < MaxObjectsTried; start = Array.IndexOf(bytes, (byte)'{', start + 1), tried++)
        {
            // One value is read from each "{" on; what follows it is not looked at.
            var reader = new Utf8JsonReader(
                bytes.AsSpan(start),
                new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            try
            {
                if (!JsonDocument.TryParseValue(ref reader, out var document))
                {
                    continue;
                }

                using (document)
                {
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty(listName, out var list)
                        && list.ValueKind == JsonValueKind.Array)
                    {
                        return read(list);
                    }
                }
            }
            catch (JsonException)
            {
                // Not an object from here on: a brace in the prose. The next one is tried.
            }
        }

        return null;
    }

    /// <summary>A member's text without the space around it; null when it is missing, not text, or blank.</summary>
    internal static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text
            ? text
            : null;

    /// <summary>
    /// One line of plain text of at most <paramref name="most"/> characters, in which no tag of a block is left.
    /// </summary>
    /// <remarks>
    /// A text given to the model inside a block can therefore neither end its block nor start a line of
    /// its own. Every text that goes into a block goes through here; a new block must do the same.
    /// </remarks>
    internal static string OneLine(string text, int most)
    {
        // Format characters first, then spaces: a zero-width space inside "</conversation>" and a line
        // break between "<" and "/conversation>" must both be gone before the tag is looked for.
        var line = BlockTag().Replace(WhiteSpace().Replace(WithoutFormatCharacters(text), " "), "(tag)").Trim();
        if (line.Length <= most)
        {
            return line;
        }

        // Half of a character that takes two would make the text unfit to send.
        var end = char.IsHighSurrogate(line[most - 1]) ? most - 1 : most;
        return string.Concat(line.AsSpan(0, end).TrimEnd(), " ...");
    }

    /// <summary>
    /// The text without its Unicode format characters (category Cf): zero-width spaces and joiners,
    /// direction marks, the invisible "tag" letters.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Such a character shows nothing and is not white space. Left inside a tag
    /// (<c>&lt;/conver</c>, U+200B, <c>sation&gt;</c>) it hides the tag from <see cref="BlockTag"/>, and
    /// a model may still read the tag. They are taken out without a trace, and before the tags are
    /// looked for, so what they hid is found.
    /// </para>
    /// <para>
    /// Read by code point, not by <see cref="char"/>: the invisible tag letters (U+E0000 to U+E007F)
    /// take two, and a regular expression over <see cref="char"/> sees two surrogates, not a format
    /// character.
    /// </para>
    /// </remarks>
    internal static string WithoutFormatCharacters(string text)
    {
        StringBuilder? kept = null;
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                // The first one found: everything before it is kept as it is.
                kept ??= new StringBuilder(text.Length).Append(text, 0, index);
            }
            else
            {
                kept?.Append(text, index, rune.Utf16SequenceLength);
            }

            index += rune.Utf16SequenceLength;
        }

        return kept?.ToString() ?? text;
    }

    /// <summary>The different words of several texts, split as <see cref="KnowledgeSearch.Likeness"/> splits them.</summary>
    internal static HashSet<string> WordsOf(IEnumerable<string> texts) =>
        new(texts.SelectMany(KnowledgeSearch.WordsOf), StringComparer.Ordinal);

    /// <summary>
    /// True when at least <paramref name="share"/> of the different words of <paramref name="text"/>
    /// occur in <paramref name="known"/>. False for a text without a word that counts.
    /// </summary>
    /// <param name="text">A text a model wrote.</param>
    /// <param name="known">The words of the texts it must rest on, from <see cref="WordsOf"/>.</param>
    /// <param name="share">Between 0 and 1.</param>
    /// <param name="notCounted">Words that count neither for nor against the text; null for none.</param>
    /// <remarks>
    /// The one rule both runs use to tell a text that says what its sources said from one that says
    /// something else. It is coarse on purpose: it counts words, it does not understand them. A text
    /// about something else fails it; one wrong word in a text about the same thing does not.
    /// </remarks>
    internal static bool RestsOn(string text, HashSet<string> known, double share, HashSet<string>? notCounted = null)
    {
        var words = KnowledgeSearch.WordsOf(text);
        if (notCounted is not null)
        {
            words.ExceptWith(notCounted);
        }

        return words.Count > 0 && words.Count(known.Contains) >= words.Count * share;
    }

    // An opening or closing tag of one of the blocks of either run, in any case, with or without spaces
    // inside, closed or not. A new block needs its name here, or a text could close it.
    [GeneratedRegex(@"<\s*/?\s*(conversation|existing_memories|trade_outcome|memories)\b\s*>?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockTag();

    // Line breaks, tabs and control characters. They become one space, never nothing: taken out
    // without a trace, a control character inside "</conver" "sation>" would make it the tag.
    [GeneratedRegex(@"[\s\p{Cc}]+")]
    private static partial Regex WhiteSpace();
}
