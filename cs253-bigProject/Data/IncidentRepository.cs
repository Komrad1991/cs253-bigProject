using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Models;

namespace TelegramMailMcp.Data;

/// <summary>SQLite persistence for incidents, status history and notification bookkeeping.</summary>
public sealed class IncidentRepository
{
    private const int SchemaVersion = 1;
    private readonly string _connectionString;

    public IncidentRepository(IncidentConfig config)
    {
        DatabasePath = config.DatabasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken);
        await ExecuteAsync(connection, "PRAGMA busy_timeout=5000;", cancellationToken);
        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;", cancellationToken);

        var version = Convert.ToInt32(
            await ExecuteScalarAsync(connection, "PRAGMA user_version;", cancellationToken),
            CultureInfo.InvariantCulture);

        if (version > SchemaVersion)
        {
            throw new InvalidOperationException(
                $"База данных {Path.GetFileName(DatabasePath)} создана более новой версией схемы ({version}).");
        }

        if (version == 0)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteAsync(connection, """
                CREATE TABLE IF NOT EXISTS Incidents (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Description TEXT NOT NULL,
                    Category TEXT NOT NULL,
                    ServiceName TEXT NOT NULL DEFAULT '',
                    AffectedScope TEXT NOT NULL,
                    ServiceStatus TEXT NOT NULL,
                    Priority TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    NotificationRequired INTEGER NOT NULL DEFAULT 0,
                    NotificationSentAt TEXT NULL,
                    NotificationMessageId INTEGER NULL,
                    ClipsRule TEXT NULL,
                    ClipsReasons TEXT NOT NULL DEFAULT '[]',
                    ReportedBy TEXT NULL,
                    DeduplicationKey TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS IX_Incidents_Status ON Incidents(Status);
                CREATE INDEX IF NOT EXISTS IX_Incidents_Priority ON Incidents(Priority);
                CREATE INDEX IF NOT EXISTS IX_Incidents_Dedup ON Incidents(DeduplicationKey, Status);
                CREATE INDEX IF NOT EXISTS IX_Incidents_CreatedAt ON Incidents(CreatedAt);

                CREATE TABLE IF NOT EXISTS IncidentHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    IncidentId INTEGER NOT NULL REFERENCES Incidents(Id) ON DELETE CASCADE,
                    Field TEXT NOT NULL,
                    OldValue TEXT NULL,
                    NewValue TEXT NULL,
                    ChangedAt TEXT NOT NULL,
                    ChangedBy TEXT NOT NULL,
                    Comment TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_IncidentHistory_Incident ON IncidentHistory(IncidentId);
                CREATE INDEX IF NOT EXISTS IX_IncidentHistory_Field ON IncidentHistory(Field, NewValue, ChangedAt);

                CREATE TABLE IF NOT EXISTS Meta (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                PRAGMA user_version = 1;
                """, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task<Incident> CreateAsync(NewIncident incident, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = Format(now);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO Incidents
                    (Title, Description, Category, ServiceName, AffectedScope, ServiceStatus,
                     Priority, Status, CreatedAt, UpdatedAt, NotificationRequired, ClipsRule,
                     ClipsReasons, ReportedBy, DeduplicationKey)
                VALUES
                    (@title, @description, @category, @service, @scope, @serviceStatus,
                     @priority, @status, @created, @updated, @notify, @rule,
                     @reasons, @reportedBy, @dedupKey);
                """;
            command.Parameters.AddWithValue("@title", incident.Title);
            command.Parameters.AddWithValue("@description", incident.Description);
            command.Parameters.AddWithValue("@category", incident.Category);
            command.Parameters.AddWithValue("@service", incident.ServiceName);
            command.Parameters.AddWithValue("@scope", incident.AffectedScope);
            command.Parameters.AddWithValue("@serviceStatus", incident.ServiceStatus);
            command.Parameters.AddWithValue("@priority", incident.Priority);
            command.Parameters.AddWithValue("@status", IncidentValues.New);
            command.Parameters.AddWithValue("@created", timestamp);
            command.Parameters.AddWithValue("@updated", timestamp);
            command.Parameters.AddWithValue("@notify", incident.NotificationRequired ? 1 : 0);
            command.Parameters.AddWithValue("@rule", (object?)incident.ClipsRule ?? DBNull.Value);
            command.Parameters.AddWithValue("@reasons", JsonSerializer.Serialize(incident.ClipsReasons));
            command.Parameters.AddWithValue("@reportedBy", (object?)incident.ReportedBy ?? DBNull.Value);
            command.Parameters.AddWithValue("@dedupKey", incident.DeduplicationKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        long id;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "SELECT last_insert_rowid();";
            var inserted = await command.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("SQLite не вернул идентификатор инцидента.");
            id = Convert.ToInt64(inserted, CultureInfo.InvariantCulture);
        }

        await InsertHistoryAsync(
            connection,
            (SqliteTransaction)transaction,
            id,
            "Status",
            null,
            IncidentValues.New,
            timestamp,
            "system",
            "Инцидент зарегистрирован",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new Incident(
            id,
            incident.Title,
            incident.Description,
            incident.Category,
            incident.ServiceName,
            incident.AffectedScope,
            incident.ServiceStatus,
            incident.Priority,
            IncidentValues.New,
            now,
            now,
            incident.NotificationRequired,
            null,
            incident.ClipsRule,
            incident.ClipsReasons,
            incident.ReportedBy,
            incident.DeduplicationKey);
    }

    public async Task<Incident?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"{SelectIncidentSql} WHERE Id = @id;";
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadIncident(reader) : null;
    }

    public async Task<IReadOnlyList<Incident>> ListAsync(
        IncidentFilters filters,
        CancellationToken cancellationToken = default)
    {
        var where = new List<string>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        if (!string.IsNullOrWhiteSpace(filters.Priority))
        {
            where.Add("Priority = @priority");
            command.Parameters.AddWithValue("@priority", filters.Priority);
        }

        if (!string.IsNullOrWhiteSpace(filters.Category))
        {
            where.Add("Category = @category");
            command.Parameters.AddWithValue("@category", filters.Category);
        }

        if (!string.IsNullOrWhiteSpace(filters.Status))
        {
            where.Add("Status = @status");
            command.Parameters.AddWithValue("@status", filters.Status);
        }

        if (!string.IsNullOrWhiteSpace(filters.ServiceName))
        {
            where.Add("lower(ServiceName) = lower(@service)");
            command.Parameters.AddWithValue("@service", filters.ServiceName.Trim());
        }

        if (filters.OpenOnly)
        {
            where.Add("Status <> 'CLOSED'");
        }

        var limit = Math.Clamp(filters.Limit, 1, 200);
        command.CommandText =
            $"{SelectIncidentSql}{(where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : string.Empty)} " +
            "ORDER BY CreatedAt DESC LIMIT @limit;";
        command.Parameters.AddWithValue("@limit", limit);

        var incidents = new List<Incident>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            incidents.Add(ReadIncident(reader));
        }

        return incidents;
    }

    public async Task<Incident?> FindActiveDuplicateAsync(
        string deduplicationKey,
        DateTimeOffset createdAfter,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {SelectIncidentSql}
            WHERE DeduplicationKey = @key
              AND Status IN ('NEW', 'IN_PROGRESS')
              AND CreatedAt >= @after
            ORDER BY CreatedAt DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@key", deduplicationKey);
        command.Parameters.AddWithValue("@after", Format(createdAfter));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadIncident(reader) : null;
    }

    public async Task<Incident?> UpdateStatusAsync(
        long id,
        string newStatus,
        string changedBy,
        string? comment,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = Format(now);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        string currentStatus;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT Status FROM Incidents WHERE Id = @id;";
            read.Parameters.AddWithValue("@id", id);
            var value = await read.ExecuteScalarAsync(cancellationToken);
            if (value is null || value is DBNull)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            currentStatus = Convert.ToString(value, CultureInfo.InvariantCulture)!;
        }

        if (!IncidentValues.IsAllowedTransition(currentStatus, newStatus))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new InvalidOperationException(
                $"Недопустимый переход статуса {currentStatus} → {newStatus}.");
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE Incidents SET Status = @status, UpdatedAt = @updated WHERE Id = @id;";
            update.Parameters.AddWithValue("@status", newStatus);
            update.Parameters.AddWithValue("@updated", timestamp);
            update.Parameters.AddWithValue("@id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertHistoryAsync(
            connection,
            (SqliteTransaction)transaction,
            id,
            "Status",
            currentStatus,
            newStatus,
            timestamp,
            changedBy,
            comment,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<bool> TryClaimNotificationAsync(long id, CancellationToken cancellationToken = default)
    {
        var timestamp = Format(DateTimeOffset.UtcNow);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Incidents
            SET NotificationSentAt = @now, UpdatedAt = @now
            WHERE Id = @id
              AND NotificationRequired = 1
              AND NotificationSentAt IS NULL
              AND Status <> 'CLOSED';
            """;
        command.Parameters.AddWithValue("@now", timestamp);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task CompleteNotificationAsync(
        long id,
        long? messageId,
        CancellationToken cancellationToken = default)
    {
        var timestamp = Format(DateTimeOffset.UtcNow);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                UPDATE Incidents
                SET NotificationMessageId = @messageId, UpdatedAt = @now
                WHERE Id = @id;
                """;
            command.Parameters.AddWithValue("@messageId", (object?)messageId ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", timestamp);
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertHistoryAsync(
            connection,
            (SqliteTransaction)transaction,
            id,
            "NotificationSent",
            null,
            messageId?.ToString(CultureInfo.InvariantCulture) ?? "sent",
            timestamp,
            "system",
            "Уведомление отправлено в Telegram",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CancelNotificationClaimAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Incidents
            SET NotificationSentAt = NULL, NotificationMessageId = NULL, UpdatedAt = @now
            WHERE Id = @id AND NotificationMessageId IS NULL;
            """;
        command.Parameters.AddWithValue("@now", Format(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Incident>> GetPendingNotificationsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {SelectIncidentSql}
            WHERE NotificationRequired = 1
              AND NotificationSentAt IS NULL
              AND Status <> 'CLOSED'
            ORDER BY
              CASE Priority WHEN 'CRITICAL' THEN 0 WHEN 'HIGH' THEN 1 ELSE 2 END,
              CreatedAt
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 200));
        var incidents = new List<Incident>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            incidents.Add(ReadIncident(reader));
        }

        return incidents;
    }

    public async Task<IReadOnlyList<IncidentHistoryEntry>> GetHistoryAsync(
        long incidentId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, IncidentId, Field, OldValue, NewValue, ChangedAt, ChangedBy, Comment
            FROM IncidentHistory
            WHERE IncidentId = @id
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("@id", incidentId);
        var entries = new List<IncidentHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new IncidentHistoryEntry(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                ParseDate(reader.GetString(5)),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return entries;
    }

    public async Task<IncidentReport> BuildReportAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var fromText = Format(from);
        var toText = Format(to);

        var newCount = await CountAsync(
            connection,
            "SELECT COUNT(*) FROM Incidents WHERE CreatedAt >= @from AND CreatedAt < @to;",
            cancellationToken,
            ("@from", fromText),
            ("@to", toText));
        var closedCount = await CountAsync(
            connection,
            """
            SELECT COUNT(DISTINCT IncidentId) FROM IncidentHistory
            WHERE Field = 'Status' AND NewValue = 'CLOSED' AND ChangedAt >= @from AND ChangedAt < @to;
            """,
            cancellationToken,
            ("@from", fromText),
            ("@to", toText));
        var openCount = await CountAsync(
            connection,
            "SELECT COUNT(*) FROM Incidents WHERE Status <> 'CLOSED';",
            cancellationToken);
        var criticalCount = await CountAsync(
            connection,
            "SELECT COUNT(*) FROM Incidents WHERE Status <> 'CLOSED' AND Priority = 'CRITICAL';",
            cancellationToken);
        var highCount = await CountAsync(
            connection,
            "SELECT COUNT(*) FROM Incidents WHERE Status <> 'CLOSED' AND Priority = 'HIGH';",
            cancellationToken);

        var byCategory = await GroupCountAsync(
            connection,
            "SELECT Category, COUNT(*) FROM Incidents WHERE CreatedAt >= @from AND CreatedAt < @to GROUP BY Category ORDER BY Category;",
            cancellationToken,
            ("@from", fromText),
            ("@to", toText));
        var byPriority = await GroupCountAsync(
            connection,
            "SELECT Priority, COUNT(*) FROM Incidents WHERE CreatedAt >= @from AND CreatedAt < @to GROUP BY Priority ORDER BY Priority;",
            cancellationToken,
            ("@from", fromText),
            ("@to", toText));
        var byStatus = await GroupCountAsync(
            connection,
            "SELECT Status, COUNT(*) FROM Incidents WHERE CreatedAt >= @from AND CreatedAt < @to GROUP BY Status ORDER BY Status;",
            cancellationToken,
            ("@from", fromText),
            ("@to", toText));

        await using var attentionCommand = connection.CreateCommand();
        attentionCommand.CommandText = $"""
            {SelectIncidentSql}
            WHERE Status <> 'CLOSED' AND Priority IN ('CRITICAL', 'HIGH')
            ORDER BY CASE Priority WHEN 'CRITICAL' THEN 0 ELSE 1 END, CreatedAt;
            """;
        var attention = new List<Incident>();
        await using (var reader = await attentionCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                attention.Add(ReadIncident(reader));
            }
        }

        return new IncidentReport(
            from,
            to,
            new IncidentReportCounts(newCount, closedCount, openCount, criticalCount, highCount),
            byCategory,
            byPriority,
            byStatus,
            attention);
    }

    public async Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Meta WHERE Key = @key;";
        command.Parameters.AddWithValue("@key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    public async Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Meta (Key, Value) VALUES (@key, @value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string SelectIncidentSql = """
        SELECT Id, Title, Description, Category, ServiceName, AffectedScope, ServiceStatus,
               Priority, Status, CreatedAt, UpdatedAt, NotificationRequired, NotificationSentAt,
               ClipsRule, ClipsReasons, ReportedBy, DeduplicationKey
        FROM Incidents
        """;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ExecuteScalarAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task InsertHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long incidentId,
        string field,
        string? oldValue,
        string? newValue,
        string changedAt,
        string changedBy,
        string? comment,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO IncidentHistory
                (IncidentId, Field, OldValue, NewValue, ChangedAt, ChangedBy, Comment)
            VALUES (@incidentId, @field, @old, @new, @changedAt, @changedBy, @comment);
            """;
        command.Parameters.AddWithValue("@incidentId", incidentId);
        command.Parameters.AddWithValue("@field", field);
        command.Parameters.AddWithValue("@old", (object?)oldValue ?? DBNull.Value);
        command.Parameters.AddWithValue("@new", (object?)newValue ?? DBNull.Value);
        command.Parameters.AddWithValue("@changedAt", changedAt);
        command.Parameters.AddWithValue("@changedBy", changedBy);
        command.Parameters.AddWithValue("@comment", (object?)comment ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static Incident ReadIncident(SqliteDataReader reader)
    {
        var reasonsJson = reader.GetString(14);
        IReadOnlyList<string> reasons;
        try
        {
            reasons = JsonSerializer.Deserialize<string[]>(reasonsJson) ?? [];
        }
        catch (JsonException)
        {
            reasons = [];
        }

        return new Incident(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            ParseDate(reader.GetString(9)),
            ParseDate(reader.GetString(10)),
            reader.GetInt32(11) != 0,
            reader.IsDBNull(12) ? null : ParseDate(reader.GetString(12)),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reasons,
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetString(16));
    }

    private static async Task<int> CountAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyDictionary<string, int>> GroupCountAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = reader.GetInt32(1);
        }

        return result;
    }

    private static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
