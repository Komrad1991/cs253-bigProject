using System.Text.Json.Serialization;

namespace TelegramMailMcp.Clips;

/// <summary>Structured facts passed to CLIPS. Priority is deliberately absent.</summary>
public sealed record ClipsFacts(
    string Title,
    string Description,
    string Category,
    string ServiceName,
    string AffectedScope,
    string ServiceStatus,
    bool CriticalService,
    string ReportedAt);

/// <summary>The complete result returned by the CLIPS expert system.</summary>
public sealed record ClipsDecision(
    [property: JsonPropertyName("priority")] string Priority,
    [property: JsonPropertyName("notify_required")] bool NotifyRequired,
    [property: JsonPropertyName("notify_reason")] string NotifyReason,
    [property: JsonPropertyName("requires_clarification")] bool RequiresClarification,
    [property: JsonPropertyName("clarification_reason")] string ClarificationReason,
    [property: JsonPropertyName("auto_process")] bool AutoProcess,
    [property: JsonPropertyName("auto_process_reason")] string AutoProcessReason,
    [property: JsonPropertyName("requires_admin")] bool RequiresAdmin,
    [property: JsonPropertyName("admin_reason")] string AdminReason,
    [property: JsonPropertyName("reasons")] IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("priority_rule")] string PriorityRule,
    [property: JsonPropertyName("matched_rules")] IReadOnlyList<string> MatchedRules);

internal sealed record ClipsRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] object Params);

internal sealed record ClipsClassifyParams(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("service_name")] string ServiceName,
    [property: JsonPropertyName("affected_scope")] string AffectedScope,
    [property: JsonPropertyName("service_status")] string ServiceStatus,
    [property: JsonPropertyName("critical_service")] bool CriticalService,
    [property: JsonPropertyName("reported_at")] string ReportedAt);
