using System.Text.Json.Serialization;
using TradingAgent.Core.Shell;

namespace TradingAgent.Core.Settings;

/// <summary>Every application setting and its default.</summary>
/// <remarks>
/// Settings are stored as key-value rows, so adding one here needs no database migration. Enumerated
/// values are stored as their lowercase names.
/// </remarks>
public static class SettingKeys
{
    private static SettingsJsonContext Json => SettingsJsonContext.Default;

    // Agent
    public static readonly SettingKey<string> AgentProvider = new("agent.provider", "anthropic", Json.String);
    public static readonly SettingKey<string> AgentAuthMode = new("agent.auth_mode", "subscription", Json.String);
    public static readonly SettingKey<string> AgentModel = new("agent.model", "sonnet", Json.String);

    /// <summary>
    /// True once the user confirmed the notice about signing in with a Claude subscription. Until
    /// then that sign-in mode runs nothing.
    /// </summary>
    public static readonly SettingKey<bool> AgentSubscriptionNoticeConfirmed = new("agent.subscription_notice_confirmed", false, Json.Boolean);
    // Carried over from the previous app and no longer read: current models reject a thinking budget and
    // cannot switch thinking off. Depth of thinking is set with the effort level below.
    public static readonly SettingKey<string> AgentThinkingMode = new("agent.thinking_mode", "adaptive", Json.String);
    public static readonly SettingKey<int> AgentThinkingBudget = new("agent.thinking_budget", 10_000, Json.Int32);

    // low, medium, high, xhigh or max.
    public static readonly SettingKey<string> AgentEffort = new("agent.effort", "high", Json.String);

    // Exchange. Sandbox is on until the user deliberately switches to live trading.
    public static readonly SettingKey<bool> OkxSandbox = new("okx.sandbox", true, Json.Boolean);

    // Risk limits, in percent. The largest position as a share of the account's equity, and the default
    // distance of a stop loss and a take profit from the entry price.
    public static readonly SettingKey<double> RiskMaxPositionSizePercent = new("risk.max_position_size_pct", 5.0, Json.Double);
    public static readonly SettingKey<double> RiskStopLossPercent = new("risk.stop_loss_pct", 2.0, Json.Double);
    public static readonly SettingKey<double> RiskTakeProfitPercent = new("risk.take_profit_pct", 6.0, Json.Double);

    // Safety. A latch: once set, scheduled trading stays paused until the user clears it.
    public static readonly SettingKey<bool> EmergencyStopActive = new("safety.emergency_stop_active", false, Json.Boolean);

    // Desktop shell
    public static readonly SettingKey<bool> AutostartEnabled = new("desktop.autostart_enabled", false, Json.Boolean);
    public static readonly SettingKey<bool> WindowStartOpen = new("window.start_open", true, Json.Boolean);
    public static readonly SettingKey<WindowPlacement?> MainWindowPlacement = new("window.placement", null, Json.WindowPlacement!);

    // Look. The theme is the id of a preset: solar, glacier, jade or eclipse.
    public static readonly SettingKey<string> UiTheme = new("ui.theme", "solar", Json.String);

    /// <summary>The drifting colours and the particle network behind the window, and the blur of the glass over them.</summary>
    public static readonly SettingKey<bool> UiEffectsEnabled = new("ui.effects_enabled", true, Json.Boolean);

    /// <summary>True switches every animation off, whatever Windows is set to.</summary>
    public static readonly SettingKey<bool> UiReducedMotion = new("ui.reduced_motion", false, Json.Boolean);

    /// <summary>False folds the sidebar to its icons; it opens while the pointer is over it.</summary>
    public static readonly SettingKey<bool> UiSidebarPinned = new("ui.sidebar_pinned", true, Json.Boolean);

    // Crash and performance reporting
    public static readonly SettingKey<bool> TelemetryEnabled = new("telemetry.enabled", true, Json.Boolean);

    /// <summary>Random id that stands for this installation in crash reports. Says nothing about the person.</summary>
    public static readonly SettingKey<string> TelemetryInstallId = new("telemetry.install_id", string.Empty, Json.String);
    public static readonly SettingKey<bool> TelemetryNoticeDismissed = new("telemetry.notice_dismissed", false, Json.Boolean);

    // Notifications
    public static readonly SettingKey<bool> NativeNotificationsEnabled = new("notifications.native_enabled", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyTradeConfirmations = new("notifications.trade_confirmations", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyTradeExecutions = new("notifications.trade_executions", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyRiskAlerts = new("notifications.risk_alerts", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyTaskCompletions = new("notifications.task_completions", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyPriceAlerts = new("notifications.price_alerts", true, Json.Boolean);
    public static readonly SettingKey<bool> NotifyAnalysisReady = new("notifications.analysis_ready", true, Json.Boolean);

    // Email copies of notifications, through the user's own SMTP server. The password is a secret.
    public static readonly SettingKey<bool> EmailEnabled = new("email.enabled", false, Json.Boolean);
    public static readonly SettingKey<string> EmailSmtpHost = new("email.smtp_host", string.Empty, Json.String);
    public static readonly SettingKey<int> EmailSmtpPort = new("email.smtp_port", 587, Json.Int32);
    public static readonly SettingKey<string> EmailUsername = new("email.username", string.Empty, Json.String);
    public static readonly SettingKey<string> EmailFrom = new("email.from", string.Empty, Json.String);
    public static readonly SettingKey<string> EmailTo = new("email.to", string.Empty, Json.String);
    public static readonly SettingKey<bool> EmailUseTls = new("email.use_tls", true, Json.Boolean);

    // Chat sessions. Zero keeps sessions forever.
    public static readonly SettingKey<int> SessionRetentionDays = new("sessions.retention_days", 0, Json.Int32);
    public static readonly SettingKey<long?> SessionCleanupLastRunAt = new("sessions.cleanup_last_run_at", null, Json.NullableInt64);

    /// <summary>
    /// True lets the app read a chat that went quiet and save what it holds about the user as memories.
    /// False: a memory exists only when the agent or the user writes one.
    /// </summary>
    public static readonly SettingKey<bool> MemoryAutoSave = new("memory.auto_save", true, Json.Boolean);

    /// <summary>
    /// True lets the app ask the model once a night which memories say the same thing, and merge them.
    /// Off until the user switches it on: it costs a model call, and it rewrites what was remembered.
    /// </summary>
    public static readonly SettingKey<bool> MemoryConsolidationEnabled = new("memory.consolidation_enabled", false, Json.Boolean);

    /// <summary>When the last consolidation got an answer from the model, in Unix milliseconds. One try a night.</summary>
    public static readonly SettingKey<long?> MemoryConsolidationLastRunAt = new("memory.consolidation_last_run_at", null, Json.NullableInt64);

    /// <summary>
    /// The memory service that stands beside the app's own memory: <c>none</c>, or <c>mem0</c> (the memory
    /// kit, a program on this computer). Off until the user picks one.
    /// </summary>
    public static readonly SettingKey<string> MemoryProvider = new("memory.provider", "none", Json.String);

    /// <summary>
    /// The address of the chat model the memory service extracts facts with, an OpenAI-compatible server
    /// on this computer. Empty: no facts are extracted from chats.
    /// </summary>
    public static readonly SettingKey<string> MemoryProviderChatUrl = new("memory.provider_chat_url", string.Empty, Json.String);

    /// <summary>The model of that server. Both this and the address are needed for extraction.</summary>
    public static readonly SettingKey<string> MemoryProviderChatModel = new("memory.provider_chat_model", string.Empty, Json.String);

    /// <summary>
    /// True copies the app's own items (memories, strategies, trade lessons, patterns, the newest news)
    /// into the memory service, so that it finds them too. False leaves the service with the facts it
    /// extracted from chats and removes what was copied. On by default.
    /// </summary>
    public static readonly SettingKey<bool> MemoryProviderMirror = new("memory.provider_mirror", true, Json.Boolean);

    /// <summary>
    /// True from the moment the user deleted all memories on the Admin page until the memory service
    /// removed the facts it extracted from chats. Kept in the database, so that a service that is off or
    /// down at that moment removes them when it is next ready, also after a restart.
    /// </summary>
    public static readonly SettingKey<bool> MemoryProviderForgetFacts = new("memory.provider_forget_facts", false, Json.Boolean);

    // Strategy auto-discovery
    public static readonly SettingKey<bool> AutoDiscoverEnabled = new("auto_discover.enabled", false, Json.Boolean);
    public static readonly SettingKey<int> AutoDiscoverIntervalHours = new("auto_discover.interval_hours", 6, Json.Int32);
    public static readonly SettingKey<int> AutoDiscoverMaxCandidates = new("auto_discover.max_candidates", 20, Json.Int32);
    public static readonly SettingKey<long?> AutoDiscoverLastRunAt = new("auto_discover.last_run_at", null, Json.NullableInt64);

    // Pattern mining
    public static readonly SettingKey<bool> PatternMiningEnabled = new("pattern_mining.enabled", false, Json.Boolean);
    public static readonly SettingKey<int> PatternMiningIntervalHours = new("pattern_mining.interval_hours", 12, Json.Int32);
    public static readonly SettingKey<string[]> PatternMiningSymbols = new("pattern_mining.symbols", [], Json.StringArray);
    public static readonly SettingKey<long?> PatternMiningLastRunAt = new("pattern_mining.last_run_at", null, Json.NullableInt64);

    // News
    public static readonly SettingKey<long?> NewsCrawlLastRunAt = new("news.crawl_last_run_at", null, Json.NullableInt64);

    // Embedding provider for search by meaning: none, ollama, lmstudio, openai or custom. The address and
    // the model are the provider's defaults while these are empty.
    public static readonly SettingKey<string> EmbeddingProvider = new("embedding.provider", "none", Json.String);
    public static readonly SettingKey<string> EmbeddingBaseUrl = new("embedding.base_url", string.Empty, Json.String);
    public static readonly SettingKey<string> EmbeddingModel = new("embedding.model", string.Empty, Json.String);

    // Background embedding can wait while a listed game is running.
    public static readonly SettingKey<bool> EmbeddingDeferWhenGaming = new("embedding.defer_when_gaming", false, Json.Boolean);
    public static readonly SettingKey<string[]> EmbeddingGamingProcesses = new("embedding.gaming_processes", [], Json.StringArray);
    public static readonly SettingKey<int> EmbeddingGamingCheckMinutes = new("embedding.gaming_check_minutes", 3, Json.Int32);
}

[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(WindowPlacement))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
