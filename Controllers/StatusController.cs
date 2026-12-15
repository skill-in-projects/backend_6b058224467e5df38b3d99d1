using System.Diagnostics;
using Backend.Filters;
using Backend.Middleware;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

/// <summary>Staff only: is the app running, can it reach the database, and how many booking confirmations are waiting or failed.</summary>
[ApiController]
[Route("api/staff/status")]
[StaffKey]
public class StatusController : ControllerBase
{
    private readonly Database _db;

    public StatusController(Database db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var databaseOk = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await _db.PingAsync(timeout.Token);
        }
        catch (Exception ex) when (!DatabaseRestingMiddleware.IsOverLimit(ex))
        {
            databaseOk = false;
        }
        var databaseMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1);

        var jobs = new Dictionary<string, long> { ["queued"] = 0, ["done"] = 0, ["failed"] = 0 };
        if (databaseOk)
        {
            await using var conn = await _db.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT status, count(*) FROM jobs GROUP BY status", conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) jobs[reader.GetString(0)] = reader.GetInt64(1);
        }

        return Ok(new
        {
            app = "running",
            database = new { ok = databaseOk, ms = databaseMs },
            jobs,
            checkedAt = DateTimeOffset.UtcNow,
        });
    }
}
