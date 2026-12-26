using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIUsageMonitor.Models;

namespace AIUsageMonitor.Services;

// Makes a managed account the active Claude CLI account by swapping its credentials into
// ~/.claude/.credentials.json (the approach community switcher tools use). The previous
// credentials are synced back to their managed account dir when we can identify them, and a
// timestamped backup is always written first. This switches the CLI only; the Claude Desktop
// app keeps its own session. Already-running claude sessions keep their old token until
// restarted.
//
// Claude Code stores identity in TWO files that must be swapped together: the OAuth token
// in .credentials.json (what actually authenticates and gets billed) and a cached
// `oauthAccount` block in .claude.json (what /status displays). For the default setup
// .claude.json lives at ~/.claude.json (profile root, next to the ~/.claude dir); for a
// CLAUDE_CONFIG_DIR it lives inside that dir. Swapping only the token leaves the CLI
// split-brained: billing one account while showing another.
public sealed class ClaudeAccountSwitchService
{
    private const int BackupsToKeep = 3;
    private const string BackupPrefix = ".credentials.json.aium-backup-";
    private const string ClaudeJsonBackupPrefix = ".claude.json.aium-backup-";

    private static readonly string[] StaleCacheFileNames =
    [
        "ai-usage-monitor-profile.json",
        "ai-usage-monitor-oauth-usage-cache.json",
        "ai-usage-monitor-usage.json",
        "apimonitor-usage.json"
    ];

    // One switch at a time per ~/.claude, across EVERY service instance (tray/overlay menus and the
    // Claude Accounts dialog each own one). A switch awaits profile lookups between reading and
    // writing the slot, so two overlapping switches could interleave their writes and leave the
    // token of one account next to the /status identity block of another.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SlotSwitchLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly AppSettingsService _settingsService;
    private readonly AppLogService _logService;
    private readonly AnthropicAccountManagerService _accountManager;
    private readonly AnthropicOAuthTokenRefresher _tokenRefresher;
    private readonly string _homeDirectory;

    public ClaudeAccountSwitchService(
        AppSettingsService settingsService,
        AppLogService logService,
        AnthropicAccountManagerService accountManager,
        AnthropicOAuthTokenRefresher? tokenRefresher = null,
        string? homeDirectory = null)
    {
        _settingsService = settingsService;
        _logService = logService;
        _accountManager = accountManager;
        _tokenRefresher = tokenRefresher ?? new AnthropicOAuthTokenRefresher(logService: logService);
        _homeDirectory = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public sealed record SwitchResult(bool Succeeded, string Message, bool AlreadyActive = false);

    public async Task<SwitchResult> SwitchToAsync(ProviderAccount target, CancellationToken cancellationToken)
    {
        var slotLock = GetSlotSwitchLock(_homeDirectory);
        await slotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SwitchToCoreAsync(target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slotLock.Release();
        }
    }

    // A monitor-started Claude process can rotate the login too. Keep it out of a switch.
    internal static SemaphoreSlim GetSlotSwitchLock(string homeDirectory) =>
        SlotSwitchLocks.GetOrAdd(Path.GetFullPath(Path.Combine(homeDirectory, ".claude")), _ => new SemaphoreSlim(1, 1));

    private async Task<SwitchResult> SwitchToCoreAsync(ProviderAccount target, CancellationToken cancellationToken)
    {
        if (target.IsDefault)
        {
            return new SwitchResult(false, "The default account is whatever ~/.claude is already logged into; pick a managed account to switch to.");
        }

        var targetCredentialsPath = Path.Combine(target.ConfigDir, ".credentials.json");
        if (string.IsNullOrWhiteSpace(target.ConfigDir) || !File.Exists(targetCredentialsPath))
        {
            return new SwitchResult(false, $"'{target.Label}' has no saved login. Use 'Log in again' first.");
        }

        // Refresh the target's token first so the swapped-in credentials are immediately live.
        var freshToken = await _tokenRefresher
            .GetFreshAccessTokenAsync(targetCredentialsPath, forceRefresh: false, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(freshToken))
        {
            return new SwitchResult(false, $"'{target.Label}' has an expired login. Use 'Log in again', then switch.");
        }

        var claudeDirectory = Path.Combine(_homeDirectory, ".claude");
        var defaultCredentialsPath = Path.Combine(claudeDirectory, ".credentials.json");
        Directory.CreateDirectory(claudeDirectory);

        var settings = _settingsService.Load();

        if (File.Exists(defaultCredentialsPath))
        {
            var activeIdentity = await _accountManager
                .TryFetchIdentityAsync(defaultCredentialsPath, cancellationToken)
                .ConfigureAwait(false);
            var activeUuid = activeIdentity?.Uuid
                ?? settings.ProviderAccounts.FirstOrDefault(account => account.IsDefault &&
                    string.Equals(account.ProviderName, KnownProviders.Anthropic, StringComparison.OrdinalIgnoreCase))?.AccountUuid;

            if (!string.IsNullOrWhiteSpace(activeUuid) &&
                !string.IsNullOrWhiteSpace(target.AccountUuid) &&
                string.Equals(activeUuid, target.AccountUuid, StringComparison.OrdinalIgnoreCase))
            {
                // Even a no-op switch repairs a split-brain: the token may already be this
                // account's while /status still displays a stale cached identity.
                var repaired = await RepairIdentityBlocksAsync(target, defaultCredentialsPath, cancellationToken)
                    .ConfigureAwait(false);
                return new SwitchResult(
                    true,
                    repaired
                        ? $"'{target.Label}' was already the active Claude CLI account, but its cached identity info was stale; repaired it (restart claude sessions to see the right name in /status)."
                        : $"'{target.Label}' is already the active Claude CLI account.",
                    AlreadyActive: true);
            }

            // Sync-back: ~/.claude holds the freshest (possibly rotated) tokens for whichever
            // managed account is currently active, so copy them home before overwriting.
            if (!string.IsNullOrWhiteSpace(activeUuid))
            {
                var activeManagedAccount = settings.ProviderAccounts.FirstOrDefault(account =>
                    !account.IsDefault &&
                    !string.IsNullOrWhiteSpace(account.ConfigDir) &&
                    string.Equals(account.AccountUuid, activeUuid, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(account.Id, target.Id, StringComparison.OrdinalIgnoreCase));
                if (activeManagedAccount is not null)
                {
                    TryCopyCredentials(defaultCredentialsPath, Path.Combine(activeManagedAccount.ConfigDir, ".credentials.json"));

                    // Only sync the identity block back when home's block really belongs to
                    // this account. A stale home block (a previous split-brain) must not be
                    // laundered into the managed dir, where it would poison later switches.
                    if (HomeOAuthBlockMatches(activeManagedAccount.AccountUuid))
                    {
                        TryCopyOAuthAccountBlock(HomeClaudeJsonPath, ManagedClaudeJsonPath(activeManagedAccount.ConfigDir));
                    }
                }
                else if (activeIdentity is not null)
                {
                    // The outgoing login is not stored anywhere we manage: adopt it as its
                    // own account so it stays monitored and can be switched back to later.
                    AdoptOutgoingIdentity(settings, activeIdentity, defaultCredentialsPath);
                    settings = _settingsService.Load();
                }
            }

            try
            {
                var backupPath = Path.Combine(
                    claudeDirectory,
                    $"{BackupPrefix}{DateTimeOffset.Now:yyyyMMdd-HHmmss}");
                File.Copy(defaultCredentialsPath, backupPath, overwrite: true);
                PruneBackups(claudeDirectory, BackupPrefix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SwitchResult(false, $"Could not back up the current ~/.claude credentials: {ex.Message}");
            }
        }

        if (!TryCopyCredentials(targetCredentialsPath, defaultCredentialsPath))
        {
            return new SwitchResult(false, "Could not write the new credentials into ~/.claude.");
        }

        // Swap the cached identity block too or the CLI's /status keeps showing the old
        // account while the new token gets billed. Backed up alongside the credentials.
        try
        {
            if (File.Exists(HomeClaudeJsonPath))
            {
                var identityBackupPath = Path.Combine(
                    claudeDirectory,
                    $"{ClaudeJsonBackupPrefix}{DateTimeOffset.Now:yyyyMMdd-HHmmss}");
                File.Copy(HomeClaudeJsonPath, identityBackupPath, overwrite: true);
                PruneBackups(claudeDirectory, ClaudeJsonBackupPrefix);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logService.Error("Anthropic", $"Could not back up ~/.claude.json before the identity swap: {ex.Message}");
        }

        // Heal a missing or stale identity block in the target dir before installing it:
        // the profile endpoint (queried with the just-swapped-in token) is authoritative.
        var targetClaudeJsonPath = ManagedClaudeJsonPath(target.ConfigDir);
        var targetBlockUuid = TryReadOAuthAccountUuid(targetClaudeJsonPath);
        if (!string.IsNullOrWhiteSpace(target.AccountUuid) &&
            !string.Equals(targetBlockUuid, target.AccountUuid, StringComparison.OrdinalIgnoreCase))
        {
            var rebuiltBlock = await _accountManager
                .TryFetchOAuthAccountBlockAsync(defaultCredentialsPath, cancellationToken)
                .ConfigureAwait(false);
            if (rebuiltBlock is not null)
            {
                TryWriteOAuthAccountBlock(targetClaudeJsonPath, rebuiltBlock);
                _logService.Info(
                    "Anthropic",
                    $"Rebuilt the cached account identity block for '{target.Label}' from the live profile endpoint.");
            }
        }

        if (!TryCopyOAuthAccountBlock(targetClaudeJsonPath, HomeClaudeJsonPath))
        {
            _logService.Error(
                "Anthropic",
                $"'{target.Label}' has no cached oauthAccount block to install; claude /status may show the previous account name until the next login.");
        }

        // Without this the default "Anthropic" card would keep showing the previous
        // account's cached plan/usage for hours.
        foreach (var cacheFileName in StaleCacheFileNames)
        {
            var cachePath = Path.Combine(claudeDirectory, cacheFileName);
            try
            {
                if (File.Exists(cachePath))
                {
                    File.Delete(cachePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logService.Error("Anthropic", $"Could not delete stale cache {cachePath}: {ex.Message}");
            }
        }

        var defaultAccount = settings.ProviderAccounts.FirstOrDefault(account => account.IsDefault &&
            string.Equals(account.ProviderName, KnownProviders.Anthropic, StringComparison.OrdinalIgnoreCase));
        if (defaultAccount is not null)
        {
            defaultAccount.Email = target.Email;
            defaultAccount.AccountUuid = target.AccountUuid;
            // Any personal name for the outgoing login moved to its adopted entry; the
            // slot itself goes back to being anonymous (the aggregator shows the active
            // managed account's name on the slot card).
            defaultAccount.Label = ProviderAccount.DefaultAccountLabel;
            _settingsService.Update(current =>
            {
                var slot = current.ProviderAccounts.FirstOrDefault(a => a.IsDefault && a.ProviderName == KnownProviders.Anthropic);
                if (slot is null) return;
                slot.Email = target.Email;
                slot.AccountUuid = target.AccountUuid;
                slot.Label = ProviderAccount.DefaultAccountLabel;
            });
        }

        _logService.Info("Anthropic", $"Switched the Claude CLI account in ~/.claude to '{target.Label}'.");
        return new SwitchResult(
            true,
            $"Switched. New claude sessions now use '{target.Label}'. Already-running claude sessions (terminal or the Claude Code desktop app) keep the old account until restarted, or may pick up the new one when their token next refreshes.");
    }

    // Repairs a split-brain for the account that is already active in ~/.claude: makes the
    // cached /status identity agree with what the token actually authenticates as. Safe to
    // call any time; does nothing when everything already matches.
    public async Task<bool> RepairIdentityCacheAsync(ProviderAccount activeAccount, CancellationToken cancellationToken)
    {
        var defaultCredentialsPath = Path.Combine(_homeDirectory, ".claude", ".credentials.json");

        // Writes the same identity blocks as a switch, so it shares the switch guard.
        var slotLock = GetSlotSwitchLock(_homeDirectory);
        await slotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(defaultCredentialsPath) || string.IsNullOrWhiteSpace(activeAccount.AccountUuid))
            {
                return false;
            }

            // The caller chose activeAccount before waiting for the guard, and a switch that held
            // it may have replaced the slot token since. Re-check under the guard: unless the
            // current token still authenticates as activeAccount, write nothing, or the queued
            // repair would put the previous account's /status identity next to the new token.
            var liveIdentity = await _accountManager
                .TryFetchIdentityAsync(defaultCredentialsPath, cancellationToken)
                .ConfigureAwait(false);
            if (liveIdentity is null ||
                !string.Equals(liveIdentity.Uuid, activeAccount.AccountUuid, StringComparison.OrdinalIgnoreCase))
            {
                _logService.Info(
                    "Anthropic",
                    $"Skipped the identity repair for '{activeAccount.Label}': the current ~/.claude login is no longer verified as that account.");
                return false;
            }

            return await RepairIdentityBlocksAsync(activeAccount, defaultCredentialsPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slotLock.Release();
        }
    }

    // Makes the cached identity blocks (target dir and home) agree with the account the
    // active token actually belongs to. Returns true when anything was repaired.
    private async Task<bool> RepairIdentityBlocksAsync(
        ProviderAccount target,
        string defaultCredentialsPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(target.AccountUuid) || string.IsNullOrWhiteSpace(target.ConfigDir))
        {
            return false;
        }

        var repaired = false;
        var targetClaudeJsonPath = ManagedClaudeJsonPath(target.ConfigDir);

        if (!string.Equals(TryReadOAuthAccountUuid(targetClaudeJsonPath), target.AccountUuid, StringComparison.OrdinalIgnoreCase))
        {
            var rebuiltBlock = await _accountManager
                .TryFetchOAuthAccountBlockAsync(defaultCredentialsPath, cancellationToken)
                .ConfigureAwait(false);
            if (rebuiltBlock is not null && TryWriteOAuthAccountBlock(targetClaudeJsonPath, rebuiltBlock))
            {
                repaired = true;
                _logService.Info("Anthropic", $"Rebuilt the cached identity block for '{target.Label}'.");
            }
        }

        if (!HomeOAuthBlockMatches(target.AccountUuid) &&
            TryCopyOAuthAccountBlock(targetClaudeJsonPath, HomeClaudeJsonPath))
        {
            repaired = true;
            _logService.Info("Anthropic", "Repaired the stale cached identity in ~/.claude.json.");
        }

        return repaired;
    }

    private string HomeClaudeJsonPath => Path.Combine(_homeDirectory, ".claude.json");

    private static string ManagedClaudeJsonPath(string configDir) => ClaudeIdentityFiles.ClaudeJsonPathFor(configDir);

    private bool TryCopyOAuthAccountBlock(string sourceClaudeJsonPath, string destinationClaudeJsonPath)
    {
        if (ClaudeIdentityFiles.TryCopyOAuthAccountBlock(sourceClaudeJsonPath, destinationClaudeJsonPath, out var error))
        {
            return true;
        }

        if (error is not null)
        {
            _logService.Error(
                "Anthropic",
                $"Could not copy the oauthAccount identity block from {sourceClaudeJsonPath} to {destinationClaudeJsonPath}: {error}");
        }

        return false;
    }

    private bool TryWriteOAuthAccountBlock(string destinationClaudeJsonPath, JsonNode oauthAccount)
    {
        if (ClaudeIdentityFiles.TryWriteOAuthAccountBlock(destinationClaudeJsonPath, oauthAccount, out var error))
        {
            return true;
        }

        if (error is not null)
        {
            _logService.Error(
                "Anthropic",
                $"Could not write the oauthAccount identity block to {destinationClaudeJsonPath}: {error}");
        }

        return false;
    }

    private static string? TryReadOAuthAccountUuid(string claudeJsonPath) =>
        ClaudeIdentityFiles.TryReadOAuthAccountUuid(claudeJsonPath);

    private bool HomeOAuthBlockMatches(string accountUuid)
    {
        if (string.IsNullOrWhiteSpace(accountUuid))
        {
            return false;
        }

        var homeBlockUuid = TryReadOAuthAccountUuid(HomeClaudeJsonPath);
        return string.Equals(homeBlockUuid, accountUuid, StringComparison.OrdinalIgnoreCase);
    }

    private void AdoptOutgoingIdentity(
        AppSettings settings,
        AnthropicAccountManagerService.AccountIdentity identity,
        string defaultCredentialsPath)
    {
        var defaultAccount = settings.ProviderAccounts.FirstOrDefault(account => account.IsDefault &&
            string.Equals(account.ProviderName, KnownProviders.Anthropic, StringComparison.OrdinalIgnoreCase));
        var defaultLabel = defaultAccount?.Label;
        var label = !string.IsNullOrWhiteSpace(defaultLabel) &&
            !string.Equals(defaultLabel, ProviderAccount.DefaultAccountLabel, StringComparison.OrdinalIgnoreCase)
            ? defaultLabel
            : !string.IsNullOrWhiteSpace(identity.Email) ? identity.Email : "Previous account";

        // The label moves to the adopted entry; clear it off the default row first or the
        // display-key dedupe in Normalize() would rename the adopted account.
        if (defaultAccount is not null &&
            !string.Equals(defaultAccount.Label, ProviderAccount.DefaultAccountLabel, StringComparison.OrdinalIgnoreCase))
        {
            defaultAccount.Label = ProviderAccount.DefaultAccountLabel;
            _settingsService.Update(current =>
            {
                var slot = current.ProviderAccounts.FirstOrDefault(a => a.IsDefault && a.ProviderName == KnownProviders.Anthropic);
                if (slot is not null) slot.Label = ProviderAccount.DefaultAccountLabel;
            });
        }

        var adopted = _accountManager.CreateAccount(label);
        if (!TryCopyCredentials(defaultCredentialsPath, Path.Combine(adopted.ConfigDir, ".credentials.json")))
        {
            _accountManager.RemoveAccount(adopted.Id);
            return;
        }

        if (HomeOAuthBlockMatches(identity.Uuid))
        {
            TryCopyOAuthAccountBlock(HomeClaudeJsonPath, ManagedClaudeJsonPath(adopted.ConfigDir));
        }

        _settingsService.Update(current =>
        {
            var savedAccount = current.ProviderAccounts.FirstOrDefault(account => account.Id == adopted.Id);
            if (savedAccount is null) return;
            savedAccount.Email = identity.Email;
            savedAccount.AccountUuid = identity.Uuid;
            var slot = current.ProviderAccounts.FirstOrDefault(a => a.IsDefault && a.ProviderName == KnownProviders.Anthropic);
            if (slot?.ClaudeBilling is { } billing && string.Equals(billing.AccountUuid, identity.Uuid, StringComparison.OrdinalIgnoreCase))
            {
                savedAccount.ClaudeBilling = billing;
                slot.ClaudeBilling = null;
            }
        });

        _logService.Info("Anthropic", $"Kept the previous CLI login as account '{label}' so it can be switched back to.");
    }

    private bool TryCopyCredentials(string sourcePath, string destinationPath)
    {
        if (ClaudeIdentityFiles.TryCopyCredentials(sourcePath, destinationPath, out var error))
        {
            return true;
        }

        _logService.Error("Anthropic", $"Could not copy credentials from {sourcePath} to {destinationPath}: {error}");
        return false;
    }

    private static void PruneBackups(string claudeDirectory, string prefix)
    {
        var backups = Directory.GetFiles(claudeDirectory, $"{prefix}*")
            .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
            .Skip(BackupsToKeep);

        foreach (var backup in backups)
        {
            try
            {
                File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
