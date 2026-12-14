using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIUsageMonitor.Models;
using AIUsageMonitor.ViewModels;
using AIUsageMonitor.Views;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace AIUsageMonitor.Services;

internal static class ScreenshotService
{
    public static void SaveOverlayScreenshot(string outputPath, double? requestedWidth = null,
        double? requestedHeight = null, bool showClaudeMenu = false)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        var viewModel = new UsageOverlayViewModel();
        var snapshot = RebaseSnapshot(new UsageDataService().Load(), DateTimeOffset.Now);
        static bool IsClaudeAccount(ProviderUsage provider) =>
            provider.Name.StartsWith(KnownProviders.Anthropic + " - ", StringComparison.Ordinal);

        if (showClaudeMenu)
        {
            // Keep the account titles visible above the menu, with one card per demo login.
            snapshot.Providers.RemoveAll(provider => !IsClaudeAccount(provider));
            foreach (var provider in snapshot.Providers)
            {
                provider.Windows.RemoveAll(row => !string.IsNullOrEmpty(row.DisplayGroupName));
            }
        }

        viewModel.ApplySnapshot(snapshot);
        ApplyCheckingState(viewModel, snapshot);
        // Show the "Claude Code active" marker on the first fake Claude account.
        var activeKey = snapshot.Providers.FirstOrDefault(IsClaudeAccount)?.Name ?? string.Empty;
        viewModel.SetActiveClaudeCliKey(activeKey);

        var window = new UsageOverlayWindow
        {
            DataContext = viewModel,
            Left = 0,
            Top = 0,
            ShowInTaskbar = false,
            Topmost = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        if (requestedWidth is > 0)
        {
            window.Width = requestedWidth.Value;
        }

        if (requestedHeight is > 0)
        {
            window.Height = requestedHeight.Value;
        }

        window.ApplyUiScalePercent(AppSettings.DefaultUiScalePercent);

        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
            var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            if (showClaudeMenu)
            {
                window.ClaudeCliAccountsProvider = () => snapshot.Providers
                    .Select(p => new ClaudeCliMenuEntry(p.Name, p.AccountLabel, p.Name == activeKey)).ToArray();
                RenderClaudeMenu(window, bitmap);
            }

            SaveBitmap(bitmap, fullPath, outputDirectory);
        }
        finally
        {
            window.Close();
        }
    }

    private static void RenderClaudeMenu(UsageOverlayWindow window, RenderTargetBitmap bitmap)
    {
        // WPF popups are separate visuals. Lay out the real menus offscreen using the fake accounts.
        var menu = window.WindowRoot.ContextMenu;
        var accounts = window.ClaudeCliAccountMenu;
        accounts.RaiseEvent(new RoutedEventArgs(WpfMenuItem.SubmenuOpenedEvent));
        var available = new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity);
        menu.Measure(available);
        var popup = (Popup)accounts.Template.FindName("PART_Popup", accounts);
        var submenu = popup.Child;
        submenu.Measure(available);

        var x = Math.Round((bitmap.Width - menu.DesiredSize.Width - submenu.DesiredSize.Width) / 2);
        var y = Math.Round(bitmap.Height - menu.DesiredSize.Height - 110);
        menu.Arrange(new Rect(new System.Windows.Point(x, y), menu.DesiredSize));
        var row = accounts.TranslatePoint(new System.Windows.Point(), menu);
        var origin = new System.Windows.Point(x + menu.RenderSize.Width - 3, y + Math.Round(row.Y) - 1);
        submenu.Arrange(new Rect(origin, submenu.DesiredSize));
        bitmap.Render(menu);
        bitmap.Render(submenu);
    }

    public static void SaveSettingsScreenshot(string outputPath, double? requestedWidth = null, double? requestedHeight = null)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        // Render the dialog from DEFAULT settings (fake), never the user's real monitor.settings.json.
        var window = new SettingsWindow(new AppSettings(), new AppSettingsService(), new AppLogService())
        {
            Left = 0,
            Top = 0,
            ShowInTaskbar = false,
            Topmost = false,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = requestedWidth is > 0 ? requestedWidth.Value : 540
        };

        if (requestedHeight is > 0)
        {
            window.Height = requestedHeight.Value;
        }
        else
        {
            // Grow to fit every option so the dialog reads as fully expanded with no scrollbar.
            window.SizeToContent = SizeToContent.Height;
        }

        // Show the default (unchecked) auto-run state rather than this machine's real registry setting.
        window.AutoRunAtLoginCheckBox.IsChecked = false;

        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
            var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);

            SaveBitmap(bitmap, fullPath, outputDirectory);
        }
        finally
        {
            window.Close();
        }
    }

    public static void SaveAccountsScreenshot(string outputPath, double? requestedWidth = null, double? requestedHeight = null)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        // Render from FAKE demo accounts in a temp settings dir, never the user's real
        // settings, ~/.claude, or the network.
        var tempDirectory = Path.Combine(Path.GetTempPath(), "AIUsageMonitor.Screenshot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var settingsService = new AppSettingsService(tempDirectory);
        var settings = new AppSettings();
        settings.ProviderAccounts.Add(new ProviderAccount
        {
            Id = ProviderAccount.DefaultAnthropicAccountId,
            ProviderName = KnownProviders.Anthropic,
            Label = ProviderAccount.DefaultAccountLabel,
            IsDefault = true,
            AccountUuid = "demo-uuid-work",
            Email = "work@example.com"
        });
        settings.ProviderAccounts.Add(new ProviderAccount
        {
            Id = "anthropic-work-demo",
            ProviderName = KnownProviders.Anthropic,
            Label = "Work",
            ConfigDir = @"C:\demo\accounts\anthropic\work",
            AccountUuid = "demo-uuid-work",
            Email = "work@example.com"
        });
        settings.ProviderAccounts.Add(new ProviderAccount
        {
            Id = "anthropic-seth-demo",
            ProviderName = KnownProviders.Anthropic,
            Label = "Seth",
            ConfigDir = @"C:\demo\accounts\anthropic\seth",
            AccountUuid = "demo-uuid-seth",
            Email = "seth@example.com",
            ClaudeBilling = new ClaudeBillingConnection
            {
                Id = "11111111111111111111111111111111", AccountUuid = "demo-uuid-seth",
                State = ClaudeBillingConnectionState.Connected, Message = "Connected: $113.85 credits"
            }
        });
        settingsService.Save(settings);

        var window = new AnthropicAccountsWindow(settingsService, new AppLogService(tempDirectory), screenshotMode: true)
        {
            Left = 0,
            Top = 0,
            ShowInTaskbar = false,
            Topmost = false,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = requestedWidth is > 0 ? requestedWidth.Value : 560
        };

        if (requestedHeight is > 0)
        {
            window.Height = requestedHeight.Value;
        }
        else
        {
            window.SizeToContent = SizeToContent.Height;
        }

        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
            var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);

            SaveBitmap(bitmap, fullPath, outputDirectory);
        }
        finally
        {
            window.Close();
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public static void SaveOpenAiAccountsScreenshot(string outputPath, double? requestedWidth = null, double? requestedHeight = null)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullPath);
        if (outputDirectory is not null) Directory.CreateDirectory(outputDirectory);
        var tempDirectory = Path.Combine(Path.GetTempPath(), "AIUsageMonitor.OpenAiScreenshot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var settings = new AppSettings { OpenAiUseSavedAccounts = true };
        foreach (var label in new[] { "Seth", "Work" })
            settings.ProviderAccounts.Add(new ProviderAccount { Id = "openai-demo-" + label, ProviderName = KnownProviders.OpenAI, Label = label, Email = label.ToLowerInvariant() + "@example.com", ConfigDir = Path.Combine(tempDirectory, label) });
        var service = new AppSettingsService(tempDirectory);
        service.Save(settings);
        var window = new OpenAiAccountsWindow(service)
        {
            Left = 0, Top = 0, Topmost = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual,
            Width = requestedWidth ?? 620, Height = requestedHeight ?? 540
        };
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            SaveBitmap(bitmap, fullPath, outputDirectory);
        }
        finally { window.Close(); Directory.Delete(tempDirectory, recursive: true); }
    }

    private static void SaveBitmap(BitmapSource bitmap, string fullPath, string? outputDirectory)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        var tempPath = Path.Combine(
            outputDirectory ?? Environment.CurrentDirectory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = File.Create(tempPath))
            {
                encoder.Save(stream);
            }

            File.Move(tempPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static UsageSnapshot RebaseSnapshot(UsageSnapshot snapshot, DateTimeOffset generatedAt)
    {
        var originalGeneratedAt = snapshot.GeneratedAt == default ? generatedAt : snapshot.GeneratedAt;

        return new UsageSnapshot
        {
            GeneratedAt = generatedAt,
            Source = snapshot.Source,
            Providers = snapshot.Providers
                .Select(provider => new ProviderUsage
                {
                    Name = provider.Name,
                    SourceProviderName = provider.SourceProviderName,
                    AccountLabel = provider.AccountLabel,
                    PlanName = provider.PlanName,
                    Source = provider.Source,
                    StatusMessage = provider.StatusMessage,
                    IsUnavailable = provider.IsUnavailable,
                    LastCheckedAt = RebaseTime(provider.LastCheckedAt, originalGeneratedAt, generatedAt),
                    Windows = provider.Windows
                        .Select(window => new UsageWindow
                        {
                            Title = window.Title,
                            DisplayGroupName = window.DisplayGroupName,
                            Limit = window.Limit,
                            Used = window.Used,
                            Remaining = window.Remaining,
                            RemainingText = window.RemainingText,
                            ResetAt = RebaseTime(window.ResetAt, originalGeneratedAt, generatedAt),
                            Detail = window.Detail,
                            HideReset = window.HideReset,
                            IsBalance = window.IsBalance,
                            IsInactive = window.IsInactive
                        })
                        .ToList()
                })
                .ToList()
        };
    }

    private static DateTimeOffset? RebaseTime(
        DateTimeOffset? value,
        DateTimeOffset originalGeneratedAt,
        DateTimeOffset generatedAt)
    {
        return value is { } timestamp
            ? generatedAt + (timestamp - originalGeneratedAt)
            : null;
    }

    private static void ApplyCheckingState(UsageOverlayViewModel viewModel, UsageSnapshot snapshot)
    {
        foreach (var provider in snapshot.Providers.Where(IsCheckingProvider))
        {
            foreach (var card in viewModel.Providers.Where(candidate =>
                string.Equals(candidate.SourceProviderName, provider.Name, StringComparison.OrdinalIgnoreCase)))
            {
                card.SetChecking(true);
            }
        }
    }

    private static bool IsCheckingProvider(ProviderUsage provider)
    {
        return provider.IsUnavailable &&
               provider.StatusMessage.Contains("checking", StringComparison.OrdinalIgnoreCase);
    }
}
