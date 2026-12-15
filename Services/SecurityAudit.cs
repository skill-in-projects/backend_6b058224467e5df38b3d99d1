using Npgsql;

namespace Backend.Services;

/// <summary>
/// The security events table: one row for each refused or suspicious request (too many booking tries, a wrong staff key).
/// Writing is best effort. If the database cannot take the row, the visitor still gets the same answer and only a log line is written.
/// </summary>
public sealed class SecurityAudit
{
    public const string BookingRateLimited = "booking_rate_limited";
    public const string BadStaffKey = "bad_staff_key";

    private readonly Database _db;
    private readonly ILogger<SecurityAudit> _logger;

    public SecurityAudit(Database db, ILogger<SecurityAudit> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task RecordAsync(string kind, string? ip, string path, string? detail = null)
    {
        try
        {
            await using var conn = await _db.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO security_events (kind, ip, path, detail) VALUES (@kind, @ip, @path, @detail)", conn);
            cmd.Parameters.AddWithValue("kind", kind);
            cmd.Parameters.Add(new NpgsqlParameter<string?>("ip", ip));
            cmd.Parameters.AddWithValue("path", path);
            cmd.Parameters.Add(new NpgsqlParameter<string?>("detail", detail));
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record a security event: {Kind}", kind);
        }
    }
}
