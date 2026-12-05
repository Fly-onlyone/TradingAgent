using System.Globalization;
using System.Text;
using TradingAgent.Agent.Knowledge;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>
/// Measures the two likeness thresholds of the app (the recall bar of
/// <c>BuiltInMemoryProvider.RecallMinimumSimilarity</c> and <c>KnowledgeSearch.MinimumSimilarity</c>)
/// against a real embedding server, and prints the tables. Skipped unless
/// <c>TRADINGAGENT_LIVE_EMBEDDINGS=1</c>; it asserts only that vectors came back.
/// </summary>
/// <remarks>
/// Items are embedded as the indexer does (title, a line break, body) and without a prefix. Queries are
/// embedded plain, as the app does, and once more with an instruction prefix, which only this test adds.
/// Only the likeness by meaning is measured: the words rule of the recall bar is not part of it.
/// </remarks>
public sealed class LiveRecallBarTests(ITestOutputHelper output)
{
    private const string Prefix = "Instruct: Given a user message, retrieve notes that are relevant to it\nQuery: ";

    private static readonly double[] _thresholds = [0.30, 0.35, 0.40, 0.45, 0.50, 0.55, 0.60, 0.65, 0.70, 0.75, 0.80];

    /// <summary>Messages that should recall nothing.</summary>
    private static readonly string[] _nothing =
    [
        "hello",
        "thanks, that helps a lot",
        "good morning, how are you doing today",
        "ok great, thank you",
        "that's all for now, bye",
        "where do I change the language in the settings",
        "how do I turn on dark mode",
        "can I change where the app saves its backup",
        "how do I add my OKX API key",
        "what does the Tasks page do",
        "give me a recipe for tomato soup",
        "how long should I roast a chicken",
        "who won the football match last night",
        "what is the best way to learn the guitar",
        "tell me a joke about cats",
        "what is the capital of Australia",
        "how do I fix a flat bicycle tire",
        "write a poem about autumn rain",
        "what is the weather like in Berlin",
        "translate good night into Spanish",
        "what is the current price of gold",
        "how are Nasdaq futures doing today",
        "explain how Bitcoin halving works",
        "what is the difference between a bull and a bear market",
        "which crypto exchanges are available in Japan",
    ];

    [Fact]
    public async Task Live_recall_bar_and_search_minimum_are_measured()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("TRADINGAGENT_LIVE_EMBEDDINGS") == "1",
            "Set TRADINGAGENT_LIVE_EMBEDDINGS=1 (and TRADINGAGENT_EMBEDDING_URL, TRADINGAGENT_EMBEDDING_MODEL) to use a real embedding server.");
        var defaults = EmbedderResolver.DefaultsFor(EmbedderResolver.Ollama);
        var url = Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_URL") is { Length: > 0 } given ? given : defaults.BaseUrl;
        var model = Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_MODEL") is { Length: > 0 } named ? named : defaults.Model;
        var cancellation = TestContext.Current.CancellationToken;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        var embedder = new OpenAiCompatibleEmbedder(http, "live:" + model, url, model, null);

        var items = RecallCorpus.Items;
        var itemVectors = await EmbedAllAsync(embedder, [.. items.Select(item => item.Title + "\n" + item.Text)], cancellation);
        var questions = RecallCorpus.Questions;
        var questionTexts = questions.Select(question => question.Text).ToList();
        var nothingTexts = _nothing.ToList();

        Assert.Equal(items.Count, itemVectors.Count);
        var dimension = itemVectors[0].Length;
        Assert.True(dimension > 0);
        output.WriteLine($"model {model}, {dimension} dimensions, {items.Count} items, {questions.Count} questions, {_nothing.Length} nothing-messages");

        foreach (var (label, prefix) in new[] { ("PLAIN QUERIES", string.Empty), ("QUERIES WITH INSTRUCTION PREFIX", Prefix) })
        {
            var questionVectors = await EmbedAllAsync(embedder, [.. questionTexts.Select(text => prefix + text)], cancellation);
            var nothingVectors = await EmbedAllAsync(embedder, [.. nothingTexts.Select(text => prefix + text)], cancellation);
            Assert.All(questionVectors.Concat(nothingVectors), vector => Assert.Equal(dimension, vector.Length));
            Report(label, items, itemVectors, questions, questionVectors, nothingVectors);
        }
    }

    private void Report(
        string label,
        IReadOnlyList<RecallItem> items,
        IReadOnlyList<float[]> itemVectors,
        IReadOnlyList<RecallQuestion> questions,
        IReadOnlyList<float[]> questionVectors,
        IReadOnlyList<float[]> nothingVectors)
    {
        output.WriteLine(string.Empty);
        output.WriteLine("=== " + label + " ===");
        var recallable = Enumerable.Range(0, items.Count).Where(index => items[index].Kind != RecallCorpus.News).ToList();

        var answers = new List<double>();
        var bestAnswerPerQuestion = new List<double?>();
        var bestWrongPerQuestion = new List<double>();
        var wrongAll = new List<List<double>>();
        output.WriteLine($"{"question",-70}{"best answer",12}{"worst answer",13}{"best wrong",11}  best wrong item");
        for (var q = 0; q < questions.Count; q++)
        {
            var answerLikeness = new List<double>();
            var wrong = new List<double>();
            var wrongKey = "-";
            var wrongBest = double.MinValue;
            foreach (var index in recallable)
            {
                var likeness = Dot(questionVectors[q], itemVectors[index]);
                if (questions[q].Answers.Contains(items[index].Key))
                {
                    answerLikeness.Add(likeness);
                }
                else
                {
                    wrong.Add(likeness);
                    if (likeness > wrongBest)
                    {
                        wrongBest = likeness;
                        wrongKey = items[index].Key;
                    }
                }
            }

            answers.AddRange(answerLikeness);
            bestAnswerPerQuestion.Add(answerLikeness.Count == 0 ? null : answerLikeness.Max());
            bestWrongPerQuestion.Add(wrongBest);
            wrongAll.Add(wrong);
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0,-70}{1,12}{2,13}{3,11:F3}  {4}",
                Truncate(questions[q].Text, 68),
                answerLikeness.Count == 0 ? "(news only)" : answerLikeness.Max().ToString("F3", CultureInfo.InvariantCulture),
                answerLikeness.Count == 0 ? "-" : answerLikeness.Min().ToString("F3", CultureInfo.InvariantCulture),
                wrongBest,
                wrongKey));
        }

        var nothingBest = new List<double>();
        output.WriteLine(string.Empty);
        output.WriteLine($"{"message that should recall nothing",-70}{"best item",10}  item");
        for (var n = 0; n < nothingVectors.Count; n++)
        {
            var best = recallable.Select(index => (Key: items[index].Key, Likeness: Dot(nothingVectors[n], itemVectors[index]))).MaxBy(pair => pair.Likeness);
            nothingBest.Add(best.Likeness);
            output.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-70}{1,10:F3}  {2}", Truncate(_nothing[n], 68), best.Likeness, best.Key));
        }

        var answerQuestions = bestAnswerPerQuestion.Count(value => value is not null);
        output.WriteLine(string.Empty);
        output.WriteLine($"Recall bar by meaning (items of the four recalled kinds, news left out; {answers.Count} true answers in {answerQuestions} questions with a non-news answer)");
        output.WriteLine($"{"threshold",-10}{"answers pass",14}{"questions answered",20}{"wrong items pass",18}{"questions with a wrong",24}{"nothing recalls",17}");
        foreach (var threshold in _thresholds)
        {
            var passedAnswers = answers.Count(value => value >= threshold);
            var answered = bestAnswerPerQuestion.Count(value => value >= threshold);
            var wrongPass = wrongAll.Sum(list => list.Count(value => value >= threshold));
            var wrongQuestions = bestWrongPerQuestion.Count(value => value >= threshold);
            var silent = nothingBest.Count(value => value >= threshold);
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0,-10:F2}{1,14}{2,20}{3,18}{4,24}{5,17}",
                threshold,
                $"{passedAnswers}/{answers.Count}",
                $"{answered}/{answerQuestions}",
                wrongPass,
                $"{wrongQuestions}/{questions.Count}",
                $"{silent}/{nothingBest.Count}"));
        }

        output.WriteLine(Distribution("true answers", answers));
        output.WriteLine(Distribution("best wrong item per question", bestWrongPerQuestion));
        output.WriteLine(Distribution("best item per nothing-message", nothingBest));

        // The search minimum: over all items, news included, because a search reads news too.
        output.WriteLine(string.Empty);
        output.WriteLine($"Search minimum (all {items.Count} items): share of items at or above a value, per question");
        output.WriteLine($"{"minimum",-10}{"mean share",12}{"median share",14}{"max share",11}{"answers lost",14}{"nothing: items kept (mean)",28}");
        foreach (var minimum in new[] { 0.20, 0.25, 0.30, 0.35, 0.40, 0.45, 0.50 })
        {
            var shares = Enumerable.Range(0, questions.Count)
                .Select(q => (double)Enumerable.Range(0, items.Count).Count(i => Dot(questionVectors[q], itemVectors[i]) >= minimum) / items.Count)
                .ToList();
            var lost = 0;
            var total = 0;
            for (var q = 0; q < questions.Count; q++)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (questions[q].Answers.Contains(items[i].Key))
                    {
                        total++;
                        if (Dot(questionVectors[q], itemVectors[i]) < minimum)
                        {
                            lost++;
                        }
                    }
                }
            }

            var nothingKept = nothingVectors.Average(vector => itemVectors.Count(item => Dot(vector, item) >= minimum));
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0,-10:F2}{1,12:P0}{2,14:P0}{3,11:P0}{4,14}{5,28:F1}",
                minimum,
                shares.Average(),
                Median(shares),
                shares.Max(),
                $"{lost}/{total}",
                nothingKept));
        }

        var all = new List<double>();
        for (var q = 0; q < questions.Count; q++)
        {
            all.AddRange(itemVectors.Select(item => Dot(questionVectors[q], item)));
        }

        output.WriteLine(Distribution("every question x every item", all));
    }

    private static async Task<IReadOnlyList<float[]>> EmbedAllAsync(OpenAiCompatibleEmbedder embedder, IReadOnlyList<string> texts, CancellationToken cancellation)
    {
        var result = new List<float[]>();
        for (var start = 0; start < texts.Count; start += 16)
        {
            result.AddRange(await embedder.EmbedAsync([.. texts.Skip(start).Take(16)], cancellation));
        }

        return result;
    }

    private static double Dot(float[] left, float[] right)
    {
        double sum = 0;
        for (var position = 0; position < left.Length; position++)
        {
            sum += left[position] * right[position];
        }

        return sum;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static string Distribution(string name, List<double> values) =>
        new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"distribution {name}: min {values.Min():F3} / median {Median(values):F3} / max {values.Max():F3} (n={values.Count})")
            .ToString();

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];
}
