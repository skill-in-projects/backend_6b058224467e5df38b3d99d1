using System.Net;
using System.Text.Json;
using Backend.Models;
using Npgsql;
using Pgvector;

namespace Backend.Services;

/// <summary>
/// Search by meaning over the treatments (services). Each treatment is one text chunk with its vector (768 numbers from
/// Gemini). A question makes one vector, then the closest treatments are answered from by Gemini. When Google is paused
/// or unavailable, the search falls back to matching the words of the question.
/// </summary>
public sealed class TreatmentSearch
{
    public const int MaxQueryLength = 300;

    private const string EmbeddingModel = "models/gemini-embedding-001";
    private const string EmbedBatchPath = "/v1beta/models/gemini-embedding-001:batchEmbedContents";
    private const string EmbedOnePath = "/v1beta/models/gemini-embedding-001:embedContent";
    private const string AnswerPath = "/v1beta/models/gemini-3.5-flash-lite:generateContent";
    private const string PausedMessage = "Smart search is paused right now.";
    private const string UnavailableMessage = "Smart search is unavailable right now. Try again later.";
    private const int Dimensions = 768;
    private const int BatchSize = 100;
    private const int TopCount = 3;

    private readonly Database _db;

    public TreatmentSearch(Database db) => _db = db;

    /// <summary>One chunk per treatment, with its vector index. Runs after the clinic tables exist (the chunks refer to them).</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS service_chunks (
                service_id   integer NOT NULL REFERENCES services(id) ON DELETE CASCADE,
                position     integer NOT NULL DEFAULT 0,
                chunk_text   text NOT NULL,
                embedding    vector(768),
                search_text  tsvector GENERATED ALWAYS AS (to_tsvector('english', chunk_text)) STORED,
                PRIMARY KEY (service_id, position)
            );
            CREATE INDEX IF NOT EXISTS service_chunks_by_meaning ON service_chunks USING hnsw (embedding vector_cosine_ops);
            CREATE INDEX IF NOT EXISTS service_chunks_by_words ON service_chunks USING gin (search_text);
            """, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The closest treatments and a short answer written from them. Falls back to word matching when Google is
    /// paused or unavailable. Each question makes one vector and one answer; treatments without a vector get one once.</summary>
    public async Task<TreatmentSearchResult> SearchAsync(string question, CancellationToken ct)
    {
        await SaveTextsAsync(ct);

        IReadOnlyList<TreatmentMatch> matches;
        try
        {
            matches = await MeaningMatchesAsync(question, ct);
        }
        catch (SmartSearchPausedException ex)
        {
            var words = await KeywordMatchesAsync(question, ct);
            return new TreatmentSearchResult("words", $"{ex.Message} These are matches by words, not by meaning.", null, words);
        }

        if (matches.Count == 0)
            return new TreatmentSearchResult("meaning", null, "No treatment matches that question.", matches);

        try
        {
            var answer = await AnswerAsync(question, matches);
            return new TreatmentSearchResult("meaning", null, answer, matches);
        }
        catch (SmartSearchPausedException ex)
        {
            return new TreatmentSearchResult("meaning", $"{ex.Message} The closest treatments are shown without a written answer.", null, matches);
        }
    }

    /// <summary>Keeps one chunk per active treatment. A treatment whose name or description changed loses its old vector.</summary>
    private async Task SaveTextsAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO service_chunks (service_id, position, chunk_text)
            SELECT id, 0, name || ': ' || description FROM services WHERE active
            ON CONFLICT (service_id, position) DO UPDATE SET
                embedding = CASE WHEN service_chunks.chunk_text = EXCLUDED.chunk_text THEN service_chunks.embedding END,
                chunk_text = EXCLUDED.chunk_text
            """, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<TreatmentMatch>> MeaningMatchesAsync(string question, CancellationToken ct)
    {
        var missing = await MissingVectorsAsync(ct);
        foreach (var batch in missing.Chunk(BatchSize))
        {
            var vectors = await EmbedDocumentsAsync(batch.Select(m => m.Text).ToList());
            await SaveVectorsAsync(batch.Select((m, i) => (ServiceId: m.ServiceId, Values: vectors[i])).ToList(), ct);
        }

        var query = await EmbedQueryAsync(question);
        return await ClosestAsync(query, ct);
    }

    private async Task<List<(int ServiceId, string Text)>> MissingVectorsAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT c.service_id, c.chunk_text
            FROM service_chunks c JOIN services s ON s.id = c.service_id
            WHERE s.active AND c.embedding IS NULL
            ORDER BY c.service_id
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<(int ServiceId, string Text)>();
        while (await reader.ReadAsync(ct)) list.Add((reader.GetInt32(0), reader.GetString(1)));
        return list;
    }

    private async Task SaveVectorsAsync(IReadOnlyList<(int ServiceId, float[] Values)> vectors, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        foreach (var (serviceId, values) in vectors)
        {
            await using var cmd = new NpgsqlCommand("UPDATE service_chunks SET embedding = @embedding WHERE service_id = @id AND position = 0", conn);
            cmd.Parameters.AddWithValue("embedding", new Vector(values));
            cmd.Parameters.AddWithValue("id", serviceId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task<IReadOnlyList<TreatmentMatch>> ClosestAsync(float[] query, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT s.id, s.name, s.description, s.duration_minutes, s.price_cents
            FROM service_chunks c JOIN services s ON s.id = c.service_id
            WHERE s.active AND c.embedding IS NOT NULL
            ORDER BY c.embedding <=> @query
            LIMIT @top
            """, conn);
        cmd.Parameters.AddWithValue("query", new Vector(query));
        cmd.Parameters.AddWithValue("top", TopCount);
        return await ReadMatchesAsync(cmd, ct);
    }

    private async Task<IReadOnlyList<TreatmentMatch>> KeywordMatchesAsync(string question, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT s.id, s.name, s.description, s.duration_minutes, s.price_cents
            FROM service_chunks c JOIN services s ON s.id = c.service_id
            WHERE s.active AND c.search_text @@ websearch_to_tsquery('english', @question)
            ORDER BY ts_rank(c.search_text, websearch_to_tsquery('english', @question)) DESC
            LIMIT @top
            """, conn);
        cmd.Parameters.AddWithValue("question", question);
        cmd.Parameters.AddWithValue("top", TopCount);
        return await ReadMatchesAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<TreatmentMatch>> ReadMatchesAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<TreatmentMatch>();
        while (await reader.ReadAsync(ct))
            list.Add(new TreatmentMatch(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt32(4)));
        return list;
    }

    private static Task<List<float[]>> EmbedDocumentsAsync(IReadOnlyList<string> texts)
    {
        var requests = texts.Select(text => new
        {
            model = EmbeddingModel,
            content = new { parts = new[] { new { text } } },
            taskType = "RETRIEVAL_DOCUMENT",
            outputDimensionality = Dimensions,
        });
        var body = JsonSerializer.Serialize(new { requests });
        return GoogleAsync(() => GoogleGateway.PostJsonAsync("gemini", EmbedBatchPath, body), root =>
            root.GetProperty("embeddings").EnumerateArray().Select(e => ReadValues(e.GetProperty("values"))).ToList());
    }

    private static Task<float[]> EmbedQueryAsync(string question)
    {
        var body = JsonSerializer.Serialize(new
        {
            content = new { parts = new[] { new { text = question } } },
            taskType = "RETRIEVAL_QUERY",
            outputDimensionality = Dimensions,
        });
        return GoogleAsync(() => GoogleGateway.PostJsonAsync("gemini", EmbedOnePath, body), root =>
            ReadValues(root.GetProperty("embedding").GetProperty("values")));
    }

    private static Task<string> AnswerAsync(string question, IReadOnlyList<TreatmentMatch> treatments)
    {
        var list = string.Join("\n", treatments.Select((t, i) => $"{i + 1}. {t.Name}: {t.Description}"));
        var prompt = $"""
            You help patients of a clinic choose a treatment. Answer the question using only the treatments listed below.
            If they do not answer it, say that none of these treatments fits, and suggest booking a visit to ask the clinic.
            Do not diagnose or give medical advice. Keep the answer to two or three short sentences, in plain text with no bold or lists.

            Treatments:
            {list}

            Question: {question}
            """;
        var body = JsonSerializer.Serialize(new { contents = new[] { new { parts = new[] { new { text = prompt } } } } });
        return GoogleAsync(() => GoogleGateway.PostJsonAsync("gemini", AnswerPath, body), root =>
            root.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString()
            ?? throw new InvalidOperationException("No answer text"));
    }

    /// <summary>Calls Google through the platform gateway. Every failure becomes a SmartSearchPausedException, so the search can fall back.</summary>
    private static async Task<T> GoogleAsync<T>(Func<Task<HttpResponseMessage>> call, Func<JsonElement, T> read)
    {
        if (!GoogleGateway.IsConfigured) throw new SmartSearchPausedException(UnavailableMessage);

        HttpResponseMessage response;
        try
        {
            response = await call();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SmartSearchPausedException(UnavailableMessage);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new SmartSearchPausedException(MessageFor(response.StatusCode, text));
            try
            {
                using var doc = JsonDocument.Parse(text);
                return read(doc.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
            {
                throw new SmartSearchPausedException(UnavailableMessage);
            }
        }
    }

    private static float[] ReadValues(JsonElement values) => values.EnumerateArray().Select(v => v.GetSingle()).ToArray();

    /// <summary>The platform's own refusal (out of credits, a daily limit) has a "code" field; without it the 402 / 429 came from Google.</summary>
    private static string MessageFor(HttpStatusCode status, string text) =>
        (status is HttpStatusCode.PaymentRequired or HttpStatusCode.TooManyRequests) && HasPlatformCode(text) ? PausedMessage : UnavailableMessage;

    private static bool HasPlatformCode(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed record TreatmentMatch(int Id, string Name, string Description, int DurationMinutes, int PriceCents);

/// <summary>Mode "meaning" = closest treatments by meaning; "words" = matches by the words of the question.
/// Notice says why smart search is not used, when it is not.</summary>
public sealed record TreatmentSearchResult(string Mode, string? Notice, string? Answer, IReadOnlyList<TreatmentMatch> Treatments);

/// <summary>Google could not answer for smart search. The message is shown to the user as it is.</summary>
public sealed class SmartSearchPausedException(string message) : Exception(message);
