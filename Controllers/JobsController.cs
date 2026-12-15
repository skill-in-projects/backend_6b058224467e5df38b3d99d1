using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

/// <summary>Background jobs, newest first. Job columns only: no patient details.</summary>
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
                attempts, run_after, last_error, finished_at, kind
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
                kind = reader.GetString(6),
            });
        }
        return Ok(jobs);
    }

    /// <summary>
    /// Starts one test job that looks cut off: it is claimed by a worker that "died", so it shows Running for 20 seconds,
    /// then Stuck, and the worker takes it back. It is linked to no booking. Finished test jobs are removed first, and
    /// only one test job can be active at a time.
    /// </summary>
    [HttpPost("test-stuck")]
    public async Task<IActionResult> StartStuckTest(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var clean = new NpgsqlCommand("DELETE FROM jobs WHERE kind = 'test' AND status <> 'queued'", conn))
            await clean.ExecuteNonQueryAsync(ct);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO jobs (kind, attempts, locked_at, run_after)
            SELECT 'test', 1, now(), now() + interval '20 seconds'
            WHERE NOT EXISTS (SELECT 1 FROM jobs WHERE kind = 'test')
            RETURNING id
            """, conn);
        var id = await cmd.ExecuteScalarAsync(ct);
        if (id is null) return this.Error(new ApiError("test_running", "A test job is still running. Wait for it to finish, then try again."));
        return Ok(new { id });
    }
}
