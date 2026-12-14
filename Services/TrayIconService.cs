using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AIUsageMonitor.Models;
using AIUsageMonitor.ViewModels;
using AIUsageMonitor.Views;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace AIUsageMonitor.Services;

public sealed class TrayIconService : IDisposable
{
    private const int WindowPlacementSaveDelayMilliseconds = 500;

    private readonly UsageAggregatorService _usageAggregatorService;
    private readonly AppSettingsService _settingsService;
    private readonly AppLogService _logService;
    private readonly ClaudeStatusExporterService _claudeStatusExporterService;
    private readonly UsageOverlayViewModel _viewModel = new();
    private readonly Icon _appIcon;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _relativeTimeTimer = new();
    private readonly DispatcherTimer _windowPlacementSaveTimer = new();
    private readonly SemaphoreSlim _refreshSemaphore = new(1, 1);
    private AppSettings _settings;
    private UsageOverlayWindow? _overlayWindow;
    private LogWindow? _logWindow;
    private CursorDashboardLoginWindow? _cursorDashboardLoginWindow;
    private CancellationTokenSource? _refreshCts;
    private bool _suppressNextCancellationLog;
    private bool _suspendOverlayPlacementSave;
    private bool _disposed;
    private bool _claudeAccountsWindowOpen;
    private bool _claudeSwitchInProgress;
    private ClaudeAccountSwitchService? _claudeSwitchService;

    public TrayIconService(UsageAggregatorService usageAggregatorService, AppSettingsService settingsService, AppLogService logService)
    {
        _usageAggregatorService = usageAggregatorService;
        _settingsService = settingsService;
        _logService = logService;
        _claudeStatusExporterService = new ClaudeStatusExporterService(logService);
        _appIcon = AppIconService.LoadTrayIcon();
        _settings = _settingsService.Load();
        EnsureClaudeStatusExporterIfEnabled();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Show Seth's AI Usage Monitor", null, (_, _) => Dispatch(ShowOverlay));
        menu.Items.Add("Refresh Now", null, (_, _) => Dispatch(() => _ = ManualRefreshAsync()));
        menu.Items.Add("Settings", null, (_, _) => Dispatch(ShowSettings));
        var claudeCliMenu = new WinForms.ToolStripMenuItem("Claude CLI account");
        claudeCliMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("Loading...") { Enabled = false });
        claudeCliMenu.DropDownOpening += (_, _) => RebuildTrayClaudeCliMenu(claudeCliMenu);
        menu.Items.Add(claudeCliMenu);
        menu.Items.Add("Logs", null, (_, _) => Dispatch(ShowLogs));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatch(Exit));

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = AppMetadata.DisplayNameWithVersion,
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.MouseUp += NotifyIconOnMouseUp;

        _refreshTimer.Tick += RefreshTimerOnTick;
        _relativeTimeTimer.Interval = TimeSpan.FromSeconds(30);
        _relativeTimeTimer.Tick += RelativeTimeTimerOnTick;
        _relativeTimeTimer.Start();
        _windowPlacementSaveTimer.Interval = TimeSpan.FromMilliseconds(WindowPlacementSaveDelayMilliseconds);
        _windowPlacementSaveTimer.Tick += WindowPlacementSaveTimerOnTick;
        ConfigureRefreshTimer();
        _viewModel.SetAutoRefreshInterval(_settings.UpdateIntervalMinutes);
        _viewModel.SetHighlightActiveClaudeAccount(_settings.HighlightActiveClaudeAccount);
        UpdateLogSummary();
        _ = RefreshUsageAsync(force: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _windowPlacementSaveTimer.Stop();
        SaveOverlayWindowPlacement();
        _refreshCts?.Cancel();
        _refreshCts = null;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= RefreshTimerOnTick;
        _relativeTimeTimer.Stop();
        _relativeTimeTimer.Tick -= RelativeTimeTimerOnTick;
        _windowPlacementSaveTimer.Tick -= WindowPlacementSaveTimerOnTick;
        _notifyIcon.MouseUp -= NotifyIconOnMouseUp;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }

    private void NotifyIconOnMouseUp(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Left)
        {
            Dispatch(ToggleOverlay);
        }
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = WpfApplication.Current.Dispatcher;

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    private void ToggleOverlay()
    {
        if (_overlayWindow?.IsVisible == true && _overlayWindow.WindowState != WindowState.Minimized)
        {
            SaveOverlayWindowPlacement();
            _overlayWindow.Hide();
            return;
        }

        ShowOverlay();
    }

    public void ShowOverlay()
    {
        ShowOverlay(centerOnPrimaryScreen: false);
    }

    public void ShowOverlay(bool centerOnPrimaryScreen)
    {
        EnsureOverlayWindow();
        if (centerOnPrimaryScreen)
        {
            _overlayWindow!.CenterOnPrimaryScreen();
        }
        else
        {
            _overlayWindow!.EnsureValidPlacement();
        }

        if (_overlayWindow!.WindowState == WindowState.Minimized)
        {
            _overlayWindow.WindowState = WindowState.Normal;
        }

        _overlayWindow!.Show();
        _overlayWindow.Activate();
        _overlayWindow.Focus();
        _overlayWindow.EnsureTopmost();
    }

    private void EnsureOverlayWindow()
    {
        if (_overlayWindow is not null)
        {
            return;
        }

        _overlayWindow = new UsageOverlayWindow
        {
            DataContext = _viewModel
        };
        _overlayWindow.ApplyUiScalePercent(_settings.UiScalePercent);
        _overlayWindow.ApplyAlwaysOnTop(_settings.AlwaysOnTop);
        _overlayWindow.ApplyStartupPlacement(_settings.OverlayWindowPlacement);
        _overlayWindow.ReloadRequested += (_, _) => _ = ManualRefreshAsync();
        _overlayWindow.SettingsRequested += (_, _) => ShowSettings();
        _overlayWindow.ClaudeAccountsRequested += (_, _) => ShowClaudeAccounts();
        _overlayWindow.ClaudeCliAccountsProvider = GetClaudeCliMenuEntries;
        _overlayWindow.ClaudeCliSwitchRequested += (_, accountId) => _ = SwitchClaudeCliAccountAsync(accountId);
        _overlayWindow.ClaudeCliCardSwitchRequested += (_, displayKey) => SwitchClaudeCliAccountForCard(displayKey);
        _overlayWindow.LogsRequested += (_, _) => ShowLogs();
        _overlayWindow.ExitRequested += (_, _) => Exit();
        _overlayWindow.LocationChanged += OverlayWindowOnLocationChanged;
        _overlayWindow.SizeChanged += OverlayWindowOnSizeChanged;
        _overlayWindow.IsVisibleChanged += OverlayWindowOnIsVisibleChanged;
        _overlayWindow.Closed += OverlayWindowOnClosed;
    }

    private void OverlayWindowOnLocationChanged(object? sender, EventArgs e)
    {
        QueueOverlayWindowPlacementSave();
    }

    private void OverlayWindowOnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueOverlayWindowPlacementSave();
    }

    private void OverlayWindowOnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            SaveOverlayWindowPlacement();
        }
    }

    private void OverlayWindowOnClosed(object? sender, EventArgs e)
    {
        if (sender is UsageOverlayWindow window)
        {
            SaveOverlayWindowPlacement(window);
            window.LocationChanged -= OverlayWindowOnLocationChanged;
            window.SizeChanged -= OverlayWindowOnSizeChanged;
            window.IsVisibleChanged -= OverlayWindowOnIsVisibleChanged;
            window.Closed -= OverlayWindowOnClosed;
        }

        _overlayWindow = null;
    }

    private void QueueOverlayWindowPlacementSave()
    {
        if (_disposed || _overlayWindow is null)
        {
            return;
        }

        if (_suspendOverlayPlacementSave)
        {
            return;
        }

        _windowPlacementSaveTimer.Stop();
        _windowPlacementSaveTimer.Start();
    }

    private void WindowPlacementSaveTimerOnTick(object? sender, EventArgs e)
    {
        _windowPlacementSaveTimer.Stop();
        SaveOverlayWindowPlacement();
    }

    private void SaveOverlayWindowPlacement()
    {
        if (_suspendOverlayPlacementSave)
        {
            return;
        }

        if (_overlayWindow is not null)
        {
            SaveOverlayWindowPlacement(_overlayWindow);
        }
    }

    // Accounts are owned by the accounts dialog and by the refresh loop (which keeps the
    // ~/.claude slot identity current), never by this long-lived cached copy. Re-read them
    // before saving or an unrelated write like a window move would roll them back, and the
    // cards would go back to naming accounts by whichever login the app last happened to see.
    private void SaveSettingsPreservingAccounts()
    {
        _settingsService.SavePreservingAccounts(_settings);
    }

    private void SaveOverlayWindowPlacement(UsageOverlayWindow window)
    {
        if (_suspendOverlayPlacementSave)
        {
            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            return;
        }

        try
        {
            _settings.OverlayWindowPlacement = window.GetCurrentPlacement();
            SaveSettingsPreservingAccounts();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logService.Warning("Settings", $"Could not save window placement: {ex.Message}");
        }
    }

    private async Task ManualRefreshAsync()
    {
        await RefreshUsageAsync(force: true, resetBackoff: true);
        RestartRefreshTimer();
    }

    private void RefreshTimerOnTick(object? sender, EventArgs e)
    {
        _ = RefreshUsageAsync(force: false);
    }

    private void RelativeTimeTimerOnTick(object? sender, EventArgs e)
    {
        _viewModel.RefreshRelativeTimes();
    }

    private void ConfigureRefreshTimer()
    {
        _refreshTimer.Stop();
        _refreshTimer.Interval = TimeSpan.FromMinutes(_settings.UpdateIntervalMinutes);
        _refreshTimer.Start();
    }

    private void RestartRefreshTimer()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    // Opens the Claude Accounts dialog directly (no detour through Settings) so switching the
    // account the claude CLI / Claude Code uses is two clicks. The dialog saves account changes and
    // CLI switches itself; the app keeps monitoring every account either way.
    private void ShowClaudeAccounts()
    {
        if (_claudeAccountsWindowOpen)
        {
            return;
        }

        var window = new AnthropicAccountsWindow(_settingsService, _logService);
        if (_overlayWindow?.IsVisible == true)
        {
            window.Owner = _overlayWindow;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        // Like Settings: drop always-on-top so the login window the dialog may open isn't hidden.
        _overlayWindow?.ApplyAlwaysOnTop(false);
        _claudeAccountsWindowOpen = true;
        try
        {
            window.ShowDialog();
        }
        finally
        {
            _claudeAccountsWindowOpen = false;
            _overlayWindow?.ApplyAlwaysOnTop(_settings.AlwaysOnTop);
        }

        if (window.RefreshRequested)
        {
            _settings = _settingsService.Load();
            _ = ManualRefreshAsync();
        }
    }

    private IReadOnlyList<ClaudeCliMenuEntry> GetClaudeCliMenuEntries()
    {
        return ClaudeCliMenuEntry.Build(
            _settingsService.Load().GetAccounts(KnownProviders.Anthropic),
            _usageAggregatorService.GetClaudeCliSlotAccountUuid());
    }

    private void RebuildTrayClaudeCliMenu(WinForms.ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();
        var entries = GetClaudeCliMenuEntries();
        foreach (var entry in entries)
        {
            var accountId = entry.AccountId;
            var item = new WinForms.ToolStripMenuItem(entry.Label.Replace("&", "&&")) { Checked = entry.IsActive };
            item.Click += (_, _) => Dispatch(() => _ = SwitchClaudeCliAccountAsync(accountId));
            parent.DropDownItems.Add(item);
        }

        if (entries.Count == 0)
        {
            parent.DropDownItems.Add(new WinForms.ToolStripMenuItem("No saved Claude accounts") { Enabled = false });
        }

        parent.DropDownItems.Add(new WinForms.ToolStripSeparator());
        parent.DropDownItems.Add("Manage accounts...", null, (_, _) => Dispatch(ShowClaudeAccounts));
    }

    // A click on a Claude card's account name: resolve the card's DisplayKey to its saved account.
    private void SwitchClaudeCliAccountForCard(string displayKey)
    {
        var account = _settingsService.Load().GetAccounts(KnownProviders.Anthropic)
            .FirstOrDefault(candidate => !candidate.IsDefault &&
                string.Equals(candidate.DisplayKey, displayKey, StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            _notifyIcon.ShowBalloonTip(
                6000,
                "Claude CLI account not switched",
                "This card is not a saved Claude account. Add it under 'Claude CLI account' > 'Manage accounts...' to switch to it with a double-click.",
                WinForms.ToolTipIcon.Info);
            return;
        }

        _ = SwitchClaudeCliAccountAsync(account.Id);
    }

    // One-click switch from the overlay/tray menus. Same service, checks and backups as the
    // "Switch CLI to this" button in the Claude Accounts dialog; only the CLI login changes,
    // every account stays monitored.
    private async Task SwitchClaudeCliAccountAsync(string accountId)
    {
        if (_claudeSwitchInProgress || _claudeAccountsWindowOpen)
        {
            return;
        }

        var account = _settingsService.Load().GetAccounts(KnownProviders.Anthropic)
            .FirstOrDefault(candidate => !candidate.IsDefault && candidate.Id == accountId);
        if (account is null)
        {
            return;
        }

        _claudeSwitchInProgress = true;
        try
        {
            _claudeSwitchService ??= new ClaudeAccountSwitchService(
                _settingsService,
                _logService,
                new AnthropicAccountManagerService(_settingsService, _logService));

            ClaudeAccountSwitchService.SwitchResult result;
            try
            {
                result = await _claudeSwitchService.SwitchToAsync(account, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logService.Error("Anthropic", $"Switching the Claude CLI account to '{account.Label}' failed: {ex}");
                result = new ClaudeAccountSwitchService.SwitchResult(false, $"Could not switch to '{account.Label}': {ex.Message}");
            }

            if (_disposed)
            {
                return;
            }

            if (!result.Succeeded)
            {
                _logService.Warning("Anthropic", result.Message);
                UpdateLogSummary();
            }

            _notifyIcon.ShowBalloonTip(
                6000,
                result.Succeeded ? "Claude CLI account" : "Claude CLI account not switched",
                result.Message,
                result.Succeeded ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);

            if (result.Succeeded && !result.AlreadyActive)
            {
                _settings = _settingsService.Load();
                _ = ManualRefreshAsync();
            }
        }
        finally
        {
            _claudeSwitchInProgress = false;
        }
    }

    private void ShowSettings()
    {
        var previousSettings = _settings.Clone();
        var originalUiScalePercent = _settings.UiScalePercent;
        var originalOverlayPlacement = _overlayWindow?.GetCurrentPlacement() ?? _settings.OverlayWindowPlacement.Clone();
        var settingsWindow = new SettingsWindow(_settings, _settingsService, _logService);

        if (_overlayWindow?.IsVisible == true)
        {
            settingsWindow.Owner = _overlayWindow;
        }
        else
        {
            settingsWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        void SettingsWindowOnUiScalePreviewChanged(object? sender, UiScalePreviewChangedEventArgs e)
        {
            _overlayWindow?.ApplyUiScalePercent(e.UiScalePercent);
        }

        var saved = false;
        BeginOverlayScalePreview();
        settingsWindow.UiScalePreviewChanged += SettingsWindowOnUiScalePreviewChanged;

        // Drop always-on-top while Settings is open so provider setup pages/browsers aren't hidden behind the overlay.
        _overlayWindow?.ApplyAlwaysOnTop(false);

        try
        {
            saved = settingsWindow.ShowDialog() == true;
        }
        finally
        {
            settingsWindow.UiScalePreviewChanged -= SettingsWindowOnUiScalePreviewChanged;

            if (!saved)
            {
                RestoreOverlayScalePreview(originalUiScalePercent, originalOverlayPlacement);
                EndOverlayScalePreview();
            }

            // Restore always-on-top to the current setting (still the original here; the saved path re-applies any change).
            _overlayWindow?.ApplyAlwaysOnTop(_settings.AlwaysOnTop);
        }

        if (!saved)
        {
            if (settingsWindow.AccountsRefreshRequested)
            {
                // Account changes and CLI switches are saved directly by the accounts
                // dialog, so honor them even when the Settings dialog is cancelled.
                _settings = _settingsService.Load();
                _ = ManualRefreshAsync();
            }

            return;
        }

        _settings = settingsWindow.Settings;
        _viewModel.SetHighlightActiveClaudeAccount(_settings.HighlightActiveClaudeAccount);
        _overlayWindow?.ApplyUiScalePercent(_settings.UiScalePercent);
        _overlayWindow?.ApplyAlwaysOnTop(_settings.AlwaysOnTop);
        if (_overlayWindow is not null)
        {
            _settings.OverlayWindowPlacement = _overlayWindow.GetCurrentPlacement();
        }

        var nonScaleSettingsChanged = HasNonScaleSettingsChanged(previousSettings, _settings) ||
            settingsWindow.AccountsRefreshRequested;
        EndOverlayScalePreview();
        SaveSettingsPreservingAccounts();

        if (nonScaleSettingsChanged)
        {
            ApplyAutoRunSetting();
            EnsureClaudeStatusExporterIfEnabled();
            ConfigureRefreshTimer();
            _viewModel.SetAutoRefreshInterval(_settings.UpdateIntervalMinutes);
        }

        _logService.Info("Settings", "Settings saved.");
        UpdateLogSummary();

        if (nonScaleSettingsChanged)
        {
            _ = ManualRefreshAsync();
        }
    }

    private void BeginOverlayScalePreview()
    {
        _windowPlacementSaveTimer.Stop();
        _suspendOverlayPlacementSave = true;
    }

    private void EndOverlayScalePreview()
    {
        _suspendOverlayPlacementSave = false;
    }

    private void RestoreOverlayScalePreview(int uiScalePercent, OverlayWindowPlacement placement)
    {
        if (_overlayWindow is null)
        {
            return;
        }

        _overlayWindow.ApplyUiScalePercent(uiScalePercent);
        _overlayWindow.ApplyStartupPlacement(placement);
    }

    private static bool HasNonScaleSettingsChanged(AppSettings previousSettings, AppSettings nextSettings)
    {
        return previousSettings.UpdateIntervalMinutes != nextSettings.UpdateIntervalMinutes ||
               previousSettings.ClaudeStatusExporterEnabled != nextSettings.ClaudeStatusExporterEnabled ||
               previousSettings.AutoRunAtLoginEnabled != nextSettings.AutoRunAtLoginEnabled ||
               !EnabledProvidersEqual(previousSettings.EnabledProviders, nextSettings.EnabledProviders) ||
               !ProviderAccountsEqual(previousSettings.ProviderAccounts, nextSettings.ProviderAccounts) ||
               previousSettings.OpenAiUseSavedAccounts != nextSettings.OpenAiUseSavedAccounts ||
               !string.Equals(previousSettings.CursorUsageMode, nextSettings.CursorUsageMode, StringComparison.Ordinal) ||
               !string.Equals(previousSettings.CursorApiKey, nextSettings.CursorApiKey, StringComparison.Ordinal) ||
               Math.Abs(previousSettings.CursorIncludedBudgetDollars - nextSettings.CursorIncludedBudgetDollars) > 0.001 ||
               !string.Equals(
                   previousSettings.CursorDashboardCookieHeaderProtected,
                   nextSettings.CursorDashboardCookieHeaderProtected,
                   StringComparison.Ordinal) ||
               previousSettings.CursorDashboardCookiesCapturedAt != nextSettings.CursorDashboardCookiesCapturedAt;
    }

    private static bool ProviderAccountsEqual(
        IReadOnlyList<ProviderAccount> previousAccounts,
        IReadOnlyList<ProviderAccount> nextAccounts)
    {
        if (previousAccounts.Count != nextAccounts.Count)
        {
            return false;
        }

        static string Describe(ProviderAccount account) =>
            $"{account.Id}|{account.ProviderName}|{account.Label}|{account.Enabled}|{account.IsDefault}|{account.ConfigDir}|{account.AccountUuid}";

        var previousKeys = previousAccounts.Select(Describe).OrderBy(key => key, StringComparer.OrdinalIgnoreCase);
        var nextKeys = nextAccounts.Select(Describe).OrderBy(key => key, StringComparer.OrdinalIgnoreCase);
        return previousKeys.SequenceEqual(nextKeys, StringComparer.OrdinalIgnoreCase);
    }

    private static bool EnabledProvidersEqual(
        IReadOnlyDictionary<string, bool> previousProviders,
        IReadOnlyDictionary<string, bool> nextProviders)
    {
        var providerNames = previousProviders.Keys
            .Concat(nextProviders.Keys)
            .Where(providerName => !string.IsNullOrWhiteSpace(providerName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var providerName in providerNames)
        {
            previousProviders.TryGetValue(providerName, out var previousEnabled);
            nextProviders.TryGetValue(providerName, out var nextEnabled);

            if (previousEnabled != nextEnabled)
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyAutoRunSetting()
    {
        try
        {
            AutoRunService.SetEnabled(_settings.AutoRunAtLoginEnabled);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _logService.Warning("Settings", $"Could not update auto-run setting: {ex.Message}");
        }
    }

    private void EnsureClaudeStatusExporterIfEnabled()
    {
        if (!_settings.IsProviderEnabled(KnownProviders.Anthropic) || !_settings.ClaudeStatusExporterEnabled)
        {
            return;
        }

        try
        {
            _claudeStatusExporterService.EnsureInstalled();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            _logService.Warning("Anthropic", $"Could not install Claude status exporter: {ex.Message}");
        }
    }

    private async Task RefreshUsageAsync(bool force, bool resetBackoff = false)
    {
        if (_disposed)
        {
            return;
        }

        if (force && _refreshCts is not null)
        {
            _suppressNextCancellationLog = true;
            _refreshCts.Cancel();
        }

        var lockAcquired = force
            ? await WaitForRefreshLockAsync()
            : await _refreshSemaphore.WaitAsync(0);

        if (!lockAcquired)
        {
            return;
        }

        using var refreshCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _refreshCts = refreshCts;

        try
        {
            if (resetBackoff)
            {
                _usageAggregatorService.ResetBackoff();
            }

            _viewModel.SetChecking(_usageAggregatorService.ProviderNames);
            await foreach (var provider in _usageAggregatorService.CollectIncrementalAsync(
                forceRefresh: force,
                cancellationToken: refreshCts.Token))
            {
                if (_disposed)
                {
                    return;
                }

                _viewModel.SetActiveClaudeCliKey(_usageAggregatorService.ActiveClaudeCliDisplayKey);
                _viewModel.ApplyProvider(provider);
                UpdateLogSummary();
            }

            _viewModel.SetActiveClaudeCliKey(_usageAggregatorService.ActiveClaudeCliDisplayKey);
            _viewModel.SetSnapshotMetadata(DateTimeOffset.Now);
            UpdateLogSummary();
        }
        catch (OperationCanceledException ex)
        {
            if (!_disposed && !_suppressNextCancellationLog)
            {
                _logService.Warning("Refresh", $"Usage collection timed out or was canceled: {ex.Message}");
                _viewModel.ClearChecking();
                _viewModel.SetError("Usage collection timed out. Details were added to the log.");
                UpdateLogSummary();
            }

            _suppressNextCancellationLog = false;
        }
        catch (Exception ex)
        {
            _logService.Error("Refresh", $"{ex.GetType().Name}: {ex.Message}");
            _viewModel.ClearChecking();
            _viewModel.SetError("Usage collection failed. Details were added to the log.");
            UpdateLogSummary();
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, refreshCts))
            {
                _refreshCts = null;
            }

            _viewModel.RefreshRelativeTimes();
            _refreshSemaphore.Release();
        }
    }

    private async Task<bool> WaitForRefreshLockAsync()
    {
        try
        {
            await _refreshSemaphore.WaitAsync();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ShowLogs()
    {
        if (_logWindow is null)
        {
            _logWindow = new LogWindow(_logService);
            if (_overlayWindow?.IsVisible == true)
            {
                _logWindow.Owner = _overlayWindow;
            }

            _logWindow.LogsCleared += (_, _) => UpdateLogSummary();
            _logWindow.Closed += (_, _) =>
            {
                _logWindow = null;
                UpdateLogSummary();
            };
        }

        _logWindow.Show();
        _logWindow.Activate();
        UpdateLogSummary();
    }

    private void ShowCursorDashboardLogin()
    {
        if (_cursorDashboardLoginWindow is null)
        {
            _cursorDashboardLoginWindow = new CursorDashboardLoginWindow(_settingsService, _logService);
            if (_overlayWindow?.IsVisible == true)
            {
                _cursorDashboardLoginWindow.Owner = _overlayWindow;
            }

            _cursorDashboardLoginWindow.Closed += (_, _) =>
            {
                _cursorDashboardLoginWindow = null;
                _settings = _settingsService.Load();
                UpdateLogSummary();
                _ = ManualRefreshAsync();
            };
        }

        _cursorDashboardLoginWindow.Show();
        _cursorDashboardLoginWindow.Activate();
    }

    private void UpdateLogSummary()
    {
        _viewModel.SetLogSummary(_logService.RecentErrorCount);
    }

    private void Exit()
    {
        _cursorDashboardLoginWindow?.Close();
        _logWindow?.Close();
        _overlayWindow?.Close();
        Dispose();
        WpfApplication.Current.Shutdown();
    }
}
