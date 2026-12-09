namespace BearTrap.CmcIntegration.Infrastructure.Telegram;

public sealed class CmcTelegramOptions
{
    public const string SectionName = "CmcTelegram";
    public bool Enabled { get; set; }
    public string BotToken { get; set; } = string.Empty;
    public string ProtectedProdChatId { get; set; } = string.Empty;
    public CmcTelegramDestination Prod { get; set; } = new();
    public CmcTelegramDestination Test { get; set; } = new();
    public CmcTelegramDestination Hackathon { get; set; } = new();
}

public sealed class CmcTelegramDestination
{
    public bool Enabled { get; set; }
    public string ChatId { get; set; } = string.Empty;
}

public sealed record CmcRoutedTelegramResult(IReadOnlyList<string> Destinations);
public sealed record CmcTelegramSendResult(string Status, long? MessageId = null, string? Error = null);
