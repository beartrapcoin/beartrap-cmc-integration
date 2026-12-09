using BearTrap.CmcIntegration.Data;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;
using BearTrap.CmcIntegration.Infrastructure.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.DependencyInjection;

public static class CmcServiceCollectionExtensions
{
    public static IServiceCollection AddCmcIntegration(
        this IServiceCollection services, IConfiguration configuration, string sqliteConnectionString)
    {
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContext<CmcDbContext>(options => options.UseSqlite(sqliteConnectionString));
        services.AddOptions<CmcApiOptions>().Bind(configuration.GetSection(CmcApiOptions.SectionName))
            .Validate(options => options.RequestsPerMinute > 0, "CMC request limit must be positive.").ValidateOnStart();
        services.Configure<CmcDiscoveryOptions>(configuration.GetSection(CmcDiscoveryOptions.SectionName));
        services.Configure<BuyingMomentumThresholds>(configuration.GetSection(BuyingMomentumThresholds.SectionName));
        services.AddOptions<CmcPublicScanOptions>().Bind(configuration.GetSection(CmcPublicScanOptions.SectionName))
            .Validate(options => options.IsValid, "Invalid public CMC scan limits.").ValidateOnStart();
        services.AddOptions<CmcAutomaticOptions>().Bind(configuration.GetSection(CmcAutomaticOptions.SectionName))
            .Validate(options => options.IntervalMinutes is >= 1 and <= 1440, "Invalid automatic interval.").ValidateOnStart();
        services.Configure<CmcCustodyOptions>(configuration.GetSection(CmcCustodyOptions.SectionName));
        services.Configure<CmcTelegramOptions>(configuration.GetSection(CmcTelegramOptions.SectionName));
        services.AddOptions<MarketIntegrityOptions>().Bind(configuration.GetSection(MarketIntegrityOptions.SectionName));
        services.AddSingleton<IValidateOptions<MarketIntegrityOptions>, MarketIntegrityOptionsValidator>();
        services.AddSingleton<CmcRequestRateLimiter>();
        ConfigureCmc(services.AddHttpClient<CmcDiscoveryClient>());
        ConfigureCmc(services.AddHttpClient<CmcKeyInfoClient>());
        ConfigureCmc(services.AddHttpClient(CmcIntegrityTransport.ClientName));
        services.AddHttpClient<CmcTelegramSender>(client =>
        {
            client.BaseAddress = new Uri("https://api.telegram.org/");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        services.AddSingleton<CmcOfflineMode>();
        services.AddSingleton<CmcDiscoveryService>();
        services.AddSingleton<ICmcDiscoveryActivityCache>(sp => sp.GetRequiredService<CmcDiscoveryService>());
        services.AddSingleton<CmcPublicScanBudgetStore>();
        services.AddSingleton<CmcAutomaticScanBudgetStore>();
        services.AddSingleton<BuyingMomentumScanner>();
        services.AddSingleton<FlapPortalCustodyVerifier>();
        services.AddSingleton<CmcAutomaticScannerDiagnostics>();
        services.TryAddSingleton<ICmcAutomaticCandidateProcessor, HostCandidateProcessor>();
        services.AddSingleton<CmcAutomaticScanner>();
        services.AddSingleton<ScannerTelegramDeliveryStore>();
        services.AddSingleton<CmcBudgetCoordinator>();
        services.AddSingleton<CmcUsageBudgetService>();
        services.AddSingleton<CmcIntegrityTransport>();
        services.AddSingleton<CmcTransactionsClient>();
        services.AddSingleton<CmcHoldersClient>();
        services.AddSingleton<CmcTokenDetailClient>();
        services.AddSingleton<CmcEvidenceService>();
        services.AddSingleton<CmcFixtureCaptureService>();
        services.AddSingleton<MarketIntegrityOfflineFixtureService>();
        services.AddSingleton<CmcMarketActivityEvidenceService>();
        services.AddSingleton<ICmcMarketActivityEvidenceService>(sp => sp.GetRequiredService<CmcMarketActivityEvidenceService>());
        services.AddSingleton<CmcHolderNormalizer>();
        services.AddSingleton<CmcTransactionNormalizer>();
        return services;
    }

    public static IServiceCollection AddCmcAutomaticWorker(this IServiceCollection services)
    {
        services.AddHostedService<CmcAutomaticScannerHostedService>();
        return services;
    }

    private static void ConfigureCmc(IHttpClientBuilder builder) =>
        builder.ConfigureHttpClient(client =>
        {
            client.BaseAddress = new Uri("https://pro-api.coinmarketcap.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RedactLoggedHeaders(["X-CMC_PRO_API_KEY"]);
}
