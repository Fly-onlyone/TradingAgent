namespace TradingAgent.Agent.Tests;

/// <summary>
/// One thing the recall check stores. <c>Title</c> and <c>Text</c> mean what the kind's table means:
/// a memory's category and content, a strategy's name and description, a lesson's "SYMBOL|outcome"
/// and summary, a pattern's name and description, a news article's title and summary.
/// </summary>
internal sealed record RecallItem(string Key, string Kind, string Title, string Text);

/// <summary>A question a trader could put to the search, and the items that answer it.</summary>
/// <param name="Text">What is asked.</param>
/// <param name="SharesWords">True when the question uses key words of its answer; false for a paraphrase.</param>
/// <param name="Answers">The keys of the items that answer it. Any one of them is a hit.</param>
internal sealed record RecallQuestion(string Text, bool SharesWords, params string[] Answers);

/// <summary>
/// The material of the recall check: 41 items of the five kinds and 22 questions, written the way one
/// trader's notes read. Several items are near-duplicates of each other, or share words with a
/// question they do not answer, so that a search which only counts words is tempted.
/// </summary>
internal static class RecallCorpus
{
    public const string Memory = "agent_memory";
    public const string Strategy = "strategy_knowledge";
    public const string Lesson = "trade_lesson";
    public const string Pattern = "trading_pattern";
    public const string News = "news_article";

    public static IReadOnlyList<RecallItem> Items { get; } =
    [
        // Memories.
        new("m-leverage", Memory, "preference", "The user never uses more than 3x leverage on any position, even when a setup looks perfect."),
        new("m-leverage-faq", Memory, "general", "The user asked what leverage means on OKX perpetual swaps and how the liquidation price is calculated."),
        new("m-risk", Memory, "trading_context", "Maximum risk per trade is 1% of the account equity; the stop loss size decides the position size."),
        new("m-daily-loss", Memory, "decision_rationale", "If the account loses 3% in one day the agent stops opening new positions until the next UTC midnight."),
        new("m-watchlist", Memory, "watchlist", "Watching BTC, ETH and SOL only. Avoid small caps and newly listed tokens on OKX."),
        new("m-weekend", Memory, "preference", "The user trades spot only on weekends because liquidity is thin and spreads widen."),
        new("m-funding", Memory, "market_observation", "BTC perpetual funding stayed above 0.05% per eight hours for three days; longs are crowded and pay heavily."),
        new("m-sol-beta", Memory, "market_observation", "SOL moves about 1.5 times as much as BTC on both up and down days, so size SOL positions smaller."),
        new("m-stop", Memory, "lesson", "Never move a stop loss further away after entry; the user wants stops only tightened or left alone."),
        new("m-timeframe", Memory, "preference", "Prefers the 4H and daily timeframe for entries; the 5m chart is noise."),
        new("m-macro", Memory, "preference", "Do not trade within 30 minutes of a major macro release such as CPI or an FOMC decision."),
        new("m-morning", Memory, "general", "The user reads a short summary every morning at 09:00 and wants open positions flagged first."),
        new("m-reward", Memory, "trading_context", "Only take trades with a reward to risk ratio of at least 2 to 1."),

        // Strategies.
        new("s-range", Strategy, "Range breakout", "Buy when price closes above the 20 day range high on volume above average; stop under the range midpoint."),
        new("s-rsi", Strategy, "RSI mean reversion", "Buy BTC when the 1H RSI falls below 30 and price is above the 200 EMA; sell when RSI returns to 55."),
        new("s-funding", Strategy, "Funding rate fade", "When the funding rate is extremely positive, open a small short against the crowd and take profit as the rate normalizes."),
        new("s-trend", Strategy, "EMA trend follow", "Hold long while the 50 EMA stays above the 200 EMA on the 4H chart; exit on a close below the 50 EMA."),
        new("s-dca", Strategy, "Weekly dollar cost averaging", "Buy a fixed amount of ETH every Monday regardless of price to build a long term position."),
        new("s-grid", Strategy, "Grid trading in a sideways market", "Place buy and sell orders at fixed price steps inside a range and collect the small swings."),
        new("s-false-breakout", Strategy, "False breakout reversal", "Sell when price breaks above resistance but closes back inside the range within two candles."),

        // Trade lessons.
        new("l-fomo", Lesson, "BTC-USDT|loss", "Chased a green candle after a 6% pump and bought the top; the price retraced and the stop loss was hit. Wait for a pullback instead of entering on momentum."),
        new("l-tight-stop", Lesson, "ETH-USDT|loss", "A stop loss only 0.4% away was hit by normal noise before ETH moved in the planned direction; use at least one ATR."),
        new("l-oversize", Lesson, "SOL-USDT|loss", "The position was twice the usual size because the setup felt certain; a normal stop out cost 4% of the account."),
        new("l-scale-out", Lesson, "BTC-USDT|profit", "Took profit at the first resistance and scaled out half, which locked in a gain before the reversal."),
        new("l-weekend", Lesson, "ETH-USDT|loss", "Entered a long on Sunday night in thin liquidity; the spread was wide and slippage ate a quarter of the expected profit."),
        new("l-funding", Lesson, "BTC-USDT|profit", "Shorted BTC after funding reached an extreme and longs were liquidated; the trade closed with a profit when the rate cooled."),
        new("l-moved-stop", Lesson, "SOL-USDT|loss", "Moved the stop loss lower after entry hoping for a rebound; the loss doubled before the position was closed."),

        // Trading patterns.
        new("p-rsi-low", Pattern, "BTC-USDT 1H: RSI below 30", "After the 1H RSI drops below 30, BTC bounced within 12 hours in 70% of cases."),
        new("p-rsi-high", Pattern, "ETH-USDT 1H: RSI above 70", "ETH tends to pull back after the RSI rises above 70 on the hourly chart."),
        new("p-volume", Pattern, "BTC-USDT 4H: volume spike breakout", "A candle with three times average volume closing above resistance usually continues higher for a day."),
        new("p-asia", Pattern, "SOL-USDT 1H: Asian session drift", "SOL drifts lower during the Asian session hours and recovers when Europe opens."),
        new("p-weekend", Pattern, "BTC-USDT 1D: weekend range", "BTC stays inside a narrow range from Saturday to Sunday; breakouts on weekends often fail."),
        new("p-funding", Pattern, "BTC-USDT 8H: funding extreme", "When funding is above 0.05% per interval BTC fell within 24 hours in 60% of the samples."),

        // News.
        new("n-etf", News, "Spot Ether ETF sees record inflows", "Funds holding ether took in a record amount in a day as institutions add exposure."),
        new("n-okx", News, "OKX adds new perpetual contracts and lowers fees", "The exchange listed more perpetual swaps and cut maker fees for high volume traders."),
        new("n-cpi", News, "US inflation comes in hotter than expected, bitcoin drops", "BTC fell 3% after consumer price data surprised to the upside, raising doubts about rate cuts."),
        new("n-solana", News, "Solana network suffers a brief outage", "Validators halted block production for about an hour before the chain restarted."),
        new("n-liquidations", News, "Over 800 million dollars of leveraged positions liquidated", "A sharp drop wiped out long positions across exchanges, mostly on BTC and ETH perpetual swaps."),
        new("n-funding", News, "Funding rates climb as traders pile into longs", "Perpetual funding turned strongly positive on several exchanges as retail traders rushed to buy."),
        new("n-hack", News, "Exchange hack drains hot wallet", "Attackers stole tokens from the hot wallet of a mid-sized exchange; withdrawals are paused."),
        new("n-tether", News, "Tether mints one billion new stablecoins", "Fresh USDT supply is often read as dry powder ready to enter the market."),
    ];

    public static IReadOnlyList<RecallQuestion> Questions { get; } =
    [
        // They use words of their answer.
        new("maximum leverage allowed", true, "m-leverage"),
        new("RSI below 30 bounce", true, "p-rsi-low", "s-rsi"),
        new("range breakout stop under range midpoint", true, "s-range"),
        new("stop loss moved further away after entry", true, "m-stop", "l-moved-stop"),
        new("BTC funding rate above 0.05%", true, "m-funding", "p-funding"),
        new("Solana outage validators", true, "n-solana"),
        new("OKX perpetual fees cut", true, "n-okx"),
        new("weekend thin liquidity spread", true, "m-weekend", "l-weekend", "p-weekend"),
        new("dollar cost averaging ETH", true, "s-dca"),
        new("daily loss limit stop opening new positions", true, "m-daily-loss"),
        new("exchange hack stolen tokens", true, "n-hack"),

        // Paraphrases: few or no words in common with the answer.
        new("how much of my capital can I put at stake on a single position", false, "m-risk"),
        new("which coins am I allowed to look at", false, "m-watchlist"),
        new("how aggressive should the borrowed money multiplier be", false, "m-leverage"),
        new("entered right after a huge rally and lost money", false, "l-fomo"),
        new("stay out of the market when big economic data comes out", false, "m-macro", "n-cpi"),
        new("buy the same amount on a schedule no matter the price", false, "s-dca"),
        new("the crowd is all on one side and pays a lot to hold, bet against them", false, "s-funding"),
        new("massive forced closing of margin bets across the market", false, "n-liquidations"),
        new("new dollar tokens printed, cash waiting on the sidelines", false, "n-tether"),
        new("sell when price spikes above the ceiling but falls back inside", false, "s-false-breakout"),
        new("ETH slipped back down once the hourly strength index went too high", false, "p-rsi-high"),
    ];
}
