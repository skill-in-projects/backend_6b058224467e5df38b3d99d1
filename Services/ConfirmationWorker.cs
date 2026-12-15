using Npgsql;

namespace Backend.Services;

/// <summary>
/// Runs the job queue in the background. Each booking writes one confirmation job and each cancellation one cancellation-note
/// job (AppointmentStore.SetStatusAsync). This worker claims one ready job at a time, of any kind, with FOR UPDATE SKIP
/// LOCKED, so two workers never take the same job, and saves its result with the job id as the key, so a job that runs
/// again saves nothing new. A failed job waits and tries again; after five attempts it is marked failed and keeps its error.
/// </summary>
public class ConfirmationWorker : BackgroundService
{
    public const int MaxAttempts = 5;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2); // a claimed job is hidden this long, so a crashed worker's job runs again
    private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(2);

    private readonly Database _db;
    private readonly ILogger<ConfirmationWorker> _logger;

    public ConfirmationWorker(Database db, ILogger<ConfirmationWorker> logger)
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
                _logger.LogWarning(ex, "Job worker could not reach the database; trying again");
            }
            if (!didWork) await Task.Delay(IdleWait, stoppingToken);
        }
    }

    /// <summary>Takes one ready job and runs it. Returns false when nothing was ready.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var job = await ClaimAsync(ct);
        if (job is null) return false;

        try
        {
            await using var conn = await _db.OpenAsync(ct);
            await RunByKindAsync(job, conn, ct);
            // last_error is kept: a job that was taken back and then finished still shows why it was taken back
            await using (var done = new NpgsqlCommand("UPDATE jobs SET status = 'done', finished_at = now(), locked_at = NULL WHERE id = @id", conn))
            {
                done.Parameters.AddWithValue("id", job.Id);
                await done.ExecuteNonQueryAsync(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Job {JobId} failed on attempt {Attempt}", job.Id, job.Attempts);
            await RecordFailureAsync(job, ex, ct);
        }
        return true;
    }

    /// <summary>One worker, three kinds: a booking is confirmed, a cancellation gets its note, and a test job does nothing.</summary>
    private async Task RunByKindAsync(ClaimedJob job, NpgsqlConnection conn, CancellationToken ct)
    {
        switch (job.Kind)
        {
            case "confirm": await SaveConfirmationAsync(job.Id, conn, ct); break;
            case "cancel_note": await SaveCancellationNoteAsync(job.Id, conn, ct); break;
            case "test": break;
            default: throw new InvalidOperationException($"Unknown job kind '{job.Kind}'");
        }
    }

    /// <summary>The "send". Today it saves the confirmation row; the job id is the key, so a second save does nothing.</summary>
    protected virtual async Task SaveConfirmationAsync(long jobId, NpgsqlConnection conn, CancellationToken ct)
    {
        await using var save = new NpgsqlCommand("""
            INSERT INTO booking_confirmations (job_id, appointment_id, patient_email, message)
            SELECT j.id, a.id, a.patient_email, 'Your ' || s.name || ' visit is confirmed.'
            FROM jobs j
            JOIN appointments a ON a.id = j.appointment_id
            JOIN services s ON s.id = a.service_id
            WHERE j.id = @job
            ON CONFLICT (job_id) DO NOTHING
            """, conn);
        save.Parameters.AddWithValue("job", jobId);
        await save.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The cancellation note. Same key rule as the confirmation: a second run saves nothing new.</summary>
    private static async Task SaveCancellationNoteAsync(long jobId, NpgsqlConnection conn, CancellationToken ct)
    {
        await using var save = new NpgsqlCommand("""
            INSERT INTO cancellation_notes (job_id, appointment_id, patient_email, message)
            SELECT j.id, a.id, a.patient_email, 'Your ' || s.name || ' visit was cancelled.'
            FROM jobs j
            JOIN appointments a ON a.id = j.appointment_id
            JOIN services s ON s.id = a.service_id
            WHERE j.id = @job
            ON CONFLICT (job_id) DO NOTHING
            """, conn);
        save.Parameters.AddWithValue("job", jobId);
        await save.ExecuteNonQueryAsync(ct);
    }

    /// <summary>How long a job waits after a failure: 30 s, then 1 min, 2 min, 4 min.</summary>
    public static TimeSpan RetryDelay(int attempts) => TimeSpan.FromSeconds(30 * Math.Pow(2, attempts - 1));

    internal sealed record ClaimedJob(long Id, int Attempts, string Kind);

    /// <summary>
    /// Claims the oldest ready job. The inner SELECT locks one row; SKIP LOCKED makes other workers pass over it instead
    /// of waiting. The update also moves run_after forward (the lease), so the job is hidden from everyone else.
    /// A job still marked as claimed whose lease has ended was cut off mid-run: it is taken back, its attempt counts,
    /// and the error says why. A job cut off on its last attempt is failed first, so it never runs a sixth time.
    /// </summary>
    private async Task<ClaimedJob?> ClaimAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var giveUp = new NpgsqlCommand("""
            UPDATE jobs SET status = 'failed', locked_at = NULL, last_error = 'Stopped while running on every try'
            WHERE status = 'queued' AND run_after <= now() AND attempts >= @max
            """, conn))
        {
            giveUp.Parameters.AddWithValue("max", MaxAttempts);
            await giveUp.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new NpgsqlCommand("""
            UPDATE jobs SET attempts = attempts + 1, run_after = now() + @lease, locked_at = now(),
                last_error = CASE WHEN locked_at IS NOT NULL THEN 'Stopped while running; taken back' ELSE last_error END
            WHERE id = (
                SELECT id FROM jobs
                WHERE status = 'queued' AND run_after <= now() AND attempts < @max
                ORDER BY run_after, id
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id, attempts, kind
            """, conn);
        cmd.Parameters.AddWithValue("lease", Lease);
        cmd.Parameters.AddWithValue("max", MaxAttempts);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ClaimedJob(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2));
    }

    /// <summary>
    /// Waits twice as long after each failure (30 s, 1 min, 2 min, 4 min), about 7 minutes in all, so a short outage
    /// passes. After the last attempt the job is marked failed and keeps its error for staff.
    /// </summary>
    private async Task RecordFailureAsync(ClaimedJob job, Exception ex, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE jobs
            SET status = CASE WHEN @attempts >= @max THEN 'failed' ELSE 'queued' END,
                run_after = now() + @wait,
                locked_at = NULL,
                last_error = @error
            WHERE id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("attempts", job.Attempts);
        cmd.Parameters.AddWithValue("max", MaxAttempts);
        cmd.Parameters.AddWithValue("wait", RetryDelay(job.Attempts));
        cmd.Parameters.AddWithValue("error", ex.Message);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
