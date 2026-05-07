namespace WRSM.Server.Audit;

public sealed record AuditEntry(
    DateTimeOffset Timestamp,
    string Admin,
    string Action,
    string Target,
    bool Success,
    string Message,
    long DurationMs);
