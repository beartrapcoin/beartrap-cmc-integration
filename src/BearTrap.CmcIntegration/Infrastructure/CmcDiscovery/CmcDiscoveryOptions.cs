namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public sealed class CmcDiscoveryOptions
{
    public const string SectionName = "CmcDiscovery";

    public bool Enabled { get; set; }
    public bool ShowHackathonAnnouncement { get; set; } = true;
    public int CacheTtlSeconds { get; set; } = 60;
}
