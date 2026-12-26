using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIUsageMonitor.Collectors;

namespace AIUsageMonitor.Tests;

[TestClass]
public sealed class ClaudeCliRecoveryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("AIUsageMonitor.Tests-");
    private readonly TestClock _clock = new();
    private readonly UsageHandler _api = new();
    private HttpClient _http = null!;
    private int _commands;
    private string Home => Path.Combine(_root.FullName, "home");
    private string ClaudeDirectory => Path.Combine(Home, ".claude");
    private DateTimeOffset Now => _clock.GetUtcNow();

    [TestInitialize]
    public void Initialize()
    {
        Directory.CreateDirectory(ClaudeDirectory);
        _http = new HttpClient(_api);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _http.Dispose();
        Directory.Delete(Path.Combine(_root.FullName, "home"), recursive: true);
        _root.Delete();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExpiredLoginRenewsBeforeFirstUsageRequestEvenWithCachedUsage(bool commandSucceeded)
    {
        WriteLogin("old", Now.AddMinutes(-1));
        WriteCache();
        var collector = Collector(() =>
        {
            WriteLogin("renewed", Now.AddHours(8));
            // The CLI can rotate the login even when its prompt fails and writes no export.
            return commandSucceeded ? CliQuotaRefreshResult.Success() : CliQuotaRefreshResult.Exhausted("quota reached");
        });

        var usage = await collector.CollectAsync(CancellationToken.None);

        Assert.AreEqual(1, _commands);
        CollectionAssert.AreEqual(new[] { "renewed" }, _api.UsageTokens);
        Assert.IsFalse(usage.IsUnavailable);
        Assert.AreEqual(17d, usage.Windows.Single().Used);

        _api.Status = HttpStatusCode.TooManyRequests;
        var fallback = await collector.CollectAsync(CancellationToken.None);
        Assert.AreEqual(17d, fallback.Windows.Single().Used, "The renewed response should replace the old cache.");
        Assert.AreEqual(1, _commands);
    }

    [TestMethod]
    public async Task ExpiryDuringRateLimitPauseRechecksUsageWithRenewedTokenImmediately()
    {
        WriteLogin("old", Now.AddMinutes(1));
        _api.Status = HttpStatusCode.TooManyRequests;
        var collector = Collector(() =>
        {
            WriteLogin("renewed", Now.AddHours(8));
            return CliQuotaRefreshResult.Success();
        });

        await collector.CollectAsync(CancellationToken.None);
        Assert.AreEqual(0, _commands);
        _clock.AdvanceMinutes(2);
        _api.Status = HttpStatusCode.OK;
        var usage = await collector.CollectAsync(CancellationToken.None);

        Assert.AreEqual(1, _commands);
        CollectionAssert.AreEqual(new[] { "old", "renewed" }, _api.UsageTokens);
        Assert.AreEqual(17d, usage.Windows.Single().Used);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RateLimitAloneDoesNotLaunchClaude(bool missingExpiry)
    {
        WriteLogin("valid", missingExpiry ? null : Now.AddHours(8));
        _api.Status = HttpStatusCode.TooManyRequests;
        var collector = Collector(CliQuotaRefreshResult.Success);

        await collector.CollectAsync(CancellationToken.None);
        await collector.CollectAsync(CancellationToken.None);

        Assert.AreEqual(0, _commands);
        CollectionAssert.AreEqual(new[] { "valid" }, _api.UsageTokens);
    }

    [TestMethod]
    public async Task RateLimitAfterRenewalDoesNotLaunchAnotherPrompt()
    {
        WriteLogin("old", Now.AddHours(-2));
        _api.Status = HttpStatusCode.TooManyRequests;
        var collector = Collector(() =>
        {
            WriteLogin("renewed", Now.AddHours(8));
            return CliQuotaRefreshResult.Success();
        });

        var usage = await collector.CollectAsync(CancellationToken.None);
        await collector.CollectAsync(CancellationToken.None);

        Assert.IsTrue(usage.IsUnavailable);
        Assert.AreEqual(1, _commands);
        CollectionAssert.AreEqual(new[] { "renewed" }, _api.UsageTokens);

        await collector.CollectAsync(forceRefresh: true, CancellationToken.None);
        _clock.AdvanceMinutes(59);
        await Collector(CliQuotaRefreshResult.Success).CollectAsync(forceRefresh: true, CancellationToken.None);
        Assert.AreEqual(1, _commands, "The ordinary CLI fallback must respect the renewal cooldown.");
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task UnchangedExpiredLoginWaitsAnHourAcrossManualRefreshAndRestart(bool commandSucceeded, bool cached)
    {
        WriteLogin("expired", Now.AddHours(-2));
        if (cached) WriteCache();
        _api.Status = HttpStatusCode.Unauthorized;
        CliQuotaRefreshResult NoRotation() => commandSucceeded
            ? CliQuotaRefreshResult.Success()
            : CliQuotaRefreshResult.Failed("command failed");
        var collector = Collector(NoRotation);

        var usage = await collector.CollectAsync(CancellationToken.None);
        Assert.AreEqual(1, _commands);
        Assert.AreEqual(!cached, usage.IsUnavailable);
        if (cached) Assert.AreEqual(42d, usage.Windows.Single().Used);

        await collector.CollectAsync(CancellationToken.None);
        await collector.CollectAsync(forceRefresh: true, CancellationToken.None);
        Assert.AreEqual(1, _commands);

        _clock.AdvanceMinutes(59);
        var restarted = Collector(NoRotation);
        await restarted.CollectAsync(CancellationToken.None);
        await restarted.CollectAsync(forceRefresh: true, CancellationToken.None);
        Assert.AreEqual(1, _commands, "Restart and forced refresh must respect the same cooldown.");

        _clock.AdvanceMinutes(2);
        await restarted.CollectAsync(CancellationToken.None);
        Assert.AreEqual(2, _commands);
        Assert.IsEmpty(_api.UsageTokens, "Do not send the known expired token.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExpiredLoginWithBlankOrExpiredRefreshTokenDoesNotSpendQuota(bool blank)
    {
        WriteLogin("expired", Now.AddHours(-1), refreshToken: blank ? " " : "expired-refresh",
            refreshExpiry: blank ? null : Now.AddMinutes(-1));
        var collector = Collector(CliQuotaRefreshResult.Success);

        var usage = await collector.CollectAsync(CancellationToken.None);
        await collector.CollectAsync(forceRefresh: true, CancellationToken.None);

        Assert.IsTrue(usage.IsUnavailable);
        Assert.AreEqual(0, _commands);
        Assert.IsEmpty(_api.UsageTokens);
    }

    [TestMethod]
    public async Task FailedRenewalDoesNotBlockAnotherLogin()
    {
        WriteLogin("expired-a", Now.AddMinutes(-5));
        _api.Status = HttpStatusCode.Unauthorized;
        var collector = Collector(() => CliQuotaRefreshResult.Failed("unable to renew"));
        await collector.CollectAsync(CancellationToken.None);
        Assert.AreEqual(1, _commands);

        WriteLogin("expired-b", Now.AddMinutes(-5), "account-b");
        await collector.CollectAsync(CancellationToken.None);
        Assert.AreEqual(2, _commands);
    }

    [TestMethod]
    public async Task CanceledRenewalAndOverlappingManualRefreshShareTheReservedAttempt()
    {
        WriteLogin("old", Now.AddHours(-1));
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new ClaudeStatusFileUsageCollector(Home, _http)
        {
            Clock = _clock,
            RunClaudeAsync = async ct =>
            {
                _commands++;
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return CliQuotaRefreshResult.Success();
            }
        };

        var first = collector.CollectAsync(cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Collector(CliQuotaRefreshResult.Success).CollectAsync(true, CancellationToken.None);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        var result = await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(result.IsUnavailable);
        Assert.AreEqual(1, _commands);
        StringAssert.Contains(result.StatusMessage, "Next attempt");
        Assert.IsEmpty(_api.UsageTokens);
    }

    [TestMethod]
    public async Task ManagedLoginNeverInvokesTheDefaultCli()
    {
        WriteLogin("managed", Now.AddHours(-1));
        _api.Status = HttpStatusCode.TooManyRequests;
        var collector = new ClaudeStatusFileUsageCollector(Home, _http, claudeConfigDirectory: ClaudeDirectory)
        {
            Clock = _clock,
            RunClaudeAsync = _ => throw new AssertFailedException("A managed login must not launch the user's CLI.")
        };
        await collector.CollectAsync(CancellationToken.None);
        await collector.CollectAsync(true, CancellationToken.None);
    }

    [TestMethod]
    public void ClaudeChildProcessDoesNotInheritAnotherLogin()
    {
        var start = new ProcessStartInfo();
        string[] overrides = ["CLAUDE_CONFIG_DIR", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN",
            "ANTHROPIC_PROFILE", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"];
        foreach (var name in overrides) start.Environment[name] = "test";
        start.Environment["LANG"] = "test";

        CliQuotaRefreshRunner.UseDefaultClaudeLogin(start);

        foreach (var name in overrides) Assert.IsFalse(start.Environment.ContainsKey(name));
        Assert.AreEqual("test", start.Environment["LANG"]);
    }

    [TestMethod]
    public async Task ConflictingCachedIdentityWaitsForNextVerifiedProfile()
    {
        WriteLogin("old", Now.AddHours(-1));
        File.WriteAllText(Path.Combine(Home, ".claude.json"), """{"oauthAccount":{"accountUuid":"account-b"}}""");
        var collector = Collector(() =>
        {
            WriteLogin("renewed", Now.AddHours(8));
            return CliQuotaRefreshResult.Success();
        });
        var result = await collector.CollectAsync(CancellationToken.None);
        Assert.IsTrue(result.IsUnavailable);
        Assert.IsEmpty(_api.UsageTokens);
        Assert.AreEqual(1, _commands);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SwitchOrLogoutDuringRenewalDiscardsUsageIncludingCachedData(bool logout)
    {
        WriteLogin("old", Now.AddHours(-1));
        WriteCache();
        var collector = Collector(() =>
        {
            if (logout)
                File.WriteAllText(Path.Combine(ClaudeDirectory, ".credentials.json"), """{"claudeAiOauth":{"accessToken":""}}""");
            else
                WriteLogin("other", Now.AddHours(8), "account-b");
            return CliQuotaRefreshResult.Success();
        });

        var usage = await collector.CollectAsync(CancellationToken.None);

        Assert.AreEqual(1, _commands);
        Assert.IsTrue(usage.IsUnavailable);
        Assert.IsEmpty(usage.Windows);
        Assert.IsEmpty(_api.UsageTokens);
    }

    [TestMethod]
    public async Task LoginChangedDuringUsageRequestDoesNotCacheTheRenewedAccountsResponse()
    {
        WriteLogin("old", Now.AddHours(-1));
        var collector = Collector(() =>
        {
            WriteLogin("renewed", Now.AddHours(8));
            return CliQuotaRefreshResult.Success();
        });
        _api.BeforeUsageResponse = () => WriteLogin("other", Now.AddHours(8), "account-b");

        var usage = await collector.CollectAsync(CancellationToken.None);

        Assert.IsTrue(usage.IsUnavailable);
        CollectionAssert.AreEqual(new[] { "renewed" }, _api.UsageTokens);
        Assert.IsFalse(File.Exists(Path.Combine(ClaudeDirectory, "ai-usage-monitor-oauth-usage-cache.json")));
    }

    private ClaudeStatusFileUsageCollector Collector(Func<CliQuotaRefreshResult> command) =>
        new(Home, _http)
        {
            Clock = _clock,
            RunClaudeAsync = ct =>
            {
                ct.ThrowIfCancellationRequested();
                _commands++;
                return Task.FromResult(command());
            }
        };

    private void WriteLogin(string token, DateTimeOffset? expiry, string accountUuid = "account-a",
        string? refreshToken = null, DateTimeOffset? refreshExpiry = null)
    {
        var oauth = new
        {
            accessToken = token,
            refreshToken = refreshToken ?? "refresh-" + token,
            refreshTokenExpiresAt = refreshExpiry?.ToUnixTimeMilliseconds(),
            expiresAt = expiry?.ToUnixTimeMilliseconds(),
            accountUuid
        };
        File.WriteAllText(Path.Combine(ClaudeDirectory, ".credentials.json"),
            JsonSerializer.Serialize(new { claudeAiOauth = oauth },
                new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        File.WriteAllText(Path.Combine(Home, ".claude.json"),
            JsonSerializer.Serialize(new { oauthAccount = new { accountUuid } }));
    }

    private void WriteCache() =>
        File.WriteAllText(Path.Combine(ClaudeDirectory, "ai-usage-monitor-oauth-usage-cache.json"),
            JsonSerializer.Serialize(new
            {
                CachedAt = Now.AddMinutes(-5),
                Usage = new { Name = "Anthropic", Windows = new[] { new { Title = "5h", Used = 42, ResetAt = Now.AddHours(3) } } }
            }));

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void AdvanceMinutes(int minutes) => _now = _now.AddMinutes(minutes);
    }

    private sealed class UsageHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string> UsageTokens { get; } = [];
        public Action? BeforeUsageResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/oauth/profile")
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
            Assert.AreEqual("/api/oauth/usage", request.RequestUri.AbsolutePath);
            UsageTokens.Add(request.Headers.Authorization!.Parameter!);
            BeforeUsageResponse?.Invoke();
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent("""{"five_hour":{"utilization":17}}""")
            });
        }
    }
}
