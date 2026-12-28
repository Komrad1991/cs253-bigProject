namespace TelegramMailMcp.Integrations;

public sealed record TelegramBotInfo(
    long Id,
    bool IsBot,
    string FirstName,
    string? LastName,
    string? Username);

public sealed record TelegramChatInfo(
    long Id,
    string Type,
    string? Title,
    string? Username,
    string? FirstName,
    string? LastName);

public sealed record TelegramIncomingMessage(
    long UpdateId,
    string UpdateType,
    long MessageId,
    long ChatId,
    string ChatType,
    string? ChatTitle,
    long? FromId,
    string? FromUsername,
    string? FromName,
    DateTimeOffset Date,
    string Text)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanReply { get; init; }
}

public sealed record TelegramUpdatesResult(
    int UpdateCount,
    long? NextOffset,
    IReadOnlyList<TelegramIncomingMessage> Updates);

public sealed record TelegramSendResult(
    long MessageId,
    long ChatId,
    DateTimeOffset? Date,
    string? Text);
