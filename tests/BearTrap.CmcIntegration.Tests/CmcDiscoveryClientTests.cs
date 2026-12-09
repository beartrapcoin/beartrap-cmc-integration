using System.Net;
using System.Text;
using System.Text.Json;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BearTrap.CmcIntegration.Tests;

public sealed class CmcDiscoveryClientTests
{
    [Theory]
    [InlineData("trending", "all")]
    [InlineData("boosted", "onlyBoost")]
    public async Task TrendingAndBoosted_FirstPageMatchesKnownWorkingRequest(string feed, string boost)
    {
        var handler = new Handler("""
            {"status":{"error_code":0,"elapsed":12,"credit_count":1},
             "data":{"leaderboardList":[{"n":"Token","pid":14}],"nextPageIndex":"next-cursor"}}
            """);
        var client = Client(handler);
        var query = new CmcDiscoveryQuery { PageSize = 20 };

        var result = feed == "trending"
            ? await client.GetTrendingTokensAsync(query)
            : await client.GetBoostedTokensAsync(query);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, result.HttpStatus);
        Assert.Equal(0, result.Status!.ErrorCode);
        Assert.Equal(1, result.Status.CreditCount);
        Assert.Equal("next-cursor", result.Data!.NextPageIndex);
        Assert.Equal("Token", Assert.Single(result.Data.LeaderboardList!).Name);
        Assert.Equal("/v1/dex/tokens/trending/list", handler.Path);
        using var request = JsonDocument.Parse(handler.Body!);
        var root = request.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal("14", root.GetProperty("platformIds").GetString());
        Assert.Equal("24h", root.GetProperty("interval").GetString());
        Assert.Equal(20, root.GetProperty("pageSize").GetInt32());
        var filter = root.GetProperty("filter");
        Assert.Single(filter.EnumerateObject());
        Assert.Equal(boost, filter.GetProperty("boostType").GetString());
    }

    [Theory]
    [InlineData("new", "/v1/dex/new/list", null)]
    [InlineData("trending", "/v1/dex/tokens/trending/list", "all")]
    [InlineData("boosted", "/v1/dex/tokens/trending/list", "onlyBoost")]
    public async Task Discovery_UsesBnbCursorFiltersAndReadsUtf8(string feed, string path, string? boost)
    {
        var handler = new Handler("""
            {"data":{"leaderboardList":[{"n":"熊猫 🚀","sym":"熊","pid":14,"addr":"0x123",
              "mcap":null,"liqUsd":"123.45","unknownField":"preserved"}],
              "total":"42","nextPageIndex":"next-cursor","hasNextPage":true},
             "status":{"error_code":0,"elapsed":12,"credit_count":2,"timestamp":"2026-01-01T00:00:00Z"}}
            """);
        var client = Client(handler);
        var query = new CmcDiscoveryQuery
        {
            NextPageIndex = "cursor", PageSize = 25, MinMarketCap = 100,
            MaxMarketCap = 200, MinLiquidity = 10, MaxLiquidity = 20
        };
        var result = feed switch
        {
            "new" => await client.GetNewTokensAsync(query),
            "trending" => await client.GetTrendingTokensAsync(query),
            _ => await client.GetBoostedTokensAsync(query)
        };

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, result.HttpStatus);
        Assert.True(result.ResponseTime >= TimeSpan.Zero);
        Assert.Equal(2, result.Status!.CreditCount);
        Assert.Equal(12, result.Status.Elapsed);
        Assert.Equal("next-cursor", result.Data!.NextPageIndex);
        Assert.Equal("42", result.Data.Total!.Value.GetString());
        var token = Assert.Single(result.Data.LeaderboardList!);
        Assert.Equal("熊猫 🚀", token.Name);
        Assert.Null(token.MarketCap);
        Assert.Equal("123.45", token.LiquidityUsd);
        Assert.Equal("preserved", token.AdditionalFields!["unknownField"].GetString());
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(path, handler.Path);
        Assert.Equal("test-only-key", handler.ApiKey);
        using var request = JsonDocument.Parse(handler.Body!);
        var root = request.RootElement;
        Assert.Equal("14", root.GetProperty("platformIds").GetString());
        Assert.Equal("cursor", root.GetProperty("nextPageIndex").GetString());
        Assert.Equal(25, root.GetProperty("pageSize").GetInt32());
        if (boost is null)
            Assert.False(root.TryGetProperty("interval", out _));
        else
            Assert.Equal("24h", root.GetProperty("interval").GetString());
        var filter = root.GetProperty("filter");
        Assert.Equal(100m, filter.GetProperty("minMarketCap").GetDecimal());
        Assert.Equal(200m, filter.GetProperty("maxMarketCap").GetDecimal());
        Assert.Equal(10m, filter.GetProperty("minLiquidity").GetDecimal());
        Assert.Equal(20m, filter.GetProperty("maxLiquidity").GetDecimal());
        if (boost is null)
            Assert.False(filter.TryGetProperty("boostType", out _));
        else
            Assert.Equal(boost, filter.GetProperty("boostType").GetString());
    }

    [Fact]
    public async Task DisabledOrMisconfigured_DoesNotSendRequest()
    {
        var options = new Monitor(new CmcDiscoveryOptions());
        var handler = new Handler("{}");
        var client = Client(handler, options);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetNewTokensAsync(new()));
        options.CurrentValue.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetNewTokensAsync(new()));
        var apiOptions = new ApiMonitor(new CmcApiOptions { ApiKey = "test-only-key" });
        client = Client(handler, options, apiOptions);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetNewTokensAsync(new() { MinLiquidity = 2, MaxLiquidity = 1 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetNewTokensAsync(new() { PageSize = 0 }));
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("trending")]
    [InlineData("boosted")]
    public async Task ProviderAndHttpErrors_ExposeStatusAndNeverReturnSuccessData(string feed)
    {
        var handler = new Handler("""
            {"status":{"error_code":1008,"error_message":"quota exceeded","credit_count":0,"elapsed":5},
             "data":{"leaderboardList":[]}}
            """, HttpStatusCode.TooManyRequests);
        var client = Client(handler);
        var result = feed == "trending"
            ? await client.GetTrendingTokensAsync(new())
            : await client.GetBoostedTokensAsync(new());
        Assert.False(result.IsSuccess);
        Assert.Equal(HttpStatusCode.TooManyRequests, result.HttpStatus);
        Assert.Equal(1008, result.Status!.ErrorCode);
        Assert.Equal("quota exceeded", result.Status.ErrorMessage);
        Assert.Equal(0, result.Status.CreditCount);
        Assert.Null(result.Data);
        Assert.NotNull(result.Error);

        var apiError = await Client(new Handler("""
            {"status":{"error_code":1001,"credit_count":1},"data":{"leaderboardList":[]}}
            """)).GetNewTokensAsync(new());
        Assert.False(apiError.IsSuccess);
        Assert.Equal(1001, apiError.Status!.ErrorCode);
        Assert.Null(apiError.Data);
    }

    [Fact]
    public async Task InvalidEnvelopeAndHttpError_AreFailures()
    {
        var missingStatus = await Client(new Handler("""{"data":{"leaderboardList":[]}}""")).GetNewTokensAsync(new());
        Assert.False(missingStatus.IsSuccess);
        var badGateway = await Client(new Handler("not json", HttpStatusCode.BadGateway)).GetNewTokensAsync(new());
        Assert.False(badGateway.IsSuccess);
        Assert.Equal(HttpStatusCode.BadGateway, badGateway.HttpStatus);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("trending")]
    [InlineData("boosted")]
    public async Task Discovery_IsolatesInvalidTokensAndLogsReasons(string feed)
    {
        var logger = new RecordingDiagnosticsLogger<CmcDiscoveryClient>();
        var client = Client(new Handler("""
            {"status":{"error_code":0},"data":{"leaderboardList":[
              {"pid":14,"n":"first"}, {"n":"missing","plt":"BNB Smart Chain (BEP20)"},
              {"pid":null}, {"pid":1,"plt":"BNB Smart Chain (BEP20)"},
              {"pid":"invalid"}, {"pid":{}}, {"pid":14,"PID":14},
              {"pid":14,"hld":{}}, null, {"pid":"14","n":"last"}],
              "nextPageIndex":"next","hasNextPage":true}}
            """), logger: logger);
        var result = feed switch
        {
            "new" => await client.GetNewTokensAsync(new()),
            "trending" => await client.GetTrendingTokensAsync(new()),
            _ => await client.GetBoostedTokensAsync(new())
        };

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "first", "last" }, result.Data!.LeaderboardList!.Select(token => token.Name));
        Assert.Equal("next", result.Data.NextPageIndex);
        Assert.Equal(8, result.RejectedTokenCount);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(8, warning.Fields["RejectedCount"]);
        Assert.Equal(2, warning.Fields["MissingPlatform"]);
        Assert.Equal(1, warning.Fields["NonBnbPlatform"]);
        Assert.Equal(3, warning.Fields["MalformedPlatform"]);
        Assert.Equal(2, warning.Fields["MalformedToken"]);
    }

    [Fact]
    public async Task Discovery_AllInvalidTokens_ReturnsEmptySuccessfulPage()
    {
        var result = await Client(new Handler("""
            {"status":{"error_code":0},"data":{"leaderboardList":[{"pid":null},{"pid":1},{"pid":"oops"}],
             "nextPageIndex":"next","hasNextPage":true}}
            """)).GetNewTokensAsync(new());
        Assert.True(result.IsSuccess);
        Assert.Empty(result.Data!.LeaderboardList!);
        Assert.Equal(3, result.RejectedTokenCount);
        Assert.Equal("next", result.Data.NextPageIndex);
        Assert.True(result.Data.HasNextPage);
    }

    [Theory]
    [InlineData("""{"status":{"error_code":0},"data":{"leaderboardList":[{"pid":14}""")]
    [InlineData("""{"status":{"error_code":0},"data":{"leaderboardList":{}}}""")]
    public async Task Discovery_MalformedSuccessJson_StillThrows(string json)
    {
        var client = Client(new Handler(json));
        await Assert.ThrowsAsync<JsonException>(() => client.GetNewTokensAsync(new()));
    }

    [Fact]
    public async Task Discovery_CancelledRequest_DoesNotSend()
    {
        var handler = new Handler("{}");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).GetNewTokensAsync(new(), cts.Token));
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task TrendingPage_WithNumericTotalAndNullOptionals_IsReadable()
    {
        var handler = new Handler("""
            {"data":{"total":23,"currentPage":2,"pageSize":10,"nextPageIndex":null,
              "leaderboardList":[{"n":null,"sym":null,"pid":14,"mcap":null}]},
             "status":{"error_code":0,"elapsed":null,"credit_count":null}}
            """);
        var result = await Client(handler).GetTrendingTokensAsync(new());
        Assert.True(result.IsSuccess);
        Assert.Equal(23, result.Data!.Total!.Value.GetInt32());
        Assert.Equal(2, result.Data.CurrentPage);
        Assert.Null(result.Data.NextPageIndex);
        Assert.Null(Assert.Single(result.Data.LeaderboardList!).Name);
        Assert.Null(result.Status!.CreditCount);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.False(request.RootElement.TryGetProperty("nextPageIndex", out _));
        Assert.False(request.RootElement.TryGetProperty("pageSize", out _));
        Assert.False(request.RootElement.GetProperty("filter").TryGetProperty("minMarketCap", out _));
    }

    private static CmcDiscoveryClient Client(Handler handler, Monitor? options = null, ApiMonitor? apiOptions = null,
        ILogger<CmcDiscoveryClient>? logger = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") },
            options ?? new Monitor(new CmcDiscoveryOptions { Enabled = true }),
            apiOptions ?? new ApiMonitor(new CmcApiOptions { ApiKey = options is null ? "test-only-key" : string.Empty }),
            logger ?? NullLogger<CmcDiscoveryClient>.Instance);

    private sealed class Monitor(CmcDiscoveryOptions options) : IOptionsMonitor<CmcDiscoveryOptions>
    {
        public CmcDiscoveryOptions CurrentValue => options;
        public CmcDiscoveryOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<CmcDiscoveryOptions, string?> listener) => null;
    }

    private sealed class ApiMonitor(CmcApiOptions options) : IOptionsMonitor<CmcApiOptions>
    {
        public CmcApiOptions CurrentValue => options;
        public CmcApiOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<CmcApiOptions, string?> listener) => null;
    }

    private sealed class Handler(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }
        public string? ApiKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(ct);
            ApiKey = request.Headers.GetValues("X-CMC_PRO_API_KEY").Single();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
