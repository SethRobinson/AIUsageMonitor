using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using AIUsageMonitor.Collectors;
using AIUsageMonitor.Models;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Tests;

[TestClass]
public sealed class MultiAccountAggregationTests
{
    [TestMethod]
    public void LegacySetupWithoutSavedAccountsStillMonitorsDefault()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(_ => { });

        CollectionAssert.Contains(context.Aggregator.ProviderNames.ToList(), KnownProviders.Anthropic);
    }

    [TestMethod]
    public void UnrelatedCliLoginDoesNotAddAThirdAccount()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-other"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
                var personal = CreateManagedAccount("personal", "Personal");
                personal.AccountUuid = "uuid-personal";
                settings.ProviderAccounts.Add(personal);
            },
            home => WriteSlotLogin(home, "uuid-other", "other@example.com"));

        var anthropicNames = context.Aggregator.ProviderNames
            .Where(name => name == KnownProviders.Anthropic || name.StartsWith("Anthropic - ", StringComparison.Ordinal))
            .ToList();

        CollectionAssert.AreEquivalent(new[] { "Anthropic - Work", "Anthropic - Personal" }, anthropicNames);
    }

    [TestMethod]
    public void DisabledSavedAccountIsNotReenabledByMatchingCliLogin()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                work.Enabled = false;
                settings.ProviderAccounts.Add(work);
            },
            home => WriteSlotLogin(home, "uuid-work", "work@example.com"));

        var providerNames = context.Aggregator.ProviderNames.ToList();
        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic);
        CollectionAssert.DoesNotContain(providerNames, "Anthropic - Work");
    }

    [TestMethod]
    public void ProviderNamesIncludeEachEnabledAnthropicAccount()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(settings =>
        {
            settings.ProviderAccounts.Add(CreateManagedAccount("work", "Work"));
        });

        var providerNames = context.Aggregator.ProviderNames;

        CollectionAssert.DoesNotContain(providerNames.ToList(), KnownProviders.Anthropic);
        CollectionAssert.Contains(providerNames.ToList(), "Anthropic - Work");
    }

    [TestMethod]
    public void DisabledManagedAccountIsExcludedFromProviderNames()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(settings =>
        {
            var account = CreateManagedAccount("work", "Work");
            account.Enabled = false;
            settings.ProviderAccounts.Add(account);
        });

        var providerNames = context.Aggregator.ProviderNames.ToList();

        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic,
            "disabling a saved account must not enable the implicit shared login");
        CollectionAssert.DoesNotContain(providerNames, "Anthropic - Work");
    }

    [TestMethod]
    public void DisablingBaseProviderRemovesAllAccountKeys()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(settings =>
        {
            settings.ProviderAccounts.Add(CreateManagedAccount("work", "Work"));
            settings.SetProviderEnabled(KnownProviders.Anthropic, false);
        });

        var providerNames = context.Aggregator.ProviderNames.ToList();

        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic);
        CollectionAssert.DoesNotContain(providerNames, "Anthropic - Work");
    }

    [TestMethod]
    public void ActiveManagedAccountTakesOverTheSlotCardAndIsNotDuplicated()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
            },
            home => WriteSlotLogin(home, "uuid-work", "work@example.com"));

        var providerNames = context.Aggregator.ProviderNames.ToList();

        Assert.AreEqual(1, providerNames.Count(name =>
            string.Equals(name, "Anthropic - Work", StringComparison.OrdinalIgnoreCase)),
            "the active managed account must appear exactly once (via the ~/.claude slot)");
        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic);
    }

    [TestMethod]
    public void SlotLoginChangedOutsideTheAppRekeysCardsInsteadOfDuplicatingThem()
    {
        // Settings still say the slot holds Work (the last value the app saw) while the
        // user has since logged ~/.claude into Personal from the VS Code extension.
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
                var personal = CreateManagedAccount("personal", "Personal");
                personal.AccountUuid = "uuid-personal";
                settings.ProviderAccounts.Add(personal);
            },
            home => WriteSlotLogin(home, "uuid-personal", "personal@example.com"));

        var providerNames = context.Aggregator.ProviderNames.ToList();

        Assert.AreEqual(1, providerNames.Count(name => name == "Anthropic - Personal"),
            "the account now in the slot owns the slot card");
        Assert.AreEqual(1, providerNames.Count(name => name == "Anthropic - Work"),
            "the account that moved out of the slot must still be collected from its own dir");
        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic);
    }

    [DataTestMethod]
    [DataRow("uuid-work", "Anthropic - Work")]
    [DataRow("uuid-personal", "Anthropic - Personal")]
    [DataRow("uuid-other", "")]
    public void ActiveClaudeCliCardFollowsTheLiveSlotLogin(string slotUuid, string expectedKey)
    {
        // Settings still remember Work in the slot; only the live login decides which card is marked.
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
                var personal = CreateManagedAccount("personal", "Personal");
                personal.AccountUuid = "uuid-personal";
                settings.ProviderAccounts.Add(personal);
            },
            home => WriteSlotLogin(home, slotUuid, $"{slotUuid}@example.com"));

        Assert.AreEqual(expectedKey, context.Aggregator.ResolveActiveClaudeCliDisplayKey());
    }

    [TestMethod]
    public void ClaudeCliQuickSwitchMenuListsSavedAccountsAndChecksTheLiveOne()
    {
        var work = CreateManagedAccount("work", "Work");
        work.AccountUuid = "uuid-work";
        var personal = CreateManagedAccount("personal", "  Personal  ");
        personal.AccountUuid = "uuid-personal";
        var accounts = new[] { CreateDefaultAccount("uuid-work"), work, personal };

        var entries = ClaudeCliMenuEntry.Build(accounts, "UUID-PERSONAL");

        CollectionAssert.AreEqual(new[] { "Work", "Personal" }, entries.Select(entry => entry.Label).ToList(),
            "the hidden ~/.claude default entry is never a switch target");
        Assert.IsFalse(entries.Single(entry => entry.AccountId == work.Id).IsActive,
            "the stale stored default uuid must not decide the check mark");
        Assert.IsTrue(entries.Single(entry => entry.AccountId == personal.Id).IsActive);
        Assert.IsTrue(ClaudeCliMenuEntry.Build(accounts, string.Empty).All(entry => !entry.IsActive),
            "a logged-out CLI checks nothing");
    }

    [TestMethod]
    public void UnknownLiveIdentityDoesNotMarkThePreviousAccountFromSettings()
    {
        // The CLI token just changed and its identity is not known yet (no cached oauthAccount
        // block, no verified profile). Settings still remember Work in the slot; Work must not be
        // marked, matching the quick-switch menu, which shows no check mark in this state.
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
            },
            home =>
            {
                WriteSlotLogin(home, "uuid-new", "new@example.com");
                File.Delete(Path.Combine(home, ".claude.json"));
            });

        Assert.AreEqual(string.Empty, context.Aggregator.GetClaudeCliSlotAccountUuid(), "precondition: identity unknown");
        Assert.AreEqual(string.Empty, context.Aggregator.ResolveActiveClaudeCliDisplayKey());
    }

    [TestMethod]
    public void NoClaudeCliCardIsMarkedWhenTheSlotIsLoggedOut()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(settings =>
        {
            settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
            var work = CreateManagedAccount("work", "Work");
            work.AccountUuid = "uuid-work";
            settings.ProviderAccounts.Add(work);
        });

        Assert.AreEqual(string.Empty, context.Aggregator.ResolveActiveClaudeCliDisplayKey());
    }

    [TestMethod]
    public void LegacyDefaultSlotCardIsMarkedWhenLoggedIn()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            _ => { },
            home => WriteSlotLogin(home, "uuid-me", "me@example.com"));

        Assert.AreEqual(KnownProviders.Anthropic, context.Aggregator.ResolveActiveClaudeCliDisplayKey());
    }

    [TestMethod]
    [DataRow("Anthropic")]
    [DataRow("Anthropic - Work")]
    public void SingleClaudeLoginHasNoBorderEvenWithGroupedCardsAndApiCredits(string key)
    {
        var viewModel = new UsageOverlayViewModel();
        var login = BuildUsage(key, 25);
        login.Windows.Add(new UsageWindow { Title = "Fable", DisplayGroupName = "Fable", Limit = 100, Used = 10 });
        viewModel.SetActiveClaudeCliKey(key);
        viewModel.ApplySnapshot(new UsageSnapshot
        {
            Providers = [login, BuildUsage(KnownProviders.AnthropicApiCredits, 10), BuildUsage(KnownProviders.OpenAI, 20)]
        });

        Assert.AreEqual(2, viewModel.Providers.Count(card => card.IsActiveCliAccount));
        Assert.IsFalse(viewModel.Providers.Any(card => card.ShowActiveCliBorder));
    }

    [TestMethod]
    public void ClaudeBorderRespondsToPreferencesAndAccountChangesWithoutLosingActiveIdentity()
    {
        const string work = "Anthropic - Work";
        const string personal = "Anthropic - Personal";
        var viewModel = new UsageOverlayViewModel();
        viewModel.ApplyProvider(BuildUsage(work, 10));
        viewModel.SetActiveClaudeCliKey(work);
        var workCard = viewModel.Providers.Single();
        Assert.IsFalse(workCard.ShowActiveCliBorder);

        viewModel.ApplyProvider(BuildUsage(personal, 20));
        Assert.IsTrue(workCard.ShowActiveCliBorder, "The existing card should update when a second account appears.");
        viewModel.SetHighlightActiveClaudeAccount(false);
        Assert.IsFalse(workCard.ShowActiveCliBorder);
        Assert.IsTrue(workCard.IsActiveCliAccount);

        viewModel.SetActiveClaudeCliKey(personal);
        viewModel.ApplyProvider(BuildUsage(personal, 30));
        Assert.IsFalse(viewModel.Providers.Any(card => card.ShowActiveCliBorder));
        viewModel.SetHighlightActiveClaudeAccount(true);
        Assert.AreEqual(personal, viewModel.Providers.Single(card => card.ShowActiveCliBorder).SourceProviderName);

        viewModel.SetChecking([personal]);
        Assert.IsFalse(viewModel.Providers.Single().ShowActiveCliBorder);
        viewModel.SetChecking([work, personal]);
        Assert.AreEqual(personal, viewModel.Providers.Single(card => card.ShowActiveCliBorder).SourceProviderName);
        viewModel.SetActiveClaudeCliKey(string.Empty);
        Assert.IsFalse(viewModel.Providers.Any(card => card.ShowActiveCliBorder));
    }

    [TestMethod]
    public void ActiveClaudeCliMarkFollowsTheAccountAcrossItsGroupedCards()
    {
        var viewModel = new UsageOverlayViewModel();
        viewModel.ApplyProvider(BuildUsage("Anthropic - Work", 10));
        viewModel.ApplyProvider(BuildUsage("Anthropic - Personal", 20));
        viewModel.ApplyProvider(new ProviderUsage
        {
            Name = "Anthropic - Personal",
            SourceProviderName = "Anthropic - Personal",
            Windows =
            [
                new UsageWindow { Title = "5h", Limit = 100, Used = 5, Remaining = 95 },
                new UsageWindow { Title = "Fable", DisplayGroupName = "Fable", Limit = 100, Used = 50, Remaining = 50 }
            ]
        });

        viewModel.SetActiveClaudeCliKey("Anthropic - Personal");
        var personalCards = viewModel.Providers.Where(card => card.SourceProviderName == "Anthropic - Personal").ToList();
        Assert.IsTrue(personalCards.Count >= 2, "the grouped model card must exist for this check");
        Assert.IsTrue(personalCards.All(card => card.IsActiveCliAccount));
        Assert.IsTrue(personalCards.All(card => card.ShowActiveCliBorder));
        Assert.IsFalse(viewModel.Providers.Single(card => card.SourceProviderName == "Anthropic - Work").IsActiveCliAccount);

        // A switch moves the mark; cards rebuilt by the next refresh keep it.
        viewModel.SetActiveClaudeCliKey("Anthropic - Work");
        viewModel.ApplyProvider(BuildUsage("Anthropic - Work", 30));
        Assert.IsTrue(viewModel.Providers.Single(card => card.SourceProviderName == "Anthropic - Work").IsActiveCliAccount);
        Assert.AreEqual("Anthropic - Work", viewModel.Providers.Single(card => card.ShowActiveCliBorder).SourceProviderName);
        Assert.IsTrue(viewModel.Providers.Where(card => card.SourceProviderName == "Anthropic - Personal").All(card => !card.IsActiveCliAccount));
    }

    [TestMethod]
    public void LoggedOutSlotCollectsEveryManagedAccountFromItsOwnDir()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(settings =>
        {
            settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
            var work = CreateManagedAccount("work", "Work");
            work.AccountUuid = "uuid-work";
            settings.ProviderAccounts.Add(work);
        });

        var providerNames = context.Aggregator.ProviderNames.ToList();

        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic);
        Assert.AreEqual(1, providerNames.Count(name => name == "Anthropic - Work"),
            "a stale stored uuid must not hide an account when ~/.claude has no login at all");
    }

    [TestMethod]
    public void ClearedSlotTokensDoNotReplacePersonalCollectorWithSharedSlot()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-personal"));
                var personal = CreateManagedAccount("personal", "Personal");
                personal.AccountUuid = "uuid-personal";
                settings.ProviderAccounts.Add(personal);
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
            },
            home =>
            {
                WriteSlotLogin(home, "uuid-personal", "personal@example.com");
                File.WriteAllText(Path.Combine(home, ".claude", ".credentials.json"),
                    """{"claudeAiOauth":{"accessToken":"","refreshToken":"","expiresAt":0}}""");
            });

        var providerNames = context.Aggregator.ProviderNames.ToList();

        CollectionAssert.DoesNotContain(providerNames, KnownProviders.Anthropic,
            "the empty shared slot must not add an implicit account alongside saved accounts");
        Assert.AreEqual(1, providerNames.Count(name => name == "Anthropic - Personal"));
        Assert.AreEqual(1, providerNames.Count(name => name == "Anthropic - Work"));
    }

    [TestMethod]
    public void EveryAnthropicProviderKeyIsUnique()
    {
        using var context = AggregatorContext.CreateWithDefaultCollectors(
            settings =>
            {
                settings.ProviderAccounts.Add(CreateDefaultAccount("uuid-work"));
                var work = CreateManagedAccount("work", "Work");
                work.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(work);
                // The same login saved twice under two labels still gets two distinct card
                // keys, and one key is never handed to two collectors.
                var duplicate = CreateManagedAccount("work-again", "Work Again");
                duplicate.AccountUuid = "uuid-work";
                settings.ProviderAccounts.Add(duplicate);
            },
            home => WriteSlotLogin(home, "uuid-work", "work@example.com"));

        var providerNames = context.Aggregator.ProviderNames.ToList();

        CollectionAssert.AllItemsAreUnique(providerNames);
    }

    [TestMethod]
    public void RenamedDefaultAccountUsesLabeledDisplayKey()
    {
        var account = ProviderAccount.CreateDefaultAnthropic();

        account.Label = "Personal";
        Assert.AreEqual("Anthropic - Personal", account.DisplayKey);

        account.Label = ProviderAccount.DefaultAccountLabel;
        Assert.AreEqual(KnownProviders.Anthropic, account.DisplayKey);

        account.Label = string.Empty;
        Assert.AreEqual(KnownProviders.Anthropic, account.DisplayKey);
    }

    [TestMethod]
    public async Task FailureBackoffIsIsolatedPerAccount()
    {
        var failing = new AccountScopedUsageCollector(
            new ScriptedCollector("Anthropic", fail: true),
            "Anthropic - Work",
            KnownProviders.Anthropic);
        var healthy = new AccountScopedUsageCollector(
            new ScriptedCollector("Anthropic", fail: false),
            "Anthropic",
            KnownProviders.Anthropic);
        using var context = AggregatorContext.CreateWithCollectors(failing, healthy);

        var firstResults = await CollectAsync(context.Aggregator);
        var secondResults = await CollectAsync(context.Aggregator);

        var failedFirst = firstResults.Single(provider => provider.Name == "Anthropic - Work");
        Assert.IsTrue(failedFirst.IsUnavailable);
        StringAssert.Contains(failedFirst.StatusMessage, "Collection failed");

        var pausedSecond = secondResults.Single(provider => provider.Name == "Anthropic - Work");
        StringAssert.Contains(pausedSecond.StatusMessage, "Collection paused");

        var healthySecond = secondResults.Single(provider => provider.Name == "Anthropic");
        Assert.IsFalse(healthySecond.IsUnavailable, "healthy account must not inherit the failing account's backoff");
    }

    [TestMethod]
    public async Task AccountScopedCollectorStampsNameAndSourceProviderName()
    {
        var collector = new AccountScopedUsageCollector(
            new ScriptedCollector("Anthropic", fail: false),
            "Anthropic - Work",
            KnownProviders.Anthropic);

        var usage = await collector.CollectAsync(CancellationToken.None);

        Assert.AreEqual("Anthropic - Work", usage.Name);
        Assert.AreEqual("Anthropic - Work", usage.SourceProviderName);
        Assert.AreEqual(1, usage.Windows.Count);
    }

    [TestMethod]
    public void CardsForTwoAccountsUpsertIndependently()
    {
        var viewModel = new UsageOverlayViewModel();
        viewModel.SetChecking(["Anthropic", "Anthropic - Work"]);

        viewModel.ApplyProvider(BuildUsage("Anthropic", 10));
        viewModel.ApplyProvider(BuildUsage("Anthropic - Work", 55));
        viewModel.ApplyProvider(BuildUsage("Anthropic - Work", 60));

        Assert.AreEqual(2, viewModel.Providers.Count);
        var defaultCard = viewModel.Providers.Single(card => card.SourceProviderName == "Anthropic");
        var workCard = viewModel.Providers.Single(card => card.SourceProviderName == "Anthropic - Work");
        Assert.IsFalse(defaultCard.IsChecking);
        Assert.IsFalse(workCard.IsChecking);
    }

    [TestMethod]
    public void GroupedWindowsOnManagedAccountKeepAccountSourceKey()
    {
        var viewModel = new UsageOverlayViewModel();
        var usage = BuildUsage("Anthropic - Work", 20);
        usage.Windows.Add(new UsageWindow
        {
            Title = "Sonnet weekly",
            DisplayGroupName = "Sonnet",
            Limit = 100,
            Used = 30,
            Remaining = 70,
            ResetAt = DateTimeOffset.Now.AddDays(3)
        });

        viewModel.ApplyProvider(usage);

        Assert.AreEqual(2, viewModel.Providers.Count);
        Assert.IsTrue(viewModel.Providers.All(card => card.SourceProviderName == "Anthropic - Work"));
        Assert.IsTrue(viewModel.Providers.Any(card => card.ShortName == "Anthropic - Work Sonnet"));

        viewModel.ApplyProvider(BuildUsage("Anthropic - Work", 25));

        Assert.AreEqual(1, viewModel.Providers.Count, "re-applying the account must replace all of its cards");
    }

    private static ProviderAccount CreateDefaultAccount(string accountUuid)
    {
        return new ProviderAccount
        {
            Id = ProviderAccount.DefaultAnthropicAccountId,
            ProviderName = KnownProviders.Anthropic,
            Label = ProviderAccount.DefaultAccountLabel,
            IsDefault = true,
            AccountUuid = accountUuid
        };
    }

    // Writes the two files a real ~/.claude login leaves behind: the token, and the
    // oauthAccount block the CLI caches next to it.
    private static void WriteSlotLogin(string homeDirectory, string accountUuid, string email)
    {
        var claudeDirectory = Path.Combine(homeDirectory, ".claude");
        Directory.CreateDirectory(claudeDirectory);

        var credentials = new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = $"token-{accountUuid}",
                ["refreshToken"] = $"refresh-{accountUuid}",
                ["expiresAt"] = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeMilliseconds()
            }
        };
        File.WriteAllText(Path.Combine(claudeDirectory, ".credentials.json"), credentials.ToJsonString());

        var claudeJson = new JsonObject
        {
            ["oauthAccount"] = new JsonObject
            {
                ["accountUuid"] = accountUuid,
                ["emailAddress"] = email
            }
        };
        File.WriteAllText(Path.Combine(homeDirectory, ".claude.json"), claudeJson.ToJsonString());
    }

    private static ProviderAccount CreateManagedAccount(string idSuffix, string label)
    {
        return new ProviderAccount
        {
            Id = $"anthropic-{idSuffix}",
            ProviderName = KnownProviders.Anthropic,
            Label = label,
            Enabled = true,
            ConfigDir = Path.Combine(Path.GetTempPath(), "AIUsageMonitor.Tests", $"account-{idSuffix}")
        };
    }

    private static async Task<List<ProviderUsage>> CollectAsync(UsageAggregatorService aggregator)
    {
        var results = new List<ProviderUsage>();
        await foreach (var provider in aggregator.CollectIncrementalAsync(CancellationToken.None))
        {
            results.Add(provider);
        }

        return results;
    }

    private static ProviderUsage BuildUsage(string providerName, double usedPercent)
    {
        return new ProviderUsage
        {
            Name = providerName,
            SourceProviderName = providerName,
            Source = "Test",
            StatusMessage = "Test usage.",
            LastCheckedAt = DateTimeOffset.Now,
            Windows =
            [
                new UsageWindow
                {
                    Title = "Session",
                    Limit = 100,
                    Used = usedPercent,
                    Remaining = Math.Max(0, 100 - usedPercent),
                    ResetAt = DateTimeOffset.Now.AddHours(1)
                }
            ]
        };
    }

    private sealed class ScriptedCollector(string providerName, bool fail) : IUsageCollector
    {
        public string ProviderName { get; } = providerName;

        public Task<ProviderUsage> CollectAsync(CancellationToken cancellationToken)
        {
            if (fail)
            {
                throw new HttpRequestException("Scripted account failure.");
            }

            return Task.FromResult(BuildUsage(ProviderName, 10));
        }
    }

    private sealed class AggregatorContext : IDisposable
    {
        private readonly string _tempDirectory;

        private AggregatorContext(string tempDirectory, UsageAggregatorService aggregator)
        {
            _tempDirectory = tempDirectory;
            Aggregator = aggregator;
        }

        public UsageAggregatorService Aggregator { get; }

        public static AggregatorContext CreateWithDefaultCollectors(
            Action<AppSettings> configureSettings,
            Action<string>? configureHomeDirectory = null)
        {
            var tempDirectory = CreateTempDirectory();
            var settingsService = new AppSettingsService(tempDirectory);
            var settings = new AppSettings();
            configureSettings(settings);
            settingsService.Save(settings);

            // A fake home dir keeps the slot identity (and so which account owns the slot
            // card) deterministic instead of depending on the developer's own login.
            var homeDirectory = Path.Combine(tempDirectory, "home");
            Directory.CreateDirectory(homeDirectory);
            configureHomeDirectory?.Invoke(homeDirectory);

            var logService = new AppLogService(tempDirectory);
            var aggregator = new UsageAggregatorService(
                logService,
                settingsService,
                collectors: null,
                new ClaudeSlotIdentityService(logService, accountManager: null, homeDirectory));
            return new AggregatorContext(tempDirectory, aggregator);
        }

        public static AggregatorContext CreateWithCollectors(params IUsageCollector[] collectors)
        {
            var tempDirectory = CreateTempDirectory();
            var settingsService = new AppSettingsService(tempDirectory);
            settingsService.Save(new AppSettings());

            var aggregator = new UsageAggregatorService(
                new AppLogService(tempDirectory),
                settingsService,
                collectors.ToList());
            return new AggregatorContext(tempDirectory, aggregator);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string CreateTempDirectory()
        {
            var tempDirectory = Path.Combine(Path.GetTempPath(), "AIUsageMonitor.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            return tempDirectory;
        }
    }
}
