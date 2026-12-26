using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIUsageMonitor.Models;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Collectors;

public sealed partial class ClaudeStatusFileUsageCollector
{
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromHours(1);
    private readonly Dictionary<string, DateTimeOffset> _recoveryAttempts = [];

    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal Func<CancellationToken, Task<CliQuotaRefreshResult>> RunClaudeAsync { get; init; } =
        CliQuotaRefreshRunner.RefreshClaudeAsync;

    private sealed record ClaudeAccount(
        string? AccessToken, string PlanName, string? AccountUuid = null,
        long? ExpiresAt = null, bool HasRefreshToken = false, long? RefreshTokenExpiresAt = null)
    {
        public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now.ToUnixTimeMilliseconds();
    }

    // Only an explicit, positive Unix-millisecond expiry is evidence for spending quota.
    private static long? ReadExpiry(JsonElement oauth, string name) =>
        oauth.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var ms) && ms > 0 ? ms : null;

    private static ProviderUsage LoginChanged(string path) => ProviderUsageFactory.Unavailable(
        KnownProviders.Anthropic, "Claude login changed during refresh. Checking again on the next update.", path);

    private async Task<(ClaudeAccount? Account, CliQuotaRefreshResult? Result, string Note)> RunSlotCommandAsync(
        string home, string path, ClaudeAccount original, bool recovery, CancellationToken cancellationToken)
    {
        var slotLock = ClaudeAccountSwitchService.GetSlotSwitchLock(home);
        await slotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // An account switch can complete while we wait. Never send a prompt on its behalf.
            var current = TryReadClaudeAccount(path);
            if (current is null || current.AccessToken != original.AccessToken)
            {
                return (null, null, string.Empty);
            }

            var now = Clock.GetUtcNow();
            if (recovery && !current.IsExpired(now))
            {
                return (current, null, string.Empty);
            }

            if (recovery && (!current.HasRefreshToken || current.RefreshTokenExpiresAt <= now.ToUnixTimeMilliseconds()))
            {
                return (current, null, "Claude login expired. Log in again from Claude Code.");
            }

            // Older logins lack accountUuid. Use their cached identity only to group attempts,
            // never to select credentials or write them into another account.
            var identityPath = ClaudeIdentityFiles.ClaudeJsonPathFor(home);
            var cachedIdentity = ClaudeIdentityFiles.TryReadOAuthAccountUuid(identityPath);
            var identity = current.AccountUuid ?? cachedIdentity;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity?.ToUpperInvariant() ?? "default")));
            var attemptsPath = Path.Combine(home, ".claude", "ai-usage-monitor-cli-recovery.json");
            ReadRecoveryAttempts(attemptsPath, now);
            if (_recoveryAttempts.TryGetValue(key, out var lastAttempt))
            {
                return (current, null, $"Claude CLI recovery was already attempted. Next attempt after {(lastAttempt + RecoveryCooldown).ToLocalTime():h:mm tt}.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (recovery)
            {
                // Reserve BEFORE launch. A canceled check, manual refresh, or restart must
                // not send a duplicate prompt, even if the first command never returned.
                _recoveryAttempts[key] = now;
                SaveRecoveryAttempts(attemptsPath);
            }

            var result = await RunClaudeAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Claude can rotate credentials and then fail the prompt. Conversely a successful
            // exit does not guarantee renewal. Check the login on disk in either case.
            var after = TryReadClaudeAccount(path);
            if (string.IsNullOrWhiteSpace(after?.AccessToken) ||
                !string.Equals(identity, after.AccountUuid ?? ClaudeIdentityFiles.TryReadOAuthAccountUuid(identityPath),
                    StringComparison.OrdinalIgnoreCase) ||
                (recovery && cachedIdentity is not null && !string.Equals(identity, cachedIdentity, StringComparison.OrdinalIgnoreCase)))
            {
                // The card may have been selected from a stale identity block while
                // the token was expired. Let the next live profile check settle it.
                return (null, null, string.Empty);
            }

            if (recovery && after.IsExpired(Clock.GetUtcNow()))
            {
                var reason = result.CommandFound ? "Claude Code did not renew the expired login." : "Claude Code was not found on PATH.";
                return (after, result, $"{reason} Next attempt after {(now + RecoveryCooldown).ToLocalTime():h:mm tt}.");
            }

            return (after, result, string.Empty);
        }
        finally
        {
            slotLock.Release();
        }
    }

    // Keep only recent timestamps and hashed account IDs. Never persist a token or CLI output.
    private void ReadRecoveryAttempts(string path, DateTimeOffset now)
    {
        try
        {
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path)) is { } saved)
            {
                foreach (var (key, time) in saved)
                {
                    if (time > _recoveryAttempts.GetValueOrDefault(key))
                        _recoveryAttempts[key] = time;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Keep the in-memory limit when the file is unavailable.
        }

        foreach (var (key, time) in _recoveryAttempts)
        {
            if (time > now || time <= now - RecoveryCooldown)
                _recoveryAttempts.Remove(key);
        }
    }

    private void SaveRecoveryAttempts(string path)
    {
        try
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_recoveryAttempts));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only directory still gets the in-memory limit.
        }
    }
}
