namespace TelegramMailMcp.Integrations;

public sealed record EmailFolderInfo(string Name, IReadOnlyList<string> Attributes);

public sealed record EmailFoldersResult(IReadOnlyList<EmailFolderInfo> Folders);

public sealed record EmailSummary(
    uint Uid,
    string? From,
    string? Subject,
    DateTimeOffset? Date,
    bool IsSeen,
    bool IsFlagged,
    long? SizeBytes);

public sealed record EmailListResult(
    string Folder,
    int TotalMatched,
    int Returned,
    IReadOnlyList<EmailSummary> Messages);

public sealed record EmailAttachmentInfo(string FileName, string ContentType);

public sealed record EmailContent(
    string Folder,
    uint Uid,
    string? From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string? Subject,
    DateTimeOffset? Date,
    string? MessageId,
    string Body,
    string BodyFormat,
    bool BodyTruncated,
    IReadOnlyList<EmailAttachmentInfo> Attachments);

public sealed record EmailSendResult(
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string? MessageId,
    string Status);
