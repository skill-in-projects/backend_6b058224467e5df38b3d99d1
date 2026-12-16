using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backend.Middleware;
using Npgsql;

namespace Backend.Services;

/// <summary>Practice only: a made-up visit table, kept apart from the real appointments. Gemini writes one SELECT for a question,
/// and the app runs it in a read-only transaction, with at most 100 rows back.</summary>
public sealed partial class PracticeBookingQuestions(Database database)
{
    private const string AskPath = "/v1beta/models/gemini-3.5-flash-lite:generateContent";
    private const int MaxRows = 100;
    private const int MaxVisits = 500;
    private const string PausedMessage = "Smart answers are paused right now. Try again later.";
    private const string FailedMessage = "I could not answer that question from the visits. Try asking it in another way.";
    private const string UnclearMessage = "I could not turn that into a question about the visits. Try asking about visits, minutes or days.";

    private const string Schema = """
        Table practice_visits, one row per visit:
        - id integer
        - service text (for example Vaccination, General checkup, Physiotherapy)
        - practitioner text
        - visit_date date (the clinic's local day)
        - visit_time time (the clinic's local time)
        - minutes integer (length of the visit)
        - status text (booked or cancelled)
        """;

    public async Task EnsureSchemaAsync()
    {
        await using var conn = await database.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS practice_visits (
                id integer PRIMARY KEY,
                service text NOT NULL,
                practitioner text NOT NULL,
                visit_date date NOT NULL,
                visit_time time NOT NULL,
                minutes integer NOT NULL,
                status text NOT NULL)
            """, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Replaces the practice visits in one transaction. Throws ArgumentException when a row has a bad date or time.</summary>
    public async Task LoadAsync(IReadOnlyList<PracticeVisit> visits, CancellationToken ct)
    {
        if (visits.Count == 0 || visits.Count > MaxVisits) throw new ArgumentException($"Send between 1 and {MaxVisits} practice visits.");
        foreach (var visit in visits)
        {
            if (!DateOnly.TryParseExact(visit.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                || !TimeOnly.TryParseExact(visit.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new ArgumentException($"Visit {visit.Id} has a date or time that is not in the right form.");
        }

        await using var conn = await database.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var clear = new NpgsqlCommand("DELETE FROM practice_visits", conn, tx))
            await clear.ExecuteNonQueryAsync(ct);
        foreach (var visit in visits)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO practice_visits (id, service, practitioner, visit_date, visit_time, minutes, status)
                VALUES (@id, @service, @practitioner, @date::date, @time::time, @minutes, @status)
                """, conn, tx);
            insert.Parameters.AddWithValue("id", visit.Id);
            insert.Parameters.AddWithValue("service", visit.Service);
            insert.Parameters.AddWithValue("practitioner", visit.Practitioner);
            insert.Parameters.AddWithValue("date", visit.Date);
            insert.Parameters.AddWithValue("time", visit.Time);
            insert.Parameters.AddWithValue("minutes", visit.Minutes);
            insert.Parameters.AddWithValue("status", visit.Status);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Empties only the practice table. The real appointments are not touched.</summary>
    public async Task ClearAsync(CancellationToken ct)
    {
        await using var conn = await database.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM practice_visits", conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<PracticeAnswer> AskAsync(string question, CancellationToken ct)
    {
        if (!GoogleGateway.IsConfigured) return new PracticeAnswer("paused", PausedMessage, null, [], [], false);

        var prompt = $"""
            You write one PostgreSQL query that answers a question about a clinic's visits.
            {Schema}

            Today is Wednesday 2026-12-16.
            Reply with one SELECT query on practice_visits and nothing else: no explanation, no markdown, no semicolon.
            If the table cannot answer the question, reply with the single word UNCLEAR.

            Question: {question}
            """;
        var body = JsonSerializer.Serialize(new { contents = new[] { new { parts = new[] { new { text = prompt } } } } });

        string? text;
        try
        {
            using var response = await GoogleGateway.PostJsonAsync("gemini", AskPath, body);
            if (!response.IsSuccessStatusCode) return new PracticeAnswer("paused", PausedMessage, null, [], [], false);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            text = doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            return new PracticeAnswer("paused", PausedMessage, null, [], [], false);
        }

        var sql = (text ?? "").Replace("```sql", "").Replace("```", "").Trim().TrimEnd(';').Trim();
        if (sql.Equals("UNCLEAR", StringComparison.OrdinalIgnoreCase)) return new PracticeAnswer("unclear", UnclearMessage, null, [], [], false);
        if (!IsSafe(sql)) return new PracticeAnswer("failed", FailedMessage, sql, [], [], false);

        try
        {
            return await RunAsync(sql, ct);
        }
        catch (PostgresException ex) when (!DatabaseRestingMiddleware.IsOverLimit(ex))
        {
            return new PracticeAnswer("failed", FailedMessage, sql, [], [], false);
        }
    }

    /// <summary>One SELECT on the practice table, no second statement, no changes.</summary>
    private static bool IsSafe(string sql) =>
        sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && !sql.Contains(';')
        && sql.Contains("practice_visits", StringComparison.OrdinalIgnoreCase)
        && !ForbiddenWords().IsMatch(sql);

    private async Task<PracticeAnswer> RunAsync(string sql, CancellationToken ct)
    {
        await using var conn = await database.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = '5s';", conn, tx))
            await readOnly.ExecuteNonQueryAsync(ct);

        await using var cmd = new NpgsqlCommand($"SELECT * FROM ({sql}) AS answer LIMIT {MaxRows + 1}", conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<object?[]>();
        while (rows.Count <= MaxRows && await reader.ReadAsync(ct))
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader, i)).ToArray());

        return new PracticeAnswer("answered", null, sql, columns, rows.Take(MaxRows).ToList(), rows.Count > MaxRows);
    }

    /// <summary>One value for the screen: dates as 2026-12-27, not 2026-12-27T00:00:00.</summary>
    private static object? Cell(NpgsqlDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return null;
        return reader.GetValue(i) switch
        {
            DateTime d when d.TimeOfDay == TimeSpan.Zero => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime d => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            var value => value,
        };
    }

    [GeneratedRegex(@"\b(insert|update|delete|drop|alter|create|truncate|grant|revoke|copy|into|call|execute|set)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenWords();
}

public sealed record PracticeVisit(int Id, string Service, string Practitioner, string Date, string Time, int Minutes, string Status);

/// <summary>Status "answered" carries the columns and rows; "paused", "unclear" and "failed" carry a Message for the user.</summary>
public sealed record PracticeAnswer(string Status, string? Message, string? Sql, IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool Truncated);
