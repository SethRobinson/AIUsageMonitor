using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIUsageMonitor.Models;

namespace AIUsageMonitor.Collectors;

public sealed partial class ClaudeStatusFileUsageCollector : IForceRefreshUsageCollector
{
    private const string ExportName = "ai-usage-monitor-usage.json";
    private const string LegacyExportName = "apimonitor-usage.json";
    private const string ProfileCacheName = "ai-usage-monitor-profile.json";
    private const string OAuthUsageCacheName = "ai-usage-monitor-oauth-usage-cache.json";
    private const string ExporterScriptName = "ai-usage-monitor-statusline.ps1";
    private static readonly TimeSpan LocalExportMaxAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OAuthUsageCacheMaxAge = TimeSpan.FromHours(12);
    private static readonly TimeSpan PassedResetStaleGrace = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CommandSuccessCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CommandFailureBackoff = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CommandUnavailableBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan OAuthRateLimitBackoff = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnknownExhaustionBackoff = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions ProfileCacheJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private DateTimeOffset _nextCommandRefreshAt = DateTimeOffset.MinValue;
    private string _commandRefreshPauseMessage = string.Empty;
    private DateTimeOffset _nextOAuthUsageAt = DateTimeOffset.MinValue;
    private string _oauthUsagePauseMessage = string.Empty;
    private string _livePlanName = string.Empty;

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };
    private readonly string? _homeDirectory;
    private readonly HttpClient _httpClient;
    private readonly string? _claudeConfigDirectory;
    private readonly bool _allowCliRefresh;
    private readonly Services.AnthropicOAuthTokenRefresher? _tokenRefresher;

    public ClaudeStatusFileUsageCollector(
        string? homeDirectory = null,
        HttpClient? httpClient = null,
        string? claudeConfigDirectory = null,
        bool allowCliRefresh = true,
        Services.AnthropicOAuthTokenRefresher? tokenRefresher = null)
    {
        _homeDirectory = homeDirectory;
        _httpClient = httpClient ?? SharedHttpClient;
        _claudeConfigDirectory = claudeConfigDirectory;
        _allowCliRefresh = allowCliRefresh;
        _tokenRefresher = tokenRefresher;
    }

    // Managed accounts have no CLI keeping their tokens alive, so resolve the access token
    // through the refresher when one is configured. Returns null when the account's refresh
    // token was rejected (login expired).
    private async Task<ClaudeAccount?> ResolveAccountAsync(
        string credentialsPath,
        ClaudeAccount? account,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        account ??= TryReadClaudeAccount(credentialsPath);
        if (_tokenRefresher is null)
        {
            return account;
        }

        var accessToken = await _tokenRefresher
            .GetFreshAccessTokenAsync(credentialsPath, forceRefresh, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        return new ClaudeAccount(accessToken, account?.PlanName ?? string.Empty);
    }

    public string ProviderName => KnownProviders.Anthropic;

    public async Task<ProviderUsage> CollectAsync(CancellationToken cancellationToken)
    {
        return await CollectAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProviderUsage> CollectAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var home = _homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // A managed account dir is used as-is (CLAUDE_CONFIG_DIR semantics: the dir IS the
        // config dir, no ".claude" suffix), so per-account caches land in that dir too.
        var claudeDirectory = !string.IsNullOrWhiteSpace(_claudeConfigDirectory)
            ? _claudeConfigDirectory
            : Path.Combine(home, ".claude");
        var credentialsPath = Path.Combine(claudeDirectory, ".credentials.json");
        var profileCachePath = Path.Combine(claudeDirectory, ProfileCacheName);
        var oauthUsageCachePath = Path.Combine(claudeDirectory, OAuthUsageCacheName);
        var account = TryReadClaudeAccount(credentialsPath);
        if (string.IsNullOrWhiteSpace(account?.AccessToken) && _tokenRefresher is not null)
        {
            account = await ResolveAccountAsync(credentialsPath, account, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
        }

        // Logout may clear the tokens without removing usage/profile files. Those files
        // can belong to the previous account and cannot stand in for an authenticated login.
        if (string.IsNullOrWhiteSpace(account?.AccessToken))
        {
            return ProviderUsageFactory.Unavailable(
                ProviderName,
                "Claude OAuth credentials are missing or empty. Log this account in again to check its usage.",
                credentialsPath);
        }

        // The active login belongs to Claude Code. Let it renew before consulting a
        // possibly hours-old cache or sending a known expired token to the usage API.
        var statusNotes = new List<string>();
        var cliSlot = _allowCliRefresh && _tokenRefresher is null && string.IsNullOrWhiteSpace(_claudeConfigDirectory);
        var recovering = cliSlot && account.IsExpired(Clock.GetUtcNow());
        var expired = false;
        if (recovering)
        {
            var recovery = await RunSlotCommandAsync(home, credentialsPath, account, recovery: true, cancellationToken);
            if (recovery.Account is null)
            {
                return LoginChanged(credentialsPath);
            }

            account = recovery.Account;
            expired = account.IsExpired(Clock.GetUtcNow());
            AddStatusNote(statusNotes, recovery.Note);
            if (!expired)
            {
                // A pause for the old token must not prevent the first check with its replacement.
                _nextOAuthUsageAt = DateTimeOffset.MinValue;
                _oauthUsagePauseMessage = string.Empty;
            }
        }

        var cachedPlanName = TryReadCachedPlanName(profileCachePath);
        var planName = ResolvePlanName(account, cachedPlanName);
        var cachedOAuthUsage = TryReadCachedOAuthUsage(oauthUsageCachePath, planName);
        var candidatePaths = new[]
        {
            Path.Combine(claudeDirectory, ExportName),
            Path.Combine(claudeDirectory, LegacyExportName),
            Path.Combine(claudeDirectory, "usage-status.json"),
            Path.Combine(claudeDirectory, "usage-status.md")
        };

        if (forceRefresh && !expired &&
            RememberLivePlanName(
                await TryCollectOAuthProfilePlanNameAsync(claudeDirectory, account, cancellationToken),
                profileCachePath,
                ref cachedPlanName))
        {
            planName = ResolvePlanName(account, cachedPlanName);
        }

        var localUsage = TryReadLocalUsage(
            candidatePaths,
            planName,
            PreferResolvedPlanName(cachedPlanName),
            cancellationToken);

        var shouldCollectSupplementalUsage = localUsage.FreshUsage is not null &&
            !forceRefresh &&
            ShouldCollectSupplementalOAuth(localUsage.FreshUsage, cachedOAuthUsage);

        if (localUsage.FreshUsage is not null && !forceRefresh && !recovering && !shouldCollectSupplementalUsage)
        {
            return MergeCachedSupplementalUsage(localUsage.FreshUsage, cachedOAuthUsage);
        }

        var now = Clock.GetLocalNow();
        var oauthPaused = !forceRefresh && _nextOAuthUsageAt > now;
        var oauthUsage = OAuthUsageReadResult.None;

        if (oauthPaused)
        {
            AddStatusNote(statusNotes, $"{_oauthUsagePauseMessage} Next live usage retry after {_nextOAuthUsageAt.ToLocalTime():h:mm tt}.");
        }
        else if (!expired)
        {
            oauthUsage = await TryCollectOAuthUsageAsync(claudeDirectory, account, planName, cancellationToken);
            if (recovering && TryReadClaudeAccount(credentialsPath)?.AccessToken != account.AccessToken)
            {
                return LoginChanged(credentialsPath);
            }

            if (RememberLivePlanName(oauthUsage.LivePlanName, profileCachePath, ref cachedPlanName))
            {
                planName = ResolvePlanName(account, cachedPlanName);
                localUsage = TryReadLocalUsage(
                    candidatePaths,
                    planName,
                    PreferResolvedPlanName(cachedPlanName),
                    cancellationToken);
                cachedOAuthUsage = TryReadCachedOAuthUsage(oauthUsageCachePath, planName);
            }

            if (oauthUsage.Usage is not null && !oauthUsage.Usage.IsUnavailable)
            {
                TryWriteCachedOAuthUsage(oauthUsageCachePath, oauthUsage.Usage);
                if (recovering || !forceRefresh ||
                    !string.IsNullOrWhiteSpace(oauthUsage.LivePlanName) ||
                    !string.IsNullOrWhiteSpace(_livePlanName))
                {
                    return oauthUsage.Usage;
                }
            }

            if (oauthUsage.IsRateLimited)
            {
                var retryAt = now.Add(OAuthRateLimitBackoff);
                var rateLimitMessage = oauthUsage.Usage?.StatusMessage ?? "Claude live usage endpoint is temporarily rate-limited.";
                PauseOAuthUsage(retryAt, rateLimitMessage);
                AddStatusNote(statusNotes, $"{rateLimitMessage} Next live usage retry after {retryAt.ToLocalTime():h:mm tt}.");
            }
        }

        if (forceRefresh &&
            !string.IsNullOrWhiteSpace(oauthUsage.LivePlanName) &&
            localUsage.FreshUsage is not null)
        {
            return WithStatusNote(localUsage.FreshUsage, "Plan checked from Claude OAuth usage endpoint.");
        }

        if (!forceRefresh &&
            localUsage.FreshUsage is null &&
            cachedOAuthUsage is not null)
        {
            return CreateCachedOAuthFallback(cachedOAuthUsage, string.Join(" ", statusNotes));
        }

        if (cliSlot && !recovering &&
            localUsage.FreshUsage is null &&
            (forceRefresh || _nextCommandRefreshAt <= now) &&
            (!oauthPaused || forceRefresh) &&
            (!oauthUsage.IsRateLimited || forceRefresh))
        {
            var command = await RunSlotCommandAsync(home, credentialsPath, account, recovery: false, cancellationToken);
            if (command.Account is null)
            {
                return LoginChanged(credentialsPath);
            }

            AddStatusNote(statusNotes, command.Note);
            account = command.Account;
            planName = ResolvePlanName(account, cachedPlanName);
            var refreshedLocalUsage = TryReadLocalUsage(
                candidatePaths,
                planName,
                PreferResolvedPlanName(cachedPlanName),
                cancellationToken);
            now = Clock.GetLocalNow();

            if (command.Result is { Succeeded: true })
            {
                _nextCommandRefreshAt = now.Add(CommandSuccessCooldown);
                _commandRefreshPauseMessage = string.Empty;

                if (refreshedLocalUsage.FreshUsage is not null)
                {
                    return WithStatusNote(refreshedLocalUsage.FreshUsage, "Refreshed by Claude command.");
                }

                AddStatusNote(statusNotes, "Claude refresh command ran, but no fresh status export was written.");
                localUsage = refreshedLocalUsage;
            }
            else if (command.Result is { } refreshResult)
            {
                var retryAt = refreshResult.IsQuotaExhausted
                    ? GetExhaustionRetryAt(localUsage.StaleUsage, now) ?? now.Add(UnknownExhaustionBackoff)
                    : now.Add(refreshResult.CommandFound ? CommandFailureBackoff : CommandUnavailableBackoff);

                PauseCommandRefresh(retryAt, refreshResult.Message);
                AddStatusNote(statusNotes, $"{refreshResult.Message} Next command retry after {retryAt.ToLocalTime():h:mm tt}.");
            }
        }
        else if (!recovering && !string.IsNullOrWhiteSpace(_commandRefreshPauseMessage))
        {
            AddStatusNote(statusNotes, $"{_commandRefreshPauseMessage} Next command retry after {_nextCommandRefreshAt.ToLocalTime():h:mm tt}.");
        }

        if (localUsage.FreshUsage is not null)
        {
            var usage = MergeCachedSupplementalUsage(localUsage.FreshUsage, cachedOAuthUsage);
            return WithStatusNote(usage, string.Join(" ", statusNotes));
        }

        if (oauthUsage.Usage is not null && !oauthUsage.Usage.IsUnavailable)
        {
            return WithStatusNote(oauthUsage.Usage, string.Join(" ", statusNotes));
        }

        if (cachedOAuthUsage is not null)
        {
            return CreateCachedOAuthFallback(cachedOAuthUsage, string.Join(" ", statusNotes));
        }

        if (expired)
        {
            return ProviderUsageFactory.Unavailable(ProviderName, string.Join(" ", statusNotes), credentialsPath, planName);
        }

        if (localUsage.FreshUnavailableUsage is not null)
        {
            return WithStatusNote(localUsage.FreshUnavailableUsage, string.Join(" ", statusNotes));
        }

        if (localUsage.StaleExport is not null)
        {
            var staleMessage = $"{FormatStaleExportMessage(localUsage.StaleExport)} Start Claude Code and send one prompt, or wait for OAuth usage collection to recover.";
            var refreshNote = string.Join(" ", statusNotes);
            if (!string.IsNullOrWhiteSpace(refreshNote))
            {
                staleMessage += " " + refreshNote;
            }

            return ProviderUsageFactory.Unavailable(
                ProviderName,
                staleMessage,
                localUsage.StaleExport.Path,
                planName);
        }

        if (oauthUsage.Usage is not null)
        {
            return WithStatusNote(oauthUsage.Usage, string.Join(" ", statusNotes));
        }

        var exporterPath = Path.Combine(claudeDirectory, ExporterScriptName);
        var message = File.Exists(exporterPath)
            ? "Claude status exporter is installed, but no usage export exists yet. Start Claude Code interactively and send one prompt so the status line receives rate_limits."
            : $"No Claude quota status file found. Configure Claude Code status-line/proxy output to write ~/.claude/{ExportName}.";

        var finalRefreshNote = string.Join(" ", statusNotes);
        if (!string.IsNullOrWhiteSpace(finalRefreshNote))
        {
            message += " " + finalRefreshNote;
        }

        return ProviderUsageFactory.Unavailable(
            ProviderName,
            message,
            claudeDirectory,
            planName);
    }

    private string ResolvePlanName(ClaudeAccount? account, string cachedPlanName)
    {
        if (!string.IsNullOrWhiteSpace(_livePlanName))
        {
            return _livePlanName;
        }

        return string.IsNullOrWhiteSpace(cachedPlanName)
            ? account?.PlanName ?? string.Empty
            : cachedPlanName;
    }

    private bool PreferResolvedPlanName(string cachedPlanName)
    {
        return !string.IsNullOrWhiteSpace(_livePlanName) ||
            !string.IsNullOrWhiteSpace(cachedPlanName);
    }

    private bool RememberLivePlanName(string livePlanName, string profileCachePath, ref string cachedPlanName)
    {
        if (string.IsNullOrWhiteSpace(livePlanName) ||
            string.Equals(_livePlanName, livePlanName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _livePlanName = livePlanName;
        cachedPlanName = livePlanName;
        TryWriteCachedPlanName(profileCachePath, livePlanName);
        return true;
    }

    private static string TryReadCachedPlanName(string profileCachePath)
    {
        try
        {
            if (!File.Exists(profileCachePath))
            {
                return string.Empty;
            }

            var cache = JsonSerializer.Deserialize<ClaudeProfileCache>(
                File.ReadAllText(profileCachePath),
                ProfileCacheJsonOptions);

            return cache?.PlanName?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static void TryWriteCachedPlanName(string profileCachePath, string planName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(planName))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(profileCachePath) ?? ".");
            var cache = new ClaudeProfileCache
            {
                PlanName = planName,
                CachedAt = DateTimeOffset.Now
            };
            File.WriteAllText(profileCachePath, JsonSerializer.Serialize(cache, ProfileCacheJsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static ProviderUsage? TryReadCachedOAuthUsage(string usageCachePath, string fallbackPlanName)
    {
        try
        {
            if (!File.Exists(usageCachePath))
            {
                return null;
            }

            var cache = JsonSerializer.Deserialize<ClaudeOAuthUsageCache>(
                File.ReadAllText(usageCachePath),
                ProfileCacheJsonOptions);

            if (cache?.Usage is null ||
                DateTimeOffset.Now - cache.CachedAt.ToLocalTime() > OAuthUsageCacheMaxAge)
            {
                return null;
            }

            var freshWindows = GetFreshCachedWindows(cache.Usage, DateTimeOffset.Now);
            if (freshWindows.Count == 0)
            {
                return null;
            }

            var planName = string.IsNullOrWhiteSpace(cache.Usage.PlanName) &&
                !string.IsNullOrWhiteSpace(fallbackPlanName)
                    ? fallbackPlanName
                    : cache.Usage.PlanName;

            return CloneProviderWithWindows(cache.Usage, freshWindows, planName);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWriteCachedOAuthUsage(string usageCachePath, ProviderUsage usage)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(usageCachePath) ?? ".");
            var cache = new ClaudeOAuthUsageCache
            {
                CachedAt = DateTimeOffset.Now,
                Usage = usage
            };
            File.WriteAllText(usageCachePath, JsonSerializer.Serialize(cache, ProfileCacheJsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static List<UsageWindow> GetFreshCachedWindows(ProviderUsage usage, DateTimeOffset now)
    {
        return usage.Windows
            .Where(window => IsCachedWindowFresh(window, now))
            .ToList();
    }

    private static bool ShouldCollectSupplementalOAuth(
        ProviderUsage localUsage,
        ProviderUsage? cachedOAuthUsage)
    {
        if (localUsage.IsUnavailable ||
            localUsage.Windows.Count == 0)
        {
            return false;
        }

        // Pro and Max accounts can both hold prepaid usage credits. Status-line exports
        // commonly omit that balance, even when they include model-specific rate limits.
        return !localUsage.Windows.Any(window => window.IsBalance) ||
            GetFreshSupplementalWindows(cachedOAuthUsage, DateTimeOffset.Now)
                .Any(window => !ContainsWindow(localUsage, window));
    }

    private static ProviderUsage MergeCachedSupplementalUsage(ProviderUsage usage, ProviderUsage? cachedOAuthUsage)
    {
        var supplementalWindows = GetFreshSupplementalWindows(cachedOAuthUsage, DateTimeOffset.Now)
            .Where(window => !ContainsWindow(usage, window))
            .ToList();
        if (supplementalWindows.Count == 0)
        {
            return usage;
        }

        var windows = usage.Windows
            .Concat(supplementalWindows)
            .ToList();
        var statusMessage = usage.StatusMessage.Contains("Supplemental usage", StringComparison.OrdinalIgnoreCase)
            ? usage.StatusMessage
            : usage.StatusMessage + " Supplemental usage and balances are from the last successful Claude OAuth usage check.";

        return new ProviderUsage
        {
            Name = usage.Name,
            SourceProviderName = usage.SourceProviderName,
            PlanName = string.IsNullOrWhiteSpace(usage.PlanName) ? cachedOAuthUsage?.PlanName ?? string.Empty : usage.PlanName,
            Source = usage.Source,
            StatusMessage = statusMessage,
            IsUnavailable = usage.IsUnavailable,
            LastCheckedAt = usage.LastCheckedAt,
            Windows = windows
        };
    }

    private static List<UsageWindow> GetFreshSupplementalWindows(ProviderUsage? usage, DateTimeOffset now)
    {
        return usage?.Windows
            .Where(window => IsSupplementalWindow(window) && IsCachedWindowFresh(window, now))
            .ToList() ?? [];
    }

    private static bool IsSupplementalWindow(UsageWindow window)
    {
        return window.IsBalance || !string.IsNullOrWhiteSpace(window.DisplayGroupName);
    }

    private static bool ContainsWindow(ProviderUsage usage, UsageWindow candidate) =>
        usage.Windows.Any(window =>
            string.Equals(window.Title, candidate.Title, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(window.DisplayGroupName, candidate.DisplayGroupName, StringComparison.OrdinalIgnoreCase));

    private static bool IsCachedWindowFresh(UsageWindow window, DateTimeOffset now)
    {
        return window.HideReset ||
            window.ResetAt is null ||
            window.ResetAt.Value.ToLocalTime() > now.Subtract(PassedResetStaleGrace);
    }

    private static ProviderUsage CloneProviderWithWindows(
        ProviderUsage usage,
        IEnumerable<UsageWindow> windows,
        string planName)
    {
        return new ProviderUsage
        {
            Name = usage.Name,
            SourceProviderName = usage.SourceProviderName,
            PlanName = planName,
            Source = usage.Source,
            StatusMessage = usage.StatusMessage,
            IsUnavailable = usage.IsUnavailable,
            LastCheckedAt = usage.LastCheckedAt,
            Windows = windows.ToList()
        };
    }

    private static LocalUsageReadResult TryReadLocalUsage(
        IReadOnlyList<string> candidatePaths,
        string planName,
        bool preferResolvedPlanName,
        CancellationToken cancellationToken)
    {
        ProviderUsage? freshLocalUsage = null;
        ProviderUsage? freshUnavailableUsage = null;
        ProviderUsage? staleLocalUsage = null;
        StaleLocalExport? staleLocalExport = null;
        var now = DateTimeOffset.Now;

        foreach (var path in candidatePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(path))
            {
                continue;
            }

            var text = File.ReadAllText(path);
            var usage = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? TryParseJson(text, path, planName, preferResolvedPlanName)
                : TryParseText(text, path, planName);

            if (!IsFreshLocalExport(path, text, out var exportUpdatedAt))
            {
                TrackStaleLocalExport(
                    path,
                    exportUpdatedAt,
                    StaleLocalExportReason.FileTooOld,
                    usage,
                    ref staleLocalUsage,
                    ref staleLocalExport);

                continue;
            }

            if (usage is not null &&
                !usage.IsUnavailable &&
                HasPassedResetWindow(usage, now))
            {
                TrackStaleLocalExport(
                    path,
                    exportUpdatedAt,
                    StaleLocalExportReason.PassedResetWindow,
                    usage,
                    ref staleLocalUsage,
                    ref staleLocalExport);

                continue;
            }

            if (usage is not null && !usage.IsUnavailable)
            {
                freshLocalUsage = usage;
                break;
            }

            if (usage is not null && usage.IsUnavailable)
            {
                freshUnavailableUsage ??= usage;
            }
        }

        return new LocalUsageReadResult(freshLocalUsage, freshUnavailableUsage, staleLocalUsage, staleLocalExport);
    }

    private static void TrackStaleLocalExport(
        string path,
        DateTimeOffset exportUpdatedAt,
        StaleLocalExportReason reason,
        ProviderUsage? usage,
        ref ProviderUsage? staleLocalUsage,
        ref StaleLocalExport? staleLocalExport)
    {
        if (staleLocalExport is null || exportUpdatedAt > staleLocalExport.UpdatedAt)
        {
            staleLocalExport = new StaleLocalExport(path, exportUpdatedAt, reason);
            staleLocalUsage = usage is not null && !usage.IsUnavailable ? usage : staleLocalUsage;
        }
    }

    private static ProviderUsage? TryParseJson(
        string text,
        string path,
        string fallbackPlanName,
        bool preferFallbackPlanName)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var planName = TryGetClaudePlanName(root, fallbackPlanName, preferFallbackPlanName);
            var windows = new List<UsageWindow>();

            AddOAuthLimitWindows(windows, root);

            if (root.TryGetProperty("rate_limits", out var rateLimits))
            {
                AddClaudeWindowIfMissing(windows, rateLimits, "five_hour", "5h");
                AddClaudeWindowIfMissing(windows, rateLimits, "seven_day", "7d");
            }
            else
            {
                AddClaudeWindowIfMissing(windows, root, "five_hour", "5h");
                AddClaudeWindowIfMissing(windows, root, "seven_day", "7d");
            }

            AddExtraUsageWindow(windows, root);
            ClaudeUsageCredits.AddBalance(windows, root);

            if (windows.Count == 0)
            {
                var statusMessage = root.TryGetProperty("statusMessage", out var statusMessageElement)
                    ? statusMessageElement.GetString()
                    : null;

                return ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    string.IsNullOrWhiteSpace(statusMessage) ? "Claude status export did not contain rate limit windows yet." : statusMessage,
                    path,
                    planName);
            }

            return new ProviderUsage
            {
                Name = "Anthropic",
                PlanName = planName,
                Source = path,
                StatusMessage = "Claude quota from local status output.",
                Windows = windows
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsFreshLocalExport(string path, string text, out DateTimeOffset exportUpdatedAt)
    {
        exportUpdatedAt = File.GetLastWriteTime(path);

        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("generatedAt", out var generatedAtElement) &&
                    generatedAtElement.ValueKind == JsonValueKind.String &&
                    ProviderJson.TryParseDateTimeOffset(generatedAtElement.GetString(), out var generatedAt))
                {
                    exportUpdatedAt = generatedAt;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
        }

        return DateTimeOffset.Now - exportUpdatedAt.ToLocalTime() <= LocalExportMaxAge;
    }

    private static string FormatRelativeAge(DateTimeOffset updatedAt)
    {
        var elapsed = DateTimeOffset.Now - updatedAt.ToLocalTime();
        if (elapsed.TotalMinutes < 90)
        {
            return $"{Math.Max(1, (int)Math.Round(elapsed.TotalMinutes))} minutes ago";
        }

        if (elapsed.TotalHours < 36)
        {
            return $"{Math.Max(1, (int)Math.Round(elapsed.TotalHours))} hours ago";
        }

        return $"{Math.Max(1, (int)Math.Round(elapsed.TotalDays))} days ago";
    }

    private static string FormatStaleExportMessage(StaleLocalExport staleExport)
    {
        return staleExport.Reason switch
        {
            StaleLocalExportReason.PassedResetWindow =>
                $"Claude status export has stale quota data; it contains a reset timestamp that already passed even though the file was updated {FormatRelativeAge(staleExport.UpdatedAt)}.",
            _ =>
                $"Claude status export is stale; last update was {FormatRelativeAge(staleExport.UpdatedAt)}."
        };
    }

    private async Task<string> TryCollectOAuthProfilePlanNameAsync(
        string claudeDirectory,
        ClaudeAccount? account,
        CancellationToken cancellationToken)
    {
        var credentialsPath = Path.Combine(claudeDirectory, ".credentials.json");
        if (!File.Exists(credentialsPath))
        {
            return string.Empty;
        }

        account = await ResolveAccountAsync(credentialsPath, account, forceRefresh: false, cancellationToken);
        var accessToken = account?.AccessToken;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return string.Empty;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return string.Empty;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return string.Empty;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                return TryGetClaudePlanName(document.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return string.Empty;
            }
        }
    }

    private async Task<OAuthUsageReadResult> TryCollectOAuthUsageAsync(
        string claudeDirectory,
        ClaudeAccount? account,
        string fallbackPlanName,
        CancellationToken cancellationToken)
    {
        var credentialsPath = Path.Combine(claudeDirectory, ".credentials.json");
        if (!File.Exists(credentialsPath))
        {
            return OAuthUsageReadResult.None;
        }

        account = await ResolveAccountAsync(credentialsPath, account, forceRefresh: false, cancellationToken);
        var accessToken = account?.AccessToken;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return _tokenRefresher is null
                ? OAuthUsageReadResult.None
                : OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    "Claude account login expired. Log this account in again from Settings.",
                    credentialsPath,
                    fallbackPlanName));
        }

        HttpResponseMessage response;
        var attempt = 1;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    "Claude OAuth usage endpoint timed out. Local status-line export will be used if it is fresh.",
                    credentialsPath,
                    fallbackPlanName));
            }
            catch (HttpRequestException ex)
            {
                return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    $"Claude OAuth usage endpoint failed: {ex.Message}",
                    credentialsPath,
                    fallbackPlanName));
            }

            // A 401 right after a token read usually means the stored token went stale
            // between refreshes; force one refresh and retry once.
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden &&
                attempt == 1 &&
                _tokenRefresher is not null)
            {
                response.Dispose();
                attempt++;

                var refreshedToken = await _tokenRefresher
                    .GetFreshAccessTokenAsync(credentialsPath, forceRefresh: true, cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(refreshedToken) ||
                    string.Equals(refreshedToken, accessToken, StringComparison.Ordinal))
                {
                    return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                        "Anthropic",
                        "Claude account login expired or was revoked. Log this account in again from Settings.",
                        credentialsPath,
                        fallbackPlanName));
                }

                accessToken = refreshedToken;
                continue;
            }

            break;
        }

        using (response)
        {
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    "Claude OAuth usage endpoint rejected the cached Claude Code credentials. Local status-line export is preferred; start Claude Code once if no status export exists yet.",
                    credentialsPath,
                    fallbackPlanName));
            }

            if (response.StatusCode is System.Net.HttpStatusCode.TooManyRequests)
            {
                return OAuthUsageReadResult.RateLimited(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    "Claude live usage endpoint is temporarily rate-limited. Local status-line export will be used if available.",
                    credentialsPath,
                    fallbackPlanName));
            }

            if (!response.IsSuccessStatusCode)
            {
                return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    $"Claude OAuth usage endpoint returned {FormatStatusCode(response)}. Local status-line export will be used if it is fresh.",
                    credentialsPath,
                    fallbackPlanName));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var windows = new List<UsageWindow>();
            var livePlanName = string.Empty;
            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                var root = document.RootElement;
                livePlanName = TryGetClaudePlanName(root);

                AddOAuthLimitWindows(windows, root);
                AddOAuthWindowIfMissing(windows, root, "five_hour", "5h");
                AddOAuthWindowIfMissing(windows, root, "seven_day", "7d");
                AddOAuthWindowIfMissing(windows, root, "seven_day_sonnet", "Sonnet", "Sonnet", "Weekly model limit");
                AddExtraUsageWindow(windows, root);
                ClaudeUsageCredits.AddBalance(windows, root);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return OAuthUsageReadResult.Unavailable(ProviderUsageFactory.Unavailable(
                    "Anthropic",
                    $"Claude OAuth usage endpoint returned an unexpected response shape: {ex.Message}. Local status-line export will be used if it is fresh.",
                    credentialsPath,
                    fallbackPlanName));
            }

            if (windows.Count == 0)
            {
                return string.IsNullOrWhiteSpace(livePlanName)
                    ? OAuthUsageReadResult.None
                    : OAuthUsageReadResult.PlanOnly(livePlanName);
            }

            var planName = string.IsNullOrWhiteSpace(livePlanName)
                ? fallbackPlanName
                : livePlanName;

            return OAuthUsageReadResult.Available(new ProviderUsage
            {
                Name = "Anthropic",
                PlanName = planName,
                Source = "Claude OAuth usage endpoint",
                StatusMessage = string.IsNullOrWhiteSpace(planName)
                    ? "Claude quota from local Claude Code OAuth credentials."
                    : $"Claude {planName} quota from local Claude Code OAuth credentials.",
                Windows = windows
            }, livePlanName);
        }
    }

    private static string FormatStatusCode(HttpResponseMessage response)
    {
        var status = $"{(int)response.StatusCode} {response.StatusCode}";
        return string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? status
            : $"{status} ({response.ReasonPhrase})";
    }

    private static ClaudeAccount? TryReadClaudeAccount(string credentialsPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(credentialsPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var planName = TryGetClaudePlanName(root);

            if (root.TryGetProperty("claudeAiOauth", out var oauth) &&
                oauth.ValueKind == JsonValueKind.Object &&
                oauth.TryGetProperty("accessToken", out var tokenElement))
            {
                return new ClaudeAccount(
                    tokenElement.GetString(), planName,
                    TryGetString(oauth, "accountUuid"),
                    ReadExpiry(oauth, "expiresAt"),
                    !string.IsNullOrWhiteSpace(TryGetString(oauth, "refreshToken")),
                    ReadExpiry(oauth, "refreshTokenExpiresAt"));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static void AddOAuthWindow(
        List<UsageWindow> windows,
        JsonElement root,
        string propertyName,
        string title,
        string displayGroupName = "",
        string detail = "")
    {
        if (!root.TryGetProperty(propertyName, out var window) ||
            window.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        if (!TryGetDouble(window, "utilization", out var usedPercent) &&
            !TryGetDouble(window, "used_percentage", out usedPercent))
        {
            return;
        }

        var resetAt = TryGetResetAt(window);

        windows.Add(ProviderUsageFactory.PercentWindow(
            title,
            usedPercent,
            NormalizeResetAt(usedPercent, resetAt),
            detail,
            displayGroupName));
    }

    private static void AddOAuthWindowIfMissing(
        List<UsageWindow> windows,
        JsonElement root,
        string propertyName,
        string title,
        string displayGroupName = "",
        string detail = "")
    {
        if (windows.Any(window => string.Equals(window.Title, title, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AddOAuthWindow(windows, root, propertyName, title, displayGroupName, detail);
    }

    private static void AddOAuthLimitWindows(List<UsageWindow> windows, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("limits", out var limits) ||
            limits.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var limit in limits.EnumerateArray())
        {
            if (limit.ValueKind != JsonValueKind.Object ||
                !TryGetDouble(limit, "percent", out var usedPercent))
            {
                continue;
            }

            var display = GetOAuthLimitDisplay(limit);
            if (string.IsNullOrWhiteSpace(display.Title))
            {
                continue;
            }

            var resetAt = TryGetResetAt(limit);
            windows.Add(ProviderUsageFactory.PercentWindow(
                display.Title,
                usedPercent,
                NormalizeResetAt(usedPercent, resetAt),
                display.Detail,
                display.GroupName));
        }
    }

    private static OAuthLimitDisplay GetOAuthLimitDisplay(JsonElement limit)
    {
        var kind = TryGetString(limit, "kind");
        var group = TryGetString(limit, "group");
        if (string.Equals(kind, "session", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(group, "session", StringComparison.OrdinalIgnoreCase))
        {
            return new OAuthLimitDisplay("5h");
        }

        if (string.Equals(kind, "weekly_all", StringComparison.OrdinalIgnoreCase))
        {
            return new OAuthLimitDisplay("7d");
        }

        if (string.Equals(kind, "weekly_scoped", StringComparison.OrdinalIgnoreCase))
        {
            var modelName = limit.TryGetProperty("scope", out var scope)
                ? TryFindStringProperty(scope, "display_name")
                : null;
            var title = PlanNameFormatter.Format(modelName);
            return string.IsNullOrWhiteSpace(title)
                ? new OAuthLimitDisplay(string.Empty)
                : new OAuthLimitDisplay(title, title, "Weekly model limit");
        }

        return new OAuthLimitDisplay(string.Empty);
    }

    private static void AddExtraUsageWindow(List<UsageWindow> windows, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("extra_usage", out var extraUsage) ||
            extraUsage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (extraUsage.TryGetProperty("is_enabled", out var enabledElement) &&
            enabledElement.ValueKind == JsonValueKind.False)
        {
            return;
        }

        var currency = TryGetString(extraUsage, "currency") ?? "USD";
        if (!TryGetDouble(extraUsage, "monthly_limit", out var rawLimit) &&
            !TryGetDouble(extraUsage, "limit", out rawLimit) &&
            !TryGetDouble(extraUsage, "spend_limit", out rawLimit))
        {
            return;
        }

        var limit = NormalizeCreditAmount(rawLimit, currency);
        if (limit <= 0)
        {
            return;
        }

        var hasUsed = TryGetDouble(extraUsage, "used_credits", out var rawUsed) ||
            TryGetDouble(extraUsage, "used", out rawUsed) ||
            TryGetDouble(extraUsage, "usage", out rawUsed) ||
            TryGetDouble(extraUsage, "spent", out rawUsed);

        double used;
        if (hasUsed)
        {
            used = NormalizeCreditAmount(rawUsed, currency);
        }
        else if (TryGetDouble(extraUsage, "utilization", out var utilization))
        {
            var usedRatio = utilization <= 1 ? utilization : utilization / 100;
            used = Math.Clamp(usedRatio, 0, 1) * limit;
        }
        else if (TryGetDouble(extraUsage, "remaining_credits", out var rawRemaining))
        {
            var remainingCredits = NormalizeCreditAmount(rawRemaining, currency);
            used = Math.Max(limit - remainingCredits, 0);
        }
        else
        {
            return;
        }

        used = Math.Clamp(used, 0, limit);
        var remaining = Math.Max(limit - used, 0);

        windows.Add(new UsageWindow
        {
            Title = "Extra usage",
            DisplayGroupName = GetExtraUsageDisplayGroup(windows),
            Limit = limit,
            Used = used,
            Remaining = remaining,
            RemainingText = $"{FormatCreditAmount(used, currency)} of {FormatCreditAmount(limit, currency)}",
            Detail = "Monthly spend limit",
            HideReset = true
        });
    }

    private static string GetExtraUsageDisplayGroup(IEnumerable<UsageWindow> windows)
    {
        return windows
            .Select(window => window.DisplayGroupName)
            .FirstOrDefault(groupName => !string.IsNullOrWhiteSpace(groupName)) ?? "Credits";
    }

    private static double NormalizeCreditAmount(double amount, string currency)
    {
        return UsesMinorCurrencyUnit(currency) ? amount / 100 : amount;
    }

    private static bool UsesMinorCurrencyUnit(string currency)
    {
        return !string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(currency, "KRW", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCreditAmount(double amount, string currency)
    {
        var rounded = Math.Round(amount, 2);
        var format = Math.Abs(rounded - Math.Round(rounded)) < 0.005 ? "0" : "0.00";
        var value = rounded.ToString(format, CultureInfo.InvariantCulture);

        return string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            ? "$" + value
            : $"{value} {currency.ToUpperInvariant()}";
    }

    private static void AddClaudeWindow(List<UsageWindow> windows, JsonElement container, string propertyName, string title)
    {
        if (container.ValueKind != JsonValueKind.Object ||
            !container.TryGetProperty(propertyName, out var window) ||
            window.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!TryGetDouble(window, "used_percentage", out var usedPercent) &&
            !TryGetDouble(window, "used_percent", out usedPercent))
        {
            return;
        }

        var resetAt = TryGetResetAt(window);

        windows.Add(ProviderUsageFactory.PercentWindow(title, usedPercent, resetAt));
    }

    private static void AddClaudeWindowIfMissing(List<UsageWindow> windows, JsonElement container, string propertyName, string title)
    {
        if (windows.Any(window => string.Equals(window.Title, title, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AddClaudeWindow(windows, container, propertyName, title);
    }

    private static bool TryGetDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0;

        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        return ProviderJson.TryGetDouble(element, propertyName, out value);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
    }

    private static DateTimeOffset? TryGetResetAt(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            (!element.TryGetProperty("resets_at", out var resetElement) &&
            !element.TryGetProperty("reset_at", out resetElement)))
        {
            return null;
        }

        return resetElement.ValueKind switch
        {
            JsonValueKind.Number when resetElement.TryGetInt64(out var unixSeconds) =>
                DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            JsonValueKind.String when ProviderJson.TryParseInt64(resetElement.GetString(), out var unixSeconds) =>
                DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            JsonValueKind.String when ProviderJson.TryParseDateTimeOffset(resetElement.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static DateTimeOffset? NormalizeResetAt(double usedPercent, DateTimeOffset? resetAt)
    {
        if (usedPercent <= 0.1 &&
            resetAt is { } resetAtValue &&
            resetAtValue <= DateTimeOffset.Now.AddMinutes(-1))
        {
            return null;
        }

        return resetAt;
    }

    private static bool HasPassedResetWindow(ProviderUsage usage, DateTimeOffset now)
    {
        return usage.Windows.Any(window =>
            !window.IsInactive &&
            window.ResetAt is { } resetAt &&
            resetAt <= now.Subtract(PassedResetStaleGrace));
    }

    private static ProviderUsage? TryParseText(string text, string path, string planName)
    {
        var windows = new List<UsageWindow>();
        var fiveHourMatch = FiveHourRegex().Match(text);
        var sevenDayMatch = SevenDayRegex().Match(text);

        if (fiveHourMatch.Success && ProviderJson.TryParseDouble(fiveHourMatch.Groups["used"].Value, out var fiveHourUsed))
        {
            windows.Add(ProviderUsageFactory.PercentWindow("5h", fiveHourUsed, null));
        }

        if (sevenDayMatch.Success && ProviderJson.TryParseDouble(sevenDayMatch.Groups["used"].Value, out var sevenDayUsed))
        {
            windows.Add(ProviderUsageFactory.PercentWindow("7d", sevenDayUsed, null));
        }

        if (windows.Count == 0)
        {
            return null;
        }

        return new ProviderUsage
        {
            Name = "Anthropic",
            PlanName = planName,
            Source = path,
            StatusMessage = "Claude quota from local text status output.",
            Windows = windows
        };
    }

    private static string TryGetClaudePlanName(
        JsonElement root,
        string fallbackPlanName,
        bool preferFallbackPlanName = false)
    {
        if (preferFallbackPlanName &&
            !string.IsNullOrWhiteSpace(fallbackPlanName))
        {
            return fallbackPlanName;
        }

        var planName = TryGetClaudePlanName(root);
        if (!string.IsNullOrWhiteSpace(planName))
        {
            return planName;
        }

        return fallbackPlanName;
    }

    private static string TryGetClaudePlanName(JsonElement root)
    {
        var subscriptionType = TryFindFirstStringProperty(root, "subscriptionType", "subscription_type");
        if (string.IsNullOrWhiteSpace(subscriptionType))
        {
            var organizationType = TryFindStringProperty(root, "organization_type");
            if (organizationType?.Contains("claude_max", StringComparison.OrdinalIgnoreCase) == true ||
                TryFindBooleanProperty(root, "has_claude_max") == true)
            {
                subscriptionType = "max";
            }
            else if (organizationType?.Contains("claude_pro", StringComparison.OrdinalIgnoreCase) == true ||
                TryFindBooleanProperty(root, "has_claude_pro") == true)
            {
                subscriptionType = "pro";
            }
        }

        var rateLimitTier = TryFindFirstStringProperty(root, "rateLimitTier", "rate_limit_tier");
        var planName = PlanNameFormatter.FormatClaude(subscriptionType, rateLimitTier);
        if (!string.IsNullOrWhiteSpace(planName))
        {
            return planName;
        }

        return PlanNameFormatter.Format(
            TryFindFirstStringProperty(root, "planName", "plan_name") ??
            TryFindStringProperty(root, "plan"));
    }

    private static string? TryFindFirstStringProperty(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var value = TryFindStringProperty(element, propertyName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? TryFindStringProperty(JsonElement element, string propertyName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(propertyName) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        return property.Value.GetString();
                    }

                    var nested = TryFindStringProperty(property.Value, propertyName);
                    if (!string.IsNullOrWhiteSpace(nested))
                    {
                        return nested;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var nested = TryFindStringProperty(item, propertyName);
                    if (!string.IsNullOrWhiteSpace(nested))
                    {
                        return nested;
                    }
                }

                break;
        }

        return null;
    }

    private static bool? TryFindBooleanProperty(JsonElement element, string propertyName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(propertyName) &&
                        property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        return property.Value.GetBoolean();
                    }

                    var nested = TryFindBooleanProperty(property.Value, propertyName);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var nested = TryFindBooleanProperty(item, propertyName);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                break;
        }

        return null;
    }

    private static DateTimeOffset? GetExhaustionRetryAt(ProviderUsage? usage, DateTimeOffset now)
    {
        if (usage is null)
        {
            return null;
        }

        var retryAt = usage.Windows
            .Where(window => window.RemainingPercent <= 0.1 && window.ResetAt is not null && window.ResetAt.Value.ToLocalTime() > now)
            .Select(window => window.ResetAt!.Value.ToLocalTime())
            .DefaultIfEmpty()
            .Max();

        return retryAt == default ? null : retryAt;
    }

    private static ProviderUsage WithStatusNote(ProviderUsage usage, string note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return usage;
        }

        return new ProviderUsage
        {
            Name = usage.Name,
            SourceProviderName = usage.SourceProviderName,
            PlanName = usage.PlanName,
            Source = usage.Source,
            StatusMessage = usage.StatusMessage + " " + note,
            IsUnavailable = usage.IsUnavailable,
            LastCheckedAt = usage.LastCheckedAt,
            Windows = usage.Windows
        };
    }

    private static ProviderUsage CreateCachedOAuthFallback(ProviderUsage usage, string note)
    {
        const string fallbackNote = "Showing last successful Claude OAuth usage check because fresh Claude quota data was not available.";
        var statusNote = string.IsNullOrWhiteSpace(note)
            ? fallbackNote
            : fallbackNote + " " + note;

        return new ProviderUsage
        {
            Name = usage.Name,
            SourceProviderName = usage.SourceProviderName,
            PlanName = usage.PlanName,
            Source = string.IsNullOrWhiteSpace(usage.Source)
                ? "Cached Claude OAuth usage endpoint"
                : usage.Source + " cache",
            StatusMessage = usage.StatusMessage + " " + statusNote,
            IsUnavailable = usage.IsUnavailable,
            LastCheckedAt = usage.LastCheckedAt,
            Windows = usage.Windows
        };
    }

    private void PauseCommandRefresh(DateTimeOffset retryAt, string message)
    {
        var now = Clock.GetLocalNow();
        _nextCommandRefreshAt = retryAt <= now
            ? now.Add(CommandFailureBackoff)
            : retryAt;
        _commandRefreshPauseMessage = message;
    }

    private void PauseOAuthUsage(DateTimeOffset retryAt, string message)
    {
        var now = Clock.GetLocalNow();
        _nextOAuthUsageAt = retryAt <= now
            ? now.Add(OAuthRateLimitBackoff)
            : retryAt;
        _oauthUsagePauseMessage = message;
    }

    private static void AddStatusNote(List<string> notes, string note)
    {
        if (!string.IsNullOrWhiteSpace(note))
        {
            notes.Add(note);
        }
    }

    private sealed record LocalUsageReadResult(
        ProviderUsage? FreshUsage,
        ProviderUsage? FreshUnavailableUsage,
        ProviderUsage? StaleUsage,
        StaleLocalExport? StaleExport);

    private sealed record OAuthUsageReadResult(ProviderUsage? Usage, bool IsRateLimited, string LivePlanName)
    {
        public static readonly OAuthUsageReadResult None = new(null, false, string.Empty);

        public static OAuthUsageReadResult Available(ProviderUsage usage, string livePlanName = "") =>
            new(usage, false, livePlanName);

        public static OAuthUsageReadResult Unavailable(ProviderUsage usage) =>
            new(usage, false, string.Empty);

        public static OAuthUsageReadResult RateLimited(ProviderUsage usage) =>
            new(usage, true, string.Empty);

        public static OAuthUsageReadResult PlanOnly(string livePlanName) =>
            new(null, false, livePlanName);
    }

    private sealed record OAuthLimitDisplay(string Title, string GroupName = "", string Detail = "");

    private sealed class ClaudeProfileCache
    {
        public string PlanName { get; init; } = string.Empty;

        public DateTimeOffset CachedAt { get; init; }
    }

    private sealed class ClaudeOAuthUsageCache
    {
        public DateTimeOffset CachedAt { get; init; }

        public ProviderUsage? Usage { get; init; }
    }

    private enum StaleLocalExportReason
    {
        FileTooOld,
        PassedResetWindow
    }

    private sealed record StaleLocalExport(string Path, DateTimeOffset UpdatedAt, StaleLocalExportReason Reason);

    [GeneratedRegex(@"5h\s*=\s*(?<used>\d+(?:\.\d+)?)%", RegexOptions.IgnoreCase)]
    private static partial Regex FiveHourRegex();

    [GeneratedRegex(@"7d\s*=\s*(?<used>\d+(?:\.\d+)?)%", RegexOptions.IgnoreCase)]
    private static partial Regex SevenDayRegex();
}
