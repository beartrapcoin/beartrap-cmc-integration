using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Options;
using Xunit;

namespace BearTrap.CmcIntegration.Tests;

public sealed class CmcDiscoveryServiceTests
{
    [Fact]
    public async Task ConcurrentCallsShareRequest_CancelledCallerDoesNotCancelOthers()
    {
        using var fixture = new Fixture();
        fixture.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var first = fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), ct: cts.Token);
        var second = fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        fixture.Handler.Gate.SetResult();
        Assert.True((await second).IsSuccess);
        Assert.Equal(1, fixture.Handler.Requests);
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).IsSuccess);
        Assert.Equal(1, fixture.Handler.Requests);
    }

    [Fact]
    public async Task ConfigurationAndKeys_AreCheckedBeforeServingCache()
    {
        using var fixture = new Fixture();
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        fixture.Discovery.Value.Enabled = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
        fixture.Discovery.Value.Enabled = true;
        fixture.Api.Value.ApiKey = "";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
        fixture.Api.Value.ApiKey = "another-test-key";
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        Assert.Equal(2, fixture.Handler.Requests);
        fixture.Discovery.Value.CacheTtlSeconds = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
    }

    [Fact]
    public async Task SuccessfulBnbDiscoveryPages_IndexActivityByAddressAndCredential()
    {
        using var fixture = new Fixture();
        const string address = "0xdd37bb28ae636f01f8e9953452bc82ee60524444";
        fixture.Handler.Tokens = """[{"addr":"0xdd37bb28ae636f01f8e9953452bc82ee60524444","sts":[{"tp":"5m","txs":3}]}]""";

        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).IsSuccess);
        var snapshot = fixture.Service.GetCachedActivity(address.ToUpperInvariant().Replace("0X", "0x"));

        Assert.NotNull(snapshot);
        Assert.Equal(address, snapshot!.Token.Address);
        Assert.Equal("1700000000000", snapshot.LastUpdateTime);
        Assert.NotNull(snapshot.ResponseTimestamp);
        Assert.Equal("5m", snapshot.Token.AdditionalFields!["sts"][0].GetProperty("tp").GetString());

        fixture.Api.Value.ApiKey = "rotated-test-key";
        Assert.Null(fixture.Service.GetCachedActivity(address));
    }

    [Fact]
    public async Task RotationDuringRequest_DoesNotReturnOldCredentialsData()
    {
        using var fixture = new Fixture();
        fixture.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        fixture.Api.Value.ApiKey = "another-test-key";
        fixture.Handler.Gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task DisabledDuringRequest_DoesNotReturnTheResult()
    {
        using var fixture = new Fixture();
        fixture.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        fixture.Discovery.Value.Enabled = false;
        fixture.Handler.Gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
    }

    [Theory]
    [InlineData(CmcDiscoveryCategory.New)]
    [InlineData(CmcDiscoveryCategory.Trending)]
    [InlineData(CmcDiscoveryCategory.Boosted)]
    public async Task FailedResponsesAreNotCached_EmptySuccessIsCachedAndIsolated(CmcDiscoveryCategory category)
    {
        using var fixture = new Fixture();
        fixture.Handler.FailNext = true;
        Assert.False((await fixture.Service.GetAsync(category, new())).IsSuccess);
        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() => fixture.Service.GetAsync(category, new()));
        Assert.Equal(1, fixture.Handler.Requests);
        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        var success = await fixture.Service.GetAsync(category, new());
        Assert.Empty(success.Data!.LeaderboardList!);
        success.Data.LeaderboardList!.Add(new CmcDiscoveryToken { Name = "mutated" });
        Assert.Empty((await fixture.Service.GetAsync(category, new())).Data!.LeaderboardList!);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(CmcDiscoveryCategory.Trending)]
    [InlineData(CmcDiscoveryCategory.Boosted)]
    public async Task MissingTokenList_IsReportedAndNotCached(CmcDiscoveryCategory category)
    {
        using var fixture = new Fixture();
        fixture.Handler.MissingListNext = true;

        var failure = await fixture.Service.GetAsync(category, new());
        Assert.False(failure.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, failure.HttpStatus);
        Assert.Equal(0, failure.Status!.ErrorCode);
        Assert.Null(failure.Data);
        Assert.Equal("CMC response did not contain a token list.", failure.Error);

        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() => fixture.Service.GetAsync(category, new()));
        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True((await fixture.Service.GetAsync(category, new())).IsSuccess);
        Assert.True((await fixture.Service.GetAsync(category, new())).IsSuccess);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task NetworkFailuresAreNotCached()
    {
        using var fixture = new Fixture();
        fixture.Handler.ThrowNext = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).IsSuccess);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimit_RespectsRetryAfterAcrossCategoriesButStillServesCachedPages(bool useDate)
    {
        using var fixture = new Fixture();
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        fixture.Handler.FailNext = true;
        if (useDate)
            fixture.Handler.RetryAfter = new RetryConditionHeaderValue(fixture.Clock.GetUtcNow().AddSeconds(30));
        else
            fixture.Handler.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        var failure = await fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new());
        Assert.False(failure.IsSuccess);
        Assert.Equal(fixture.Clock.GetUtcNow().AddSeconds(30), failure.RetryAvailableAtUtc);
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).IsSuccess);
        var blocked = await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() =>
            fixture.Service.GetAsync(CmcDiscoveryCategory.Trending, new()));
        Assert.Equal(failure.RetryAvailableAtUtc, blocked.RetryAtUtc);
        Assert.Equal(2, fixture.Handler.Requests);
        fixture.Clock.Advance(TimeSpan.FromSeconds(29));
        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() =>
            fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new()));
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new())).IsSuccess);
        Assert.Equal(3, fixture.Handler.Requests);
    }

    [Fact]
    public async Task NonRateLimitFailure_CoolsOnlyTheFailedQueryAndHonorsRetryAfter()
    {
        using var fixture = new Fixture();
        fixture.Handler.FailNext = true;
        fixture.Handler.FailureStatus = HttpStatusCode.ServiceUnavailable;
        fixture.Handler.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
        var failed = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        Assert.False(failed.IsSuccess);
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10 })).IsSuccess);
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.Trending, new())).IsSuccess);
        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new()));
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).IsSuccess);
        Assert.Equal(4, fixture.Handler.Requests);
    }

    [Fact]
    public async Task MalformedRateLimitResponse_HonorsRetryAfterAndCredentialRotation()
    {
        using var fixture = new Fixture();
        fixture.Handler.FailNext = true;
        fixture.Handler.MalformedFailure = true;
        fixture.Handler.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(15));
        var failure = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        Assert.False(failure.IsSuccess);
        Assert.Equal(fixture.Clock.GetUtcNow().AddSeconds(15), failure.RetryAvailableAtUtc);
        await Assert.ThrowsAsync<CmcDiscoveryCooldownException>(() =>
            fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new()));
        fixture.Api.Value.ApiKey = "rotated-test-key";
        Assert.True((await fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new())).IsSuccess);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task Pages_PreserveTheirOwnFreshnessThroughCache()
    {
        using var fixture = new Fixture();
        var first = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        var second = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { NextPageIndex = "cursor-2" });
        Assert.Equal("1700000000000", first.Data!.LastUpdateTime);
        Assert.Equal("1700000060000", second.Data!.LastUpdateTime);
        Assert.Equal("2024-01-02T03:04:05Z", first.Status!.Timestamp);
        Assert.Equal(first.Data.LastUpdateTime,
            (await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new())).Data!.LastUpdateTime);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task CacheKeysAndKnownPages_AreIsolatedWithoutWalking()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 2));
        Assert.Equal(0, fixture.Handler.Requests);
        var first = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10 }, 1);
        Assert.Equal("cursor-2", first.Data!.NextPageIndex);
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10 }, 2);
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10 }, 3);
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10, NextPageIndex = "cursor-2" });
        Assert.Equal(3, fixture.Handler.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.Trending, new() { PageSize = 10 }, 2));
        await fixture.Service.GetAsync(CmcDiscoveryCategory.Trending, new() { PageSize = 10 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.Boosted, new() { PageSize = 10 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10, MinMarketCap = 1 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10, MaxMarketCap = 1 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10, MinLiquidity = 1 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 10, MaxLiquidity = 1 });
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { PageSize = 20 });
        Assert.Equal(10, fixture.Handler.Requests);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new() { NextPageIndex = "x" }, 1));
    }

    [Fact]
    public async Task Expiration_RequiresNewRequestAndExpiresKnownPageCursors()
    {
        using var fixture = new Fixture();
        fixture.Discovery.Value.CacheTtlSeconds = 1;
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 1);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1300));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 2));
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 1);
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task RepeatedPageCursor_IsReportedRatherThanReused()
    {
        using var fixture = new Fixture();
        fixture.Handler.RepeatCursor = true;
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 1);
        await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), 3));
        Assert.Equal(2, fixture.Handler.Requests);
    }

    [Fact]
    public async Task LocalFilters_AreCaseInsensitiveAndNeverFetchAdditionalPages()
    {
        using var fixture = new Fixture();
        fixture.Handler.Tokens = """
            [{"n":"Panda","sym":"ABC","addr":"0x123","web":"site","tw":"x","tg":"tg","lg":"img","tsrc":"FOUR.MEME"},
             {"n":"Flap","sym":"DEF","addr":"0x456","tg":"tg","tsrc":"fLaP"},
             {"n":"four.meme","addr":"flap","tsrc":4},{"n":null,"tsrc":null},{}]
            """;
        var result = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new());
        var filters = new[]
        {
            new CmcDiscoveryLocalFilter { Name = "anD", Symbol = "ab", Address = "X12", Website = true, Twitter = true, Telegram = true, AnySocial = true, HasImage = true, Source = CmcTokenSource.FourMeme },
            new CmcDiscoveryLocalFilter { Source = CmcTokenSource.Flap },
            new CmcDiscoveryLocalFilter { Telegram = true, AnySocial = true, Symbol = "def" }
        };
        foreach (var filter in filters)
            Assert.Single(CmcDiscoveryService.ApplyLocalFilters(result, filter).Data!.LeaderboardList!);
        Assert.Equal(3, CmcDiscoveryService.ApplyLocalFilters(result, new() { Source = CmcTokenSource.Unknown }).Data!.LeaderboardList!.Count);
        Assert.Single(CmcDiscoveryService.ApplyLocalFilters(result, new() { Website = true }).Data!.LeaderboardList!);
        Assert.Single(CmcDiscoveryService.ApplyLocalFilters(result, new() { Twitter = true }).Data!.LeaderboardList!);
        Assert.Equal(2, CmcDiscoveryService.ApplyLocalFilters(result, new() { Telegram = true }).Data!.LeaderboardList!.Count);
        Assert.Equal(2, CmcDiscoveryService.ApplyLocalFilters(result, new() { AnySocial = true }).Data!.LeaderboardList!.Count);
        Assert.Empty(CmcDiscoveryService.ApplyLocalFilters(result, new() { Address = "missing" }).Data!.LeaderboardList!);
        var filtered = await fixture.Service.GetAsync(CmcDiscoveryCategory.New, new(), localFilter: new() { HasImage = true });
        Assert.Single(filtered.Data!.LeaderboardList!);
        Assert.Equal(1, fixture.Handler.Requests);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Monitor<CmcDiscoveryOptions> Discovery = new(new CmcDiscoveryOptions { Enabled = true });
        public readonly Monitor<CmcApiOptions> Api = new(new CmcApiOptions { ApiKey = "test-key" });
        public readonly Handler Handler = new();
        public readonly Clock Clock = new();
        private readonly ServiceProvider _provider;
        private readonly MemoryCache _cache;
        public CmcDiscoveryService Service { get; }

        public Fixture()
        {
            _cache = new MemoryCache(new MemoryCacheOptions { Clock = Clock });
            var services = new ServiceCollection();
            services.AddTransient(_ => new CmcDiscoveryClient(
                new HttpClient(Handler, false) { BaseAddress = new Uri("https://example.invalid/") },
                Discovery, Api, NullLogger<CmcDiscoveryClient>.Instance, Clock));
            _provider = services.BuildServiceProvider();
            Service = new CmcDiscoveryService(_cache, _provider.GetRequiredService<IServiceScopeFactory>(),
                Discovery, Api, NullLogger<CmcDiscoveryService>.Instance, Clock);
        }

        public void Dispose()
        {
            _provider.Dispose();
            _cache.Dispose();
            Handler.Dispose();
        }
    }

    private sealed class Clock : TimeProvider, ISystemClock
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public DateTimeOffset UtcNow => _now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T Value { get; } = value;
        public T CurrentValue => Value;
        public T Get(string? name) => Value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class Handler : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;
        public TaskCompletionSource? Gate { get; set; }
        public bool FailNext { get; set; }
        public bool MalformedFailure { get; set; }
        public HttpStatusCode FailureStatus { get; set; } = HttpStatusCode.TooManyRequests;
        public RetryConditionHeaderValue? RetryAfter { get; set; }
        public bool MissingListNext { get; set; }
        public bool ThrowNext { get; set; }
        public bool RepeatCursor { get; set; }
        public string Tokens { get; set; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (Gate is not null)
                await Gate.Task.WaitAsync(ct);
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new HttpRequestException("Synthetic failure");
            }
            if (FailNext)
            {
                FailNext = false;
                var response = new HttpResponseMessage(FailureStatus)
                {
                    Content = new StringContent(MalformedFailure ? "invalid-json" :
                        """{"status":{"error_code":1008}}""", Encoding.UTF8, "application/json")
                };
                response.Headers.RetryAfter = RetryAfter;
                return response;
            }
            if (MissingListNext)
            {
                MissingListNext = false;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":{"error_code":0},"data":{}}""", Encoding.UTF8, "application/json")
                };
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var cursor = body.RootElement.TryGetProperty("nextPageIndex", out var value) ? value.GetString() : null;
            var next = cursor is null ? "cursor-2" : RepeatCursor ? cursor : cursor == "cursor-2" ? "cursor-3" : null;
            var tokens = System.Text.Json.Nodes.JsonNode.Parse(Tokens)!.AsArray();
            foreach (var token in tokens.OfType<System.Text.Json.Nodes.JsonObject>())
                if (!token.ContainsKey("pid"))
                    token["pid"] = 14;
            var json = JsonSerializer.Serialize(new
            {
                status = new { error_code = 0, timestamp = "2024-01-02T03:04:05Z" },
                data = new { leaderboardList = tokens, nextPageIndex = next,
                    lastUpdateTime = cursor is null ? "1700000000000" : "1700000060000" }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
