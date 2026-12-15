using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

/// <summary>Booking confirmation jobs, newest first. Job columns only: no patient details.</summary>
[ApiController]
[Route("api/jobs")]
public class JobsController : ControllerBase
{
    private readonly Database _db;

    public JobsController(Database db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id,
                CASE WHEN status = 'queued' AND locked_at IS NOT NULL
                     THEN CASE WHEN run_after > now() THEN 'running' ELSE 'stuck' END
                     ELSE status END,
                attempts, run_after, last_error, finished_at
            FROM jobs
            ORDER BY id DESC
            LIMIT 50
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var jobs = new List<object>();
        while (await reader.ReadAsync(ct))
        {
            jobs.Add(new
            {
                id = reader.GetInt64(0),
                state = reader.GetString(1),
                attempts = reader.GetInt32(2),
                nextTry = reader.GetDateTime(3),
                lastError = reader.IsDBNull(4) ? null : reader.GetString(4),
                finishedAt = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5),
            });
        }
        return Ok(jobs);
    }
}
