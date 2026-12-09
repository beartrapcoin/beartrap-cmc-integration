namespace BearTrap.CmcIntegration.Data.Entities;

public sealed class ScannerTelegramDeliveryEntity
{
    public string AlertSource { get; set; } = string.Empty;
    public string AlertIdentity { get; set; } = string.Empty;
    public string DestinationChatId { get; set; } = string.Empty;
    public string State { get; set; } = ScannerTelegramDeliveryState.Pending;
    public int AttemptCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? NextAttemptAtUtc { get; set; }
    public string? ClaimId { get; set; }
    public long? MessageId { get; set; }
    public string? LastError { get; set; }
}

public static class ScannerTelegramDeliveryState
{
    public const string Pending = "Pending";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
    public const string Uncertain = "Uncertain";
}
