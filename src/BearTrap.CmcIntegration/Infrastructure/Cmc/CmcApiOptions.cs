namespace BearTrap.CmcIntegration.Infrastructure.Cmc;

public sealed class CmcApiOptions
{
    public const string SectionName = "CmcDiscovery";
    public string ApiKey { get; set; } = string.Empty;
    public int RequestsPerMinute { get; set; } = 500;
}
