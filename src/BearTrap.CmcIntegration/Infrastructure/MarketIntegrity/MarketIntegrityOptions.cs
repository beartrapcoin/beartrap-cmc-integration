using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class MarketIntegrityOptions
{
    public const string SectionName = "MarketIntegrity";
    public bool Enabled { get; set; }
    public int DailyCreditLimit { get; set; } = 200;
    public int HolderCacheMinutes { get; set; } = 60;
    public int TransactionCacheMinutes { get; set; } = 15;
    public int DefaultTransactionCount { get; set; } = 100;
    public int MaxTransactionEvents { get; set; } = 400;
    public int RateLimitCooldownSeconds { get; set; } = 60;
    public int MaxResponseBytes { get; set; } = 2 * 1024 * 1024;
    public int RequestTimeoutSeconds { get; set; } = 15;
    public Dictionary<string, string> KnownServices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public MarketIntegrityOfflineFixtureOptions OfflineFixtures { get; set; } = new();
    public MarketIntegrityFixtureCaptureOptions FixtureCapture { get; set; } = new();
}

public sealed class MarketIntegrityOfflineFixtureOptions
{
    public bool Enabled { get; set; }
    public string FixtureDirectory { get; set; } = string.Empty;
}

public sealed class MarketIntegrityFixtureCaptureOptions
{
    public bool Enabled { get; set; }
}

public sealed class MarketIntegrityOptionsValidator : IValidateOptions<MarketIntegrityOptions>
{
    public static MarketIntegrityOptions GetValidated(IOptionsMonitor<MarketIntegrityOptions> monitor)
    {
        var current = monitor.CurrentValue;
        var result = new MarketIntegrityOptionsValidator().Validate(Options.DefaultName, current);
        if (result.Failed)
            throw new OptionsValidationException(Options.DefaultName, typeof(MarketIntegrityOptions), result.Failures);
        return current;
    }

    public ValidateOptionsResult Validate(string? name, MarketIntegrityOptions options)
    {
        var errors = new List<string>();
        if (options.DailyCreditLimit <= 0) errors.Add("DailyCreditLimit must be positive.");
        if (options.HolderCacheMinutes is < 1 or > 10080) errors.Add("HolderCacheMinutes must be between 1 and 10080.");
        if (options.TransactionCacheMinutes is < 1 or > 10080) errors.Add("TransactionCacheMinutes must be between 1 and 10080.");
        if (options.MaxTransactionEvents is < 1 or > 400) errors.Add("MaxTransactionEvents must be between 1 and 400.");
        if (options.DefaultTransactionCount < 1 || options.DefaultTransactionCount > options.MaxTransactionEvents)
            errors.Add("DefaultTransactionCount must be positive and no greater than MaxTransactionEvents.");
        if (options.RateLimitCooldownSeconds is < 1 or > 86400) errors.Add("RateLimitCooldownSeconds must be between 1 and 86400.");
        if (options.MaxResponseBytes is < 1024 or > 8 * 1024 * 1024) errors.Add("MaxResponseBytes must be between 1024 and 8388608.");
        if (options.RequestTimeoutSeconds is < 1 or > 120) errors.Add("RequestTimeoutSeconds must be between 1 and 120.");
        if (options.KnownServices is null ||
            options.KnownServices.Any(entry => !CmcEvidenceInput.IsAddress(Domain.TokenAddressNormalizer.NormalizeAddress(entry.Key)) ||
                string.IsNullOrWhiteSpace(entry.Value)) ||
            options.KnownServices.Keys.Select(Domain.TokenAddressNormalizer.NormalizeAddress)
                .Distinct(StringComparer.Ordinal).Count() != options.KnownServices.Count)
            errors.Add("KnownServices must map unique BNB Chain addresses to nonempty trusted service names.");
        if (options.OfflineFixtures is null) errors.Add("OfflineFixtures settings are required.");
        if (options.FixtureCapture is null) errors.Add("FixtureCapture settings are required.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
