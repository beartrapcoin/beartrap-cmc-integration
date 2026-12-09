using System.Net;
using System.Text;
using System.Text.Json;
using BearTrap.CmcIntegration.Contracts;
using BearTrap.CmcIntegration.Data;
using BearTrap.CmcIntegration.DependencyInjection;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using BearTrap.CmcIntegration.Infrastructure.Rpc;
using BearTrap.CmcIntegration.Infrastructure.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace BearTrap.CmcIntegration.Tests;

public sealed class IntegrationTests
{
    private const string Address = "0x0000000000000000000000000000000000000001";

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, false)]
    public void Capture_RequiresExplicitDevelopmentOptInAndOnlineMode(
        bool development, bool enabled, bool offline, bool expected)
    {
        using var services = new ServiceCollection().AddOptions<MarketIntegrityOptions>()
            .Configure(options =>
            {
                options.Enabled = true;
                options.FixtureCapture.Enabled = enabled;
                options.OfflineFixtures.Enabled = offline;
            }).Services.BuildServiceProvider();
        var options = services.GetRequiredService<IOptionsMonitor<MarketIntegrityOptions>>();
        var environment = new TestEnvironment(Path.GetTempPath())
        {
            EnvironmentName = development ? Environments.Development : Environments.Production
        };
        var mode = new CmcOfflineMode(environment, options,
            Path.Combine(Path.GetTempPath(), "cmc-mode-test-" + Guid.NewGuid().ToString("N"), "state.txt"));
        Assert.Equal(expected, new CmcFixtureCaptureService(options, environment, mode).IsEnabled);
    }

    [Fact]
    public async Task PublicScans_PersistRateAcrossStoresAndThresholds_ResumeAtSixtySeconds()
    {
        await using var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 6; index++)
            await fixture.Scanner.ScanAsync(new());
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() =>
            fixture.Scanner.ScanAsync(new() { MinMarketCap = 11_000 }));
        var other = ActivatorUtilities.CreateInstance<CmcPublicScanBudgetStore>(fixture.Services);
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() => other.AcquireAsync(default));
        fixture.Clock.Advance(TimeSpan.FromSeconds(60));
        await fixture.Scanner.ScanAsync(new());
        Assert.Equal(2, fixture.Http.CmcRequests);
        Assert.Equal(10, await fixture.PublicCreditsAsync());
    }

    [Fact]
    public async Task PublicBudget_AllowsLastRequestOverrunAndFreeCache_ResetsAtUtcDay()
    {
        await using var fixture = await Fixture.CreateAsync(publicLimit: 5);
        var scan = await fixture.Scanner.ScanAsync(new());
        Assert.Equal(10, scan.Credits);
        Assert.Equal(0, (await fixture.Scanner.ScanAsync(new())).HttpRequests);
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() =>
            fixture.Scanner.ScanAsync(new() { MinMarketCap = 11_000 }));
        Assert.Equal(2, fixture.Http.CmcRequests);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await fixture.Scanner.ScanAsync(new() { MinMarketCap = 11_000 });
        Assert.Equal(10, await fixture.PublicCreditsAsync());
    }

    [Fact]
    public async Task PublicBudget_UnknownCostsSurviveRecreation_AndDoNotBlockAutomaticLedger()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Http.UnknownCredits = true;
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() => fixture.Scanner.ScanAsync(new()));
        using var lease = await ActivatorUtilities.CreateInstance<CmcPublicScanBudgetStore>(fixture.Services).AcquireAsync(default);
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() =>
            fixture.Services.GetRequiredService<CmcDiscoveryService>().GetAsync(
                CmcDiscoveryCategory.Trending, new(), publicScan: lease));
        var automatic = fixture.Services.GetRequiredService<CmcAutomaticScanBudgetStore>();
        var (autoLease, _) = await automatic.TryAcquireWithReasonAsync(fixture.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), default);
        Assert.NotNull(autoLease);
        await automatic.ReleaseAsync(autoLease, default);
        Assert.Equal(0, (await automatic.GetStatusAsync(fixture.Clock.GetUtcNow(), default)).CreditsUsed);
        Assert.Equal(1, fixture.Http.CmcRequests);
    }

    [Fact]
    public async Task PublicLease_PreventsOverlappingStoreInstances()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var lease = await fixture.Services.GetRequiredService<CmcPublicScanBudgetStore>().AcquireAsync(default);
        var other = ActivatorUtilities.CreateInstance<CmcPublicScanBudgetStore>(fixture.Services);
        await Assert.ThrowsAsync<CmcPublicScanLimitException>(() => other.AcquireAsync(default));
    }

    [Fact]
    public async Task ManualScan_UnknownSourceRetainsUnverifiedMetadataAndNoInventedScore()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scan = await fixture.Scanner.ScanAsync(new());
        var signal = Assert.Single(scan.Signals);
        Assert.Equal("unfamiliar-source", signal.TokenSource);
        Assert.Equal(5m, signal.PriceChangePercent);
        Assert.Null(signal.CreatedAtUtc);
        Assert.Null(signal.SavedRiskScore);
        Assert.Null(signal.NavigationMetadata!.PublishedAtUtc);
        Assert.Contains(scan.Warnings, warning => warning.Contains("no host provider", StringComparison.Ordinal));
        Assert.Equal(2, scan.HttpRequests);
        Assert.Equal(0, scan.Custody.RpcRequests);
        Assert.Equal(0, fixture.Http.TelegramRequests);
    }

    [Fact]
    public async Task InvalidThresholds_DoNotConsumeAllowanceOrDispatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Scanner.ScanAsync(new() { MinBuyers5M = -1 }));
        Assert.Equal(0, fixture.Http.CmcRequests);
        Assert.Equal(0, await fixture.PublicCreditsAsync());
    }

    [Fact]
    public async Task AutomaticScanner_MissingHostAnalysisFailsClosedWithoutRequests()
    {
        await using var fixture = await Fixture.CreateAsync(automatic: true, host: false);
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(0, fixture.Http.CmcRequests);
        Assert.Equal(0, fixture.Http.TelegramRequests);
    }

    [Fact]
    public async Task AutomaticScanner_ChargesOwnedRequestsOnlyToAutomaticLedger()
    {
        await using var fixture = await Fixture.CreateAsync(automatic: true);
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(2, fixture.Http.CmcRequests);
        Assert.Equal(2, fixture.Http.TelegramRequests);
        Assert.Equal(0, await fixture.PublicCreditsAsync());
        var budget = fixture.Services.GetRequiredService<CmcAutomaticScanBudgetStore>();
        Assert.Equal(10, (await budget.GetStatusAsync(fixture.Clock.GetUtcNow(), default)).CreditsUsed);
    }

    [Fact]
    public async Task AutomaticScanner_UnknownUsageStopsFurtherAcquisition()
    {
        await using var fixture = await Fixture.CreateAsync(automatic: true);
        fixture.Http.UnknownCredits = true;
        await Assert.ThrowsAsync<CmcAutomaticScanStoppedException>(() =>
            fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default));
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(1, fixture.Http.CmcRequests);
        Assert.Equal(0, fixture.Http.TelegramRequests);
        var budget = fixture.Services.GetRequiredService<CmcAutomaticScanBudgetStore>();
        Assert.True((await budget.GetStatusAsync(fixture.Clock.GetUtcNow(), default)).UsageUnknown);
    }

    [Fact]
    public async Task Custody_MissingHostEvidenceRemainsUnverifiedAndNeverExcludesToken()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Http.TokenSource = "flap";
        var scan = await fixture.Scanner.ScanAsync(new());
        Assert.Equal(FlapPortalCustodyStatus.Unverified, Assert.Single(scan.Signals).FlapCustody!.Status);
        Assert.Equal(0, scan.Custody.RpcRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Custody_UsesHostEvidenceWithoutChangingExactPortalOnlyExclusion(bool portalOnly)
    {
        await using var fixture = await Fixture.CreateAsync(custody: true);
        fixture.Http.TokenSource = "flap";
        fixture.Rpc.PortalOnly = portalOnly;
        var scan = await fixture.Scanner.ScanAsync(new());
        Assert.Equal(portalOnly ? 0 : 1, scan.Signals.Count);
        Assert.Equal(3, scan.Custody.RpcRequests);
        var again = await fixture.Scanner.ScanAsync(new());
        Assert.Equal(1, again.Custody.CacheHits);
        Assert.Equal(0, again.Custody.RpcRequests);
    }

    [Fact]
    public async Task Custody_BoundsPhysicalRpcAttemptsAndLeavesRemainingCandidatesUnverified()
    {
        await using var fixture = await Fixture.CreateAsync(custody: true);
        fixture.Http.TokenSource = "flap";
        fixture.Http.TokenCount = 12;
        var scan = await fixture.Scanner.ScanAsync(new());
        Assert.Equal(12, scan.Signals.Count);
        Assert.Equal(21, scan.Custody.RpcRequests);
        Assert.Equal(2, scan.Custody.UnverifiedCount);
    }

    [Fact]
    public async Task AutomaticScanner_UsesSeparateBudget_DoesNotOverwriteManualResults_AndDeduplicates()
    {
        await using var fixture = await Fixture.CreateAsync(automatic: true);
        var manual = await fixture.Scanner.ScanAsync(new());
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(manual.Id, fixture.Scanner.Latest!.Id);
        Assert.Equal(10, await fixture.PublicCreditsAsync());
        var budget = fixture.Services.GetRequiredService<CmcAutomaticScanBudgetStore>();
        Assert.Equal(0, (await budget.GetStatusAsync(fixture.Clock.GetUtcNow(), default)).CreditsUsed);
        Assert.Equal(1, fixture.Host.AnalysisCalls);
        Assert.Equal(2, fixture.Http.TelegramRequests);
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(1, fixture.Host.AnalysisCalls);
        fixture.Clock.Advance(TimeSpan.FromMinutes(6));
        await fixture.Services.GetRequiredService<CmcAutomaticScanner>().RunOnceAsync(default);
        Assert.Equal(1, fixture.Host.AnalysisCalls);
        Assert.Equal(2, fixture.Http.TelegramRequests);
    }

    [Fact]
    public async Task AutomaticBudget_PersistsUnknownAfterInterruptedRequestAndResetsNextDay()
    {
        await using var fixture = await Fixture.CreateAsync();
        var store = fixture.Services.GetRequiredService<CmcAutomaticScanBudgetStore>();
        var now = fixture.Clock.GetUtcNow();
        var lease = await store.TryAcquireAsync(now, TimeSpan.FromMinutes(5), default);
        Assert.NotNull(lease);
        await store.BeginRequestAsync(lease, now, default);
        lease.Dispose();
        Assert.Null(await store.TryAcquireAsync(now.AddMinutes(6), TimeSpan.FromMinutes(5), default));
        var recovered = await store.TryAcquireAsync(now.AddDays(1), TimeSpan.FromMinutes(5), default);
        Assert.NotNull(recovered);
        await store.ReleaseAsync(recovered, default);
    }

    [Fact]
    public async Task Telegram_RequiresAuthorizationAndEligibleHostContent()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scan = await fixture.Scanner.ScanAsync(new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scanner.SendRoutedAsync(scan.Id, Address, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scanner.SendTestAsync(scan.Id, Address, null));
        fixture.Host.Eligible = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access));
        Assert.Equal(0, fixture.Http.TelegramRequests);
    }

    [Fact]
    public async Task Telegram_RevocationDuringContentPreparationPreventsDispatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scan = await fixture.Scanner.ScanAsync(new());
        fixture.Host.OnContent = () => fixture.Access.IsAuthorized = false;
        var result = await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        Assert.All(result.Destinations, value => Assert.EndsWith(": disabled", value));
        Assert.Equal(0, fixture.Http.TelegramRequests);
    }

    [Fact]
    public async Task Telegram_ConfirmedRateLimitRetriesOnlyRejectedDestinationWhenDue()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Http.RateLimitFirstTelegram = true;
        var scan = await fixture.Scanner.ScanAsync(new());
        var first = await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        Assert.Contains("Test: rejected", first.Destinations);
        Assert.Contains("Hackathon: sent", first.Destinations);
        await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        Assert.Equal(2, fixture.Http.TelegramRequests);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CmcDbContext>();
        var failed = await db.ScannerTelegramDeliveries.AsNoTracking().SingleAsync(row => row.State == "Failed");
        Assert.NotNull(failed.NextAttemptAtUtc);
        Assert.InRange((failed.NextAttemptAtUtc.Value - failed.UpdatedAtUtc).TotalSeconds, 899, 900);
        var due = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "ScannerTelegramDeliveries" SET "NextAttemptAtUtc" = {due} WHERE "State" = 'Failed'""");
        await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        Assert.Equal(3, fixture.Http.TelegramRequests);
        Assert.All(await db.ScannerTelegramDeliveries.AsNoTracking().ToListAsync(), row => Assert.Equal("Sent", row.State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Telegram_ClaimsEachDestinationOnce_AndNeverRetriesUncertainDelivery(bool confirmed)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Http.ConfirmTelegram = confirmed;
        var scan = await fixture.Scanner.ScanAsync(new());
        await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        await fixture.Scanner.SendRoutedAsync(scan.Id, Address, fixture.Access);
        Assert.Equal(2, fixture.Http.TelegramRequests);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CmcDbContext>();
        Assert.Equal(2, await db.ScannerTelegramDeliveries.CountAsync());
        Assert.All(await db.ScannerTelegramDeliveries.ToListAsync(),
            row => Assert.Equal(confirmed ? "Sent" : "Uncertain", row.State));
    }

    [Fact]
    public async Task Integrity_AcquiresThenReusesCache_AndNormalizesWithoutDetectors()
    {
        await using var fixture = await Fixture.CreateAsync();
        var evidence = fixture.Services.GetRequiredService<CmcEvidenceService>();
        var usage = new CmcAcquisitionObservation();
        var holders = await evidence.GetHoldersWithUsageAsync("bsc", Address, usage, default);
        Assert.Equal(1, usage.Usage.AttributedRequests);
        Assert.Equal(3, usage.Usage.AttributedCredits);
        Assert.Single(holders.Items);
        var snapshot = new CmcHolderEvidenceSnapshot(holders,
            new Dictionary<string, string>(), new Dictionary<string, string>(),
            fixture.Clock.GetUtcNow(), CmcTechnicalExclusionSource.CallerProvided);
        var normalized = fixture.Services.GetRequiredService<CmcHolderNormalizer>().Normalize(snapshot);
        Assert.Single(normalized.Holders);
        Assert.Equal("10.000000000000000001", normalized.Holders[0].Observations[0].SupplySharePercent);
        var cachedUsage = new CmcAcquisitionObservation();
        await evidence.GetHoldersWithUsageAsync("bsc", Address, cachedUsage, default);
        Assert.Equal(0, cachedUsage.Usage.AttributedRequests);
        var transactions = await evidence.GetTransactionsAsync("bsc", Address, 100, default);
        Assert.Empty(fixture.Services.GetRequiredService<CmcTransactionNormalizer>().Normalize(transactions).Transactions);
        Assert.Equal(6, (await fixture.Services.GetRequiredService<CmcUsageBudgetService>().GetSnapshotAsync()).Used);
    }

    [Fact]
    public async Task MarketActivity_ReusesCompleteDiscoveryIntervalsBeforeTokenDetail()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Services.GetRequiredService<CmcDiscoveryService>().GetAsync(CmcDiscoveryCategory.New, new());
        var requests = fixture.Http.CmcRequests;
        var usage = new CmcAcquisitionObservation();
        var activity = await fixture.Services.GetRequiredService<ICmcMarketActivityEvidenceService>()
            .AcquireAsync("bsc", Address, usage);
        Assert.NotNull(activity.Evidence);
        Assert.Equal(requests, fixture.Http.CmcRequests);
        Assert.Equal(CmcEvidenceSource.Cache, usage.Usage.Source);
        Assert.Equal(5m, CmcMarketActivityMetrics.ReadPriceChangePercent(
            CmcMarketActivityMetrics.FindInterval(activity.Evidence.Token, "5m")));
    }

    [Fact]
    public async Task GlobalRateLimit_IsSharedAcrossClientsAndReleasesAtSixtySeconds()
    {
        await using var fixture = await Fixture.CreateAsync(requestLimit: 2);
        var client = fixture.Services.GetRequiredService<CmcDiscoveryClient>();
        await client.GetNewTokensAsync(new());
        await client.GetTrendingTokensAsync(new());
        var blocked = await fixture.Services.GetRequiredService<CmcKeyInfoClient>().TestConnectionAsync(default);
        Assert.False(blocked.Success);
        Assert.Equal(2, fixture.Http.CmcRequests);
        fixture.Clock.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await fixture.Services.GetRequiredService<CmcKeyInfoClient>().TestConnectionAsync(default)).Success);
        Assert.Equal(3, fixture.Http.CmcRequests);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "cmc-export-test-" + Guid.NewGuid().ToString("N"));
        public readonly Clock Clock = new();
        public readonly Handler Http = new();
        public readonly SyntheticHost Host = new();
        public readonly SyntheticRpc Rpc = new();
        public readonly Access Access = new();
        public ServiceProvider Services { get; private set; } = null!;
        public BuyingMomentumScanner Scanner => Services.GetRequiredService<BuyingMomentumScanner>();

        public static async Task<Fixture> CreateAsync(
            int publicLimit = 100, bool automatic = false, bool host = true, int requestLimit = 500,
            bool custody = false)
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(fixture._directory);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CmcDiscovery:Enabled"] = "true", ["CmcDiscovery:ApiKey"] = "synthetic-only",
                ["CmcDiscovery:RequestsPerMinute"] = requestLimit.ToString(),
                ["CmcBuyingMomentumPublic:DailyCreditLimit"] = publicLimit.ToString(),
                ["CmcAutomaticScanner:Enabled"] = automatic.ToString(),
                ["MarketIntegrity:Enabled"] = "true", ["CmcTelegram:Enabled"] = "true",
                ["CmcTelegram:BotToken"] = "0:SYNTHETIC_OFFLINE_ONLY",
                ["CmcTelegram:Test:Enabled"] = "true", ["CmcTelegram:Test:ChatId"] = "-1",
                ["CmcTelegram:Hackathon:Enabled"] = "true", ["CmcTelegram:Hackathon:ChatId"] = "-2"
            }).Build();
            if (custody)
                config["CmcCustody:PortalAddress"] = "0x0000000000000000000000000000000000000008";
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<IHostEnvironment>(new TestEnvironment(fixture._directory));
            services.AddSingleton<TimeProvider>(fixture.Clock);
            services.AddCmcIntegration(config, $"Data Source={Path.Combine(fixture._directory, "cmc.sqlite")};Pooling=False");
            services.AddSingleton<IHttpClientFactory>(new MockFactory(fixture.Http));
            if (custody) services.AddSingleton<ICmcCustodyRpc>(fixture.Rpc);
            if (host)
            {
                services.AddSingleton<ICmcAutomaticAnalysis>(fixture.Host);
                services.AddSingleton<ICmcAlertContentProvider>(fixture.Host);
            }
            fixture.Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            await using var scope = fixture.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CmcDbContext>().Database.MigrateAsync();
            return fixture;
        }

        public async Task<long> PublicCreditsAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CmcDbContext>().Database.SqlQueryRaw<long>(
                """SELECT COALESCE((SELECT "CreditsUsed" FROM "CmcPublicScanBudget" WHERE "Id" = 1),0) AS "Value" """).SingleAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            Http.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => _start.AddTicks(Interlocked.Read(ref _ticks));
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan value) => Interlocked.Add(ref _ticks, value.Ticks);
    }

    private sealed class Access : ICmcAdminAccess
    {
        public bool IsAuthorized { get; set; } = true;
    }

    private sealed class SyntheticHost : ICmcAutomaticAnalysis, ICmcAlertContentProvider
    {
        public bool Eligible = true;
        public int AnalysisCalls;
        public Action? OnContent;
        public Task AnalyzeAsync(BuyingMomentumScan scan, BuyingMomentumSignal signal, CancellationToken ct)
        {
            AnalysisCalls++;
            return Task.CompletedTask;
        }
        public Task<CmcAlertContent?> GetAsync(string tokenAddress, CancellationToken ct)
        {
            OnContent?.Invoke();
            return Task.FromResult<CmcAlertContent?>(new(tokenAddress, DateTimeOffset.UtcNow.AddMinutes(-1),
                Eligible, [137, 80, 78, 71], "\nSYNTHETIC OFFLINE TEST"));
        }
    }

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CmcOfflineTests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class SyntheticRpc : ICmcCustodyRpc
    {
        public bool PortalOnly;
        public Task<long> GetBlockNumberAsync(CancellationToken ct)
        {
            RpcRequestBudget.RecordAttempt();
            return Task.FromResult(123L);
        }
        public Task<string?> CallAsync(string address, string data, string blockTag, CancellationToken ct)
        {
            RpcRequestBudget.RecordAttempt();
            Assert.Equal("0x7b", blockTag);
            return Task.FromResult<string?>("0x" + (data == "0x18160ddd" || PortalOnly ? 100 : 99).ToString("x64"));
        }
    }

    private sealed class MockFactory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://offline.invalid/") };
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int CmcRequests;
        public int TelegramRequests;
        public bool UnknownCredits;
        public bool ConfirmTelegram = true;
        public bool RateLimitFirstTelegram;
        public string TokenSource = "unfamiliar-source";
        public int TokenCount = 1;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            string json;
            if (path.StartsWith("/bot", StringComparison.Ordinal))
            {
                TelegramRequests++;
                if (RateLimitFirstTelegram && TelegramRequests == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            """{"ok":false,"error_code":429,"parameters":{"retry_after":3600}}""",
                            Encoding.UTF8, "application/json")
                    });
                json = ConfirmTelegram ? """{"ok":true,"result":{"message_id":1}}""" : """{"ok":true}""";
            }
            else
            {
                CmcRequests++;
                var credits = path.Contains("trending", StringComparison.Ordinal) ? 7 : 3;
                var status = UnknownCredits ? new { error_code = 0, credit_count = (int?)null }
                    : new { error_code = 0, credit_count = (int?)credits };
                object data = path switch
                {
                    "/v1/key/info" => new { },
                    "/v1/dex/holders/list" => new { holders = new[] { new
                    {
                        walletAddress = "0x0000000000000000000000000000000000000002", tokenAddress = Address,
                        platformId = 14, percent = "10.000000000000000001", balance = "1", actualBalance = "1",
                        totalSupply = "10", tags = "{}"
                    } } },
                    "/v1/dex/tokens/transactions" => new { swaps = Array.Empty<object>() },
                    _ => new { leaderboardList = Enumerable.Range(1, TokenCount).Select(id => new
                    {
                        pid = 14, addr = "0x" + id.ToString("x40"), n = "Synthetic", sym = "SYN", mcap = "50000", liqUsd = "10000",
                        tsrc = TokenSource,
                        sts = new[] { "1m", "5m", "1h", "4h", "24h" }.Select(interval => new
                        {
                            tp = interval, vu = "3000", bvu = "2400", svu = "600",
                            but = "20", sut = "5", pc = "0.05"
                        }).ToArray()
                    }).ToArray() }
                };
                json = JsonSerializer.Serialize(new { status, data });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
