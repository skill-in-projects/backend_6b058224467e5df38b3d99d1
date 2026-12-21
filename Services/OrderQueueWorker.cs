using Npgsql;

namespace Backend.Services;

/// <summary>
/// Runs the order queue in the background. It claims one waiting job at a time with FOR UPDATE SKIP LOCKED, so two workers
/// never take the same job, and marks the job done or failed. The test payment provider's answer is stored on the job when
/// the job is written, so a job always gives the same result.
/// </summary>
public sealed class OrderQueueWorker : BackgroundService
{
    private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(1);

    private readonly Database _db;
    private readonly ILogger<OrderQueueWorker> _logger;

    public OrderQueueWorker(Database db, ILogger<OrderQueueWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var didWork = false;
            try
            {
                didWork = await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Order queue worker could not reach the database; trying again");
            }
            if (!didWork) await Task.Delay(IdleWait, stoppingToken);
        }
    }

    /// <summary>Takes one waiting job and finishes it. Returns false when nothing was waiting.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);

        long id;
        bool ok;
        string? error;
        await using (var claim = new NpgsqlCommand("""
            UPDATE oq_jobs SET status = 'running', attempts = attempts + 1
            WHERE id = (
                SELECT id FROM oq_jobs
                WHERE status = 'waiting'
                ORDER BY id
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id, outcome, last_error
            """, conn))
        await using (var reader = await claim.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            id = reader.GetInt64(0);
            ok = reader.GetString(1) == "ok";
            error = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        await using (var finish = new NpgsqlCommand("UPDATE oq_jobs SET status = @status, finished_at = now() WHERE id = @id", conn))
        {
            finish.Parameters.AddWithValue("status", ok ? "done" : "failed");
            finish.Parameters.AddWithValue("id", id);
            await finish.ExecuteNonQueryAsync(ct);
        }

        if (!ok) _logger.LogInformation("Order queue job {JobId} failed: {Error}", id, error);
        return true;
    }
}
