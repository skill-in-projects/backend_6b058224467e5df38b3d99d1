using Backend.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests;

/// <summary>The retry rules, checked without a database.</summary>
public class ConfirmationRetryRulesTests
{
    [Fact]
    public void Each_failure_waits_twice_as_long()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), ConfirmationWorker.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), ConfirmationWorker.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(120), ConfirmationWorker.RetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(240), ConfirmationWorker.RetryDelay(4));
    }

    [Fact]
    public void A_job_gets_five_tries_before_it_is_failed()
    {
        Assert.Equal(5, ConfirmationWorker.MaxAttempts);
    }
}

/// <summary>
/// The queue against a real PostgreSQL. Set TEST_DATABASE_CONNECTION to a test database (never the app's own one);
/// without it these tests return early and do nothing. They run one after another (one collection) because they share tables.
/// </summary>
[Collection("database")]
public class ConfirmationQueueTests
{
    private const string ConnectionVariable = "TEST_DATABASE_CONNECTION";

    [Fact]
    public async Task Two_workers_at_the_same_time_run_each_job_once()
    {
        if (await OpenTestDatabaseAsync() is not { } db) return;
        await ParkOtherJobsAsync(db);
        // Many jobs and four workers that start together, so a race for the same job is likely. Without the lock, two
        // workers can read the same ready job and both take it: that shows as a job claimed twice (attempts = 2) and
        // more runs than jobs.
        const int jobCount = 50;
        var jobIds = await QueueBookingsAsync(db, jobCount);

        var workers = Enumerable.Range(0, 4).Select(_ => new ConfirmationWorker(db, NullLogger<ConfirmationWorker>.Instance));
        var processed = await Task.WhenAll(workers.Select(RunUntilIdleAsync));

        Assert.Equal(jobCount, processed.Sum());
        // attempts = 1 means each job was claimed once: nothing was handed to a second worker
        Assert.Equal(jobCount, await ScalarAsync<long>(db, "SELECT count(*) FROM jobs WHERE id = ANY(@ids) AND status = 'done' AND attempts = 1", ("ids", jobIds)));
        Assert.Equal(jobCount, await ScalarAsync<long>(db, "SELECT count(*) FROM booking_confirmations WHERE job_id = ANY(@ids)", ("ids", jobIds)));
    }

    [Fact]
    public async Task A_send_that_fails_twice_then_works_saves_one_confirmation()
    {
        if (await OpenTestDatabaseAsync() is not { } db) return;
        await ParkOtherJobsAsync(db);
        var jobId = (await QueueBookingsAsync(db, 1))[0];
        var worker = new FlakyWorker(db, failures: 2);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await MakeReadyAsync(db, jobId); // the real wait is 30 s or more; the test does not sleep
            Assert.True(await worker.RunOnceAsync(CancellationToken.None));
        }

        Assert.Equal("done", await ScalarAsync<string>(db, "SELECT status FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal(3, await ScalarAsync<int>(db, "SELECT attempts FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal("", await ScalarAsync<string>(db, "SELECT COALESCE(last_error, '') FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal(1, await ScalarAsync<long>(db, "SELECT count(*) FROM booking_confirmations WHERE job_id = @id", ("id", jobId)));
    }

    [Fact]
    public async Task A_send_that_always_fails_is_marked_failed_after_five_tries_and_is_not_run_again()
    {
        if (await OpenTestDatabaseAsync() is not { } db) return;
        await ParkOtherJobsAsync(db);
        var jobId = (await QueueBookingsAsync(db, 1))[0];
        var worker = new FlakyWorker(db, failures: int.MaxValue);

        for (var attempt = 0; attempt < ConfirmationWorker.MaxAttempts; attempt++)
        {
            await MakeReadyAsync(db, jobId);
            Assert.True(await worker.RunOnceAsync(CancellationToken.None));
        }

        Assert.Equal("failed", await ScalarAsync<string>(db, "SELECT status FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal(5, await ScalarAsync<int>(db, "SELECT attempts FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal("provider is down", await ScalarAsync<string>(db, "SELECT COALESCE(last_error, '') FROM jobs WHERE id = @id", ("id", jobId)));
        Assert.Equal(0, await ScalarAsync<long>(db, "SELECT count(*) FROM booking_confirmations WHERE job_id = @id", ("id", jobId)));

        // Even when it is due again, a failed job is never claimed
        await MakeReadyAsync(db, jobId);
        Assert.False(await worker.RunOnceAsync(CancellationToken.None));
        Assert.Equal(5, await ScalarAsync<int>(db, "SELECT attempts FROM jobs WHERE id = @id", ("id", jobId)));
    }

    /// <summary>A worker whose save fails for its first <paramref name="failures"/> runs, with a message a provider would give.</summary>
    private sealed class FlakyWorker(Database db, int failures) : ConfirmationWorker(db, NullLogger<ConfirmationWorker>.Instance)
    {
        private int _calls;

        protected override async Task SaveConfirmationAsync(long jobId, NpgsqlConnection conn, CancellationToken ct)
        {
            if (++_calls <= failures) throw new IOException("provider is down");
            await base.SaveConfirmationAsync(jobId, conn, ct);
        }
    }

    private static async Task<int> RunUntilIdleAsync(ConfirmationWorker worker)
    {
        var count = 0;
        while (await worker.RunOnceAsync(CancellationToken.None)) count++;
        return count;
    }

    /// <summary>Opens the test database and makes sure its tables exist. Null when no test database is set.</summary>
    private static async Task<Database?> OpenTestDatabaseAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        if (connectionString == Environment.GetEnvironmentVariable("DATABASE_URL"))
            throw new InvalidOperationException($"{ConnectionVariable} must be a test database, not the app's own.");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = connectionString })
            .Build();
        var db = new Database(config);
        await ClinicSchema.EnsureAsync(db);
        return db;
    }

    /// <summary>Hides every job from earlier tests, so each test only sees its own jobs.</summary>
    private static Task ParkOtherJobsAsync(Database db) =>
        ExecuteAsync(db, "UPDATE jobs SET status = 'done' WHERE status = 'queued'");

    /// <summary>A new practitioner with <paramref name="count"/> booked visits, each with its queued job. Returns the job ids.</summary>
    private static async Task<long[]> QueueBookingsAsync(Database db, int count)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            WITH p AS (
                INSERT INTO practitioners (name, title) VALUES ('Queue test ' || gen_random_uuid(), 'Test') RETURNING id
            ),
            a AS (
                INSERT INTO appointments (practitioner_id, service_id, patient_name, patient_email, patient_phone, starts_at, ends_at, blocked_until, manage_token_hash)
                SELECT p.id, (SELECT min(id) FROM services), 'Test patient', 'test@example.com', '000',
                       @start + g * interval '1 hour', @start + g * interval '1 hour' + interval '20 minutes',
                       @start + g * interval '1 hour' + interval '25 minutes', md5(random()::text) || md5(random()::text)
                FROM p, generate_series(0, @count - 1) AS g
                RETURNING id
            )
            INSERT INTO jobs (appointment_id) SELECT id FROM a RETURNING id
            """, conn);
        cmd.Parameters.AddWithValue("start", new DateTime(2040, 1, 1, 8, 0, 0, DateTimeKind.Utc));
        cmd.Parameters.AddWithValue("count", count);

        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        return ids.ToArray();
    }

    private static Task MakeReadyAsync(Database db, long jobId) =>
        ExecuteAsync(db, "UPDATE jobs SET run_after = now() WHERE id = @id", ("id", jobId));

    private static async Task ExecuteAsync(Database db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(Database db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
