using AIUsageMonitor.Models;

namespace AIUsageMonitor.ViewModels;

/// <summary>
/// One saved Claude account in the "Claude CLI account" quick-switch menus (overlay context menu
/// and tray menu). Clicking it switches the account the claude CLI / Claude Code uses.
/// </summary>
public sealed record ClaudeCliMenuEntry(string AccountId, string Label, bool IsActive)
{
    // Every saved (managed) account can be switched to; the hidden default entry is the ~/.claude
    // slot itself, never a switch target. The active mark comes from the live slot identity.
    public static IReadOnlyList<ClaudeCliMenuEntry> Build(IEnumerable<ProviderAccount> anthropicAccounts, string slotAccountUuid)
    {
        return anthropicAccounts
            .Where(account => !account.IsDefault)
            .Select(account => new ClaudeCliMenuEntry(
                account.Id,
                string.IsNullOrWhiteSpace(account.Label) ? account.Id : account.Label.Trim(),
                !string.IsNullOrWhiteSpace(slotAccountUuid) &&
                    string.Equals(account.AccountUuid, slotAccountUuid, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }
}
