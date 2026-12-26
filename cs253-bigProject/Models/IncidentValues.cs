namespace TelegramMailMcp.Models;

/// <summary>Canonical incident values shared by validation, CLIPS input and SQLite.</summary>
public static class IncidentValues
{
    public static readonly string[] Categories =
        ["Network", "Server", "Database", "Application", "Hardware", "Access", "Other"];

    public static readonly string[] AffectedScopes =
        ["single_user", "several_users", "team", "whole_service", "unknown"];

    public static readonly string[] ServiceStatuses =
        ["operational", "degraded", "unavailable", "intermittent", "unknown"];

    public static readonly string[] Priorities =
        ["LOW", "MEDIUM", "HIGH", "CRITICAL", "NEEDS_TRIAGE"];

    public static readonly string[] Statuses =
        ["NEW", "IN_PROGRESS", "RESOLVED", "CLOSED"];

    public const string New = "NEW";
    public const string InProgress = "IN_PROGRESS";
    public const string Resolved = "RESOLVED";
    public const string Closed = "CLOSED";

    public const string Low = "LOW";
    public const string Medium = "MEDIUM";
    public const string High = "HIGH";
    public const string Critical = "CRITICAL";
    public const string NeedsTriage = "NEEDS_TRIAGE";

    public static bool TryNormalize(string? value, string[] allowed, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        foreach (var candidate in allowed)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                normalized = candidate;
                return true;
            }
        }

        return false;
    }

    public static string NormalizeCategory(string? value)
    {
        if (!TryNormalize(value, Categories, out var normalized))
        {
            throw new ArgumentException($"Недопустимая категория. Допустимо: {string.Join(", ", Categories)}.");
        }

        return normalized;
    }

    public static string NormalizeScope(string? value)
    {
        if (!TryNormalize(value, AffectedScopes, out var normalized))
        {
            throw new ArgumentException($"Недопустимый масштаб. Допустимо: {string.Join(", ", AffectedScopes)}.");
        }

        return normalized;
    }

    public static string NormalizeServiceStatus(string? value)
    {
        if (!TryNormalize(value, ServiceStatuses, out var normalized))
        {
            throw new ArgumentException($"Недопустимое состояние сервиса. Допустимо: {string.Join(", ", ServiceStatuses)}.");
        }

        return normalized;
    }

    public static string NormalizeStatus(string? value)
    {
        if (!TryNormalize(value, Statuses, out var normalized))
        {
            throw new ArgumentException($"Недопустимый статус. Допустимо: {string.Join(", ", Statuses)}.");
        }

        return normalized;
    }

    public static string NormalizePriority(string? value)
    {
        if (!TryNormalize(value, Priorities, out var normalized))
        {
            throw new ArgumentException($"Недопустимый приоритет. Допустимо: {string.Join(", ", Priorities)}.");
        }

        return normalized;
    }

    public static bool IsOpenStatus(string status) =>
        !string.Equals(status, Closed, StringComparison.OrdinalIgnoreCase);

    /// <summary>Allowed status graph. Unknown or forbidden transitions are rejected.</summary>
    public static IReadOnlySet<string> AllowedNextStatuses(string current) =>
        current.ToUpperInvariant() switch
        {
            New => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { InProgress, Closed },
            InProgress => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Resolved, Closed },
            Resolved => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Closed, InProgress },
            Closed => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };

    public static bool IsAllowedTransition(string from, string to) =>
        AllowedNextStatuses(from).Contains(to);

    public static string DeduplicationKey(string title, string serviceName)
    {
        static string Fold(string value)
        {
            var builder = new System.Text.StringBuilder(value.Length);
            var pendingSpace = false;
            foreach (var symbol in value.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(symbol))
                {
                    if (pendingSpace && builder.Length > 0)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(symbol);
                    pendingSpace = false;
                }
                else if (char.IsWhiteSpace(symbol) || char.IsPunctuation(symbol))
                {
                    pendingSpace = true;
                }
            }

            return builder.ToString();
        }

        return $"{Fold(title)}|{Fold(serviceName)}";
    }
}
