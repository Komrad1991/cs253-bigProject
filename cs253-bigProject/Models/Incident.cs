namespace TelegramMailMcp.Models;

public sealed record Incident(
    long Id,
    string Title,
    string Description,
    string Category,
    string ServiceName,
    string AffectedScope,
    string ServiceStatus,
    string Priority,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool NotificationRequired,
    DateTimeOffset? NotificationSentAt,
    string? ClipsRule,
    IReadOnlyList<string> ClipsReasons,
    string? ReportedBy,
    string DeduplicationKey)
{
    public bool IsOpen => IncidentValues.IsOpenStatus(Status);
}

public sealed record NewIncident(
    string Title,
    string Description,
    string Category,
    string ServiceName,
    string AffectedScope,
    string ServiceStatus,
    string Priority,
    string ClipsRule,
    IReadOnlyList<string> ClipsReasons,
    bool NotificationRequired,
    string? ReportedBy,
    string DeduplicationKey);

public sealed record IncidentHistoryEntry(
    long Id,
    long IncidentId,
    string Field,
    string? OldValue,
    string? NewValue,
    DateTimeOffset ChangedAt,
    string ChangedBy,
    string? Comment);

public sealed record IncidentFilters(
    string? Priority = null,
    string? Category = null,
    string? Status = null,
    string? ServiceName = null,
    bool OpenOnly = false,
    int Limit = 20);

public sealed record IncidentReportCounts(
    int NewCount,
    int ClosedCount,
    int OpenCount,
    int CriticalCount,
    int HighCount);

public sealed record IncidentReport(
    DateTimeOffset From,
    DateTimeOffset To,
    IncidentReportCounts Counts,
    IReadOnlyDictionary<string, int> ByCategory,
    IReadOnlyDictionary<string, int> ByPriority,
    IReadOnlyDictionary<string, int> ByStatus,
    IReadOnlyList<Incident> Attention);
