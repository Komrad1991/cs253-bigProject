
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
