namespace Webezida.Services;

public sealed record TelegramOptions(
    bool Enabled,
    string Mode,
    string BotToken,
    string ChatId,
    string PublicBaseUrl,
    int PollSeconds,
    int MaxAttempts,
    int RetrySeconds,
    int TimeoutSeconds)
{
    public bool IsTest => string.Equals(Mode, Models.TelegramPublicationModes.Test, StringComparison.Ordinal);
    public bool IsAutomatic => string.Equals(Mode, Models.TelegramPublicationModes.Automatic, StringComparison.Ordinal);
    public bool HasCredentials => !string.IsNullOrWhiteSpace(BotToken) && !string.IsNullOrWhiteSpace(ChatId);
    public bool IsConfiguredForSending => Enabled && (IsTest || (IsAutomatic && HasCredentials));

    public static TelegramOptions From(IConfiguration cfg)
    {
        var mode = (cfg["Telegram:Mode"] ?? Models.TelegramPublicationModes.Disabled).Trim().ToLowerInvariant();
        if (mode is not (Models.TelegramPublicationModes.Disabled or Models.TelegramPublicationModes.Test or Models.TelegramPublicationModes.Automatic))
            mode = Models.TelegramPublicationModes.Disabled;

        var enabled = cfg.GetValue("Telegram:Enabled", false);
        var token = (cfg["Telegram:BotToken"] ?? cfg["Telegram:Token"] ?? "").Trim();
        var chat = (cfg["Telegram:ChatId"] ?? cfg["Telegram:ChannelId"] ?? "").Trim();
        var baseUrl = (cfg["Telegram:PublicBaseUrl"] ?? cfg["Site:PublicBaseUrl"] ?? "").Trim().TrimEnd('/');
        var poll = Math.Clamp(cfg.GetValue("Telegram:PollSeconds", 30), 5, 3600);
        var attempts = Math.Clamp(cfg.GetValue("Telegram:MaxAttempts", 5), 1, 12);
        var retry = Math.Clamp(cfg.GetValue("Telegram:RetrySeconds", 30), 5, 3600);
        var timeout = Math.Clamp(cfg.GetValue("Telegram:TimeoutSeconds", 30), 5, 120);
        return new TelegramOptions(enabled, mode, token, chat, baseUrl, poll, attempts, retry, timeout);
    }
}
