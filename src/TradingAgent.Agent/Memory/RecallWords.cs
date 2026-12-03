using System.Collections.Frozen;

namespace TradingAgent.Agent.Memory;

/// <summary>The words of a message that say what it is about.</summary>
/// <remarks>
/// <para>
/// Recall looks for these words only. The full-text score cannot tell "what" from "leverage": it
/// counts a word as telling when few stored items hold it, and by chance few of one person's memories
/// hold "what". So the words of grammar and of politeness are taken out before the search, here.
/// </para>
/// <para>
/// A message with none of the other words ("hello", "thanks, that helps") is small talk. Nothing is
/// searched for it, and no embedding is asked for.
/// </para>
/// <para>
/// The list is English. A message in another language keeps all its words and is held to the scores
/// alone. A word is cut the way the full-text index cuts it: letters and digits, lower case.
/// </para>
/// </remarks>
internal static class RecallWords
{
    /// <summary>The most words taken from one message. The full-text query reads no more.</summary>
    public const int Most = 12;

    private static readonly FrozenSet<string> _empty = new[]
    {
        // Grammar.
        "an", "the", "and", "or", "but", "if", "then", "so", "than", "too", "very", "just", "only", "also", "not", "no", "nor",
        "me", "my", "mine", "we", "us", "our", "ours", "you", "your", "yours", "he", "him", "his", "she", "her", "hers", "it", "its",
        "they", "them", "their", "theirs", "this", "that", "these", "those", "here", "there",
        "am", "is", "are", "was", "were", "be", "been", "being", "do", "does", "did", "doing", "done", "have", "has", "had", "having",
        "will", "would", "shall", "should", "can", "could", "may", "might", "must",
        "what", "which", "who", "whom", "whose", "when", "where", "why", "how",
        "to", "of", "in", "on", "at", "by", "for", "with", "about", "from", "into", "as",
        "any", "some", "all", "each", "every", "both", "few", "more", "most", "other", "such", "own", "same", "much", "many",
        "again", "once", "now", "ever", "still", "yet",
        // What an apostrophe leaves behind ("don't" is read as "don" and "t"), and the same typed without one.
        "don", "doesn", "didn", "isn", "aren", "wasn", "wouldn", "couldn", "shouldn", "ve", "ll", "re",
        "im", "ive", "dont", "doesnt", "didnt", "isnt", "cant", "whats", "thats", "lets",
        // Politeness and filler.
        "yes", "yeah", "yep", "nope", "ok", "okay", "sure", "please", "thanks", "thank", "thx", "hello", "hi", "hey", "bye", "goodbye",
        "welcome", "sorry", "great", "good", "nice", "cool", "fine", "well", "right", "really", "maybe", "perhaps",
        "help", "helps", "helped", "helpful", "morning", "afternoon", "evening", "night",
        // Words every conversation has, whatever it is about.
        "time", "today", "day", "moment", "thing", "things", "way", "lot", "bit",
        // Verbs that fit every request.
        "let", "get", "got", "go", "going", "know", "think", "want", "need", "like", "tell", "say", "said", "see", "make", "made",
        "give", "show", "look", "use",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The telling words of <paramref name="text"/>, each once, in the order they stand, at most <see cref="Most"/>.</summary>
    public static IReadOnlyList<string> Of(string? text)
    {
        var words = new List<string>();
        foreach (var word in Split(text))
        {
            if (words.Count == Most)
            {
                break;
            }

            if (!_empty.Contains(word) && !words.Contains(word))
            {
                words.Add(word);
            }
        }

        return words;
    }

    /// <summary>How many of <paramref name="words"/> stand in <paramref name="text"/> as whole words.</summary>
    public static int Shared(IReadOnlyList<string> words, string text)
    {
        var held = Split(text).ToHashSet(StringComparer.Ordinal);
        return words.Count(held.Contains);
    }

    /// <summary>Every run of letters and digits of two characters or more, in lower case.</summary>
    private static IEnumerable<string> Split(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length && char.IsLetterOrDigit(text[index]))
            {
                start = start < 0 ? index : start;
            }
            else if (start >= 0)
            {
                if (index - start >= 2)
                {
                    yield return text[start..index].ToLowerInvariant();
                }

                start = -1;
            }
        }
    }
}
