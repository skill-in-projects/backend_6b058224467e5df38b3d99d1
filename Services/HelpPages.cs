using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Pgvector;

namespace Backend.Services;

/// <summary>
/// Practice only: help pages cut into pieces (chunks). Each piece gets a vector (768 numbers from Gemini) when the page is
/// saved. A test question finds the single closest piece. When Google is paused, the test falls back to matching words.
/// </summary>
public sealed class HelpPages
{
    public const int MaxBodyLength = 20000;
    public const string CutParagraph = "paragraph";

    private const string EmbeddingModel = "models/gemini-embedding-001";
    private const string EmbedBatchPath = "/v1beta/models/gemini-embedding-001:batchEmbedContents";
    private const string EmbedOnePath = "/v1beta/models/gemini-embedding-001:embedContent";
    private const string PausedMessage = "Smart search is paused right now.";
    private const string UnavailableMessage = "Smart search is unavailable right now. Try again later.";
    private const int Dimensions = 768;
    private const int BatchSize = 100;
    private static readonly Regex BlankLine = new(@"\n\s*\n");

    // Practice data: a made-up refunds page. It is saved once, when the table is empty.
    private const string RefundsPractice = """
        Refunds

        You can ask for a full refund within 14 days of your first payment. Write to support from Settings > Help.

        For yearly Pro plans, after the first 14 days you get back only the unused full months.

        Refunds go back to the card or PayPal account you paid with and take 5 to 10 working days.

        Free plan users have nothing to refund.
        """;

    private readonly Database _db;

    public HelpPages(Database db) => _db = db;

    /// <summary>Creates the page and piece tables and saves the practice page once. Every statement is safe to run again.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS help_pages (
                id          serial PRIMARY KEY,
                body        text NOT NULL DEFAULT '',
                cut_mode    text NOT NULL DEFAULT 'paragraph' CHECK (cut_mode IN ('paragraph')),
                updated_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS help_chunks (
                page_id      integer NOT NULL REFERENCES help_pages(id) ON DELETE CASCADE,
                position     integer NOT NULL,
                chunk_text   text NOT NULL,
                embedding    vector(768),
                search_text  tsvector GENERATED ALWAYS AS (to_tsvector('english', chunk_text)) STORED,
                PRIMARY KEY (page_id, position)
            );
            CREATE INDEX IF NOT EXISTS help_chunks_by_meaning ON help_chunks USING hnsw (embedding vector_cosine_ops);
            CREATE INDEX IF NOT EXISTS help_chunks_by_words ON help_chunks USING gin (search_text);
            """, conn))
            await create.ExecuteNonQueryAsync(ct);

        await using var count = new NpgsqlCommand("SELECT count(*) FROM help_pages", conn);
        if ((long)(await count.ExecuteScalarAsync(ct))! > 0) return;

        // The practice page is saved without vectors; the first test question makes them.
        await using var tx = await conn.BeginTransactionAsync(ct);
        var pieces = Cut(RefundsPractice, CutParagraph);
        int pageId;
        await using (var seed = new NpgsqlCommand("INSERT INTO help_pages (body) VALUES (@body) RETURNING id", conn, tx))
        {
            seed.Parameters.AddWithValue("body", RefundsPractice);
            pageId = (int)(await seed.ExecuteScalarAsync(ct))!;
        }
        await WritePiecesAsync(conn, tx, pageId, pieces, NoVectors(pieces), ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The page (there is one practice page) with its pieces, in order.</summary>
    public async Task<HelpPage> GetAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        var (id, body, cutMode) = await ReadPageAsync(conn, ct);
        var pieces = await ReadPiecesAsync(conn, id, ct);
        return new HelpPage(id, body, cutMode, pieces.Select(p => new HelpPiece(p.Position, p.Text)).ToList(), null);
    }

    /// <summary>Saves the page text and cuts it again. Pieces whose text did not change keep their vector; the rest are
    /// made now. When Google is paused, the pieces are saved without vectors and the answer says so.</summary>
    public async Task<HelpPage> SaveAsync(string body, string cutMode, CancellationToken ct)
    {
        var pieces = Cut(body, cutMode);

        int pageId;
        List<(int Position, string Text, float[]? Vector)> old;
        await using (var read = await _db.OpenAsync(ct))
        {
            pageId = (await ReadPageAsync(read, ct)).Id;
            old = await ReadPiecesAsync(read, pageId, ct);
        }

        var vectors = NoVectors(pieces);
        var missing = new List<int>();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i < old.Count && old[i].Text == pieces[i] && old[i].Vector is { } kept) vectors[i] = kept;
            else missing.Add(i);
        }

        string? notice = null;
        if (missing.Count > 0)
        {
            try
            {
                var made = await EmbedDocumentsAsync(missing.Select(i => pieces[i]).ToList());
                for (var k = 0; k < missing.Count; k++) vectors[missing[k]] = made[k];
            }
            catch (SmartSearchPausedException ex)
            {
                notice = $"{ex.Message} The pieces are saved without meaning vectors, so the test uses word matching.";
            }
        }

        await using var write = await _db.OpenAsync(ct);
        await using var tx = await write.BeginTransactionAsync(ct);
        await using (var update = new NpgsqlCommand("UPDATE help_pages SET body = @body, cut_mode = @mode, updated_at = now() WHERE id = @id", write, tx))
        {
            update.Parameters.AddWithValue("body", body);
            update.Parameters.AddWithValue("mode", cutMode);
            update.Parameters.AddWithValue("id", pageId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await WritePiecesAsync(write, tx, pageId, pieces, vectors, ct);
        await tx.CommitAsync(ct);

        return new HelpPage(pageId, body, cutMode, pieces.Select((text, i) => new HelpPiece(i, text)).ToList(), notice);
    }

    /// <summary>The closest piece to the question. One vector for the question; pieces without a vector get one first.
    /// Falls back to matching the words when Google is paused or unavailable.</summary>
    public async Task<HelpSearchResult> SearchAsync(string question, CancellationToken ct)
    {
        try
        {
            await FillMissingVectorsAsync(ct);
            var query = await EmbedQueryAsync(question);
            return new HelpSearchResult("meaning", null, await ClosestAsync(query, ct));
        }
        catch (SmartSearchPausedException ex)
        {
            return new HelpSearchResult("words", $"{ex.Message} This is a match by words, not by meaning.", await KeywordPieceAsync(question, ct));
        }
    }

    /// <summary>Cuts the text into pieces. Paragraph: a blank line ends a piece.</summary>
    public static List<string> Cut(string body, string cutMode) => cutMode switch
    {
        CutParagraph => BlankLine.Split(body.Trim()).Select(p => p.Trim()).Where(p => p.Length > 0).ToList(),
        _ => throw new ArgumentException("Unknown way to cut the page.", nameof(cutMode)),
    };

    private static List<float[]?> NoVectors(IReadOnlyList<string> pieces) => pieces.Select(_ => (float[]?)null).ToList();

    private static async Task<(int Id, string Body, string CutMode)> ReadPageAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT id, body, cut_mode FROM help_pages ORDER BY id LIMIT 1", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("The help page is missing.");
        return (reader.GetInt32(0), reader.GetString(1), reader.GetString(2));
    }

    private static async Task<List<(int Position, string Text, float[]? Vector)>> ReadPiecesAsync(NpgsqlConnection conn, int pageId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT position, chunk_text, embedding FROM help_chunks WHERE page_id = @page ORDER BY position", conn);
        cmd.Parameters.AddWithValue("page", pageId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<(int Position, string Text, float[]? Vector)>();
        while (await reader.ReadAsync(ct))
            list.Add((reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<Vector>(2).ToArray()));
        return list;
    }

    /// <summary>Replaces the pieces of one page inside the caller's transaction.</summary>
    private static async Task WritePiecesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, int pageId, IReadOnlyList<string> pieces, IReadOnlyList<float[]?> vectors, CancellationToken ct)
    {
        await using (var clear = new NpgsqlCommand("DELETE FROM help_chunks WHERE page_id = @page", conn, tx))
        {
            clear.Parameters.AddWithValue("page", pageId);
            await clear.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < pieces.Count; i++)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO help_chunks (page_id, position, chunk_text, embedding) VALUES (@page, @position, @text, @embedding)", conn, tx);
            object embedding = vectors[i] is { } v ? new Vector(v) : DBNull.Value;
            insert.Parameters.AddWithValue("page", pageId);
            insert.Parameters.AddWithValue("position", i);
            insert.Parameters.AddWithValue("text", pieces[i]);
            insert.Parameters.AddWithValue("embedding", embedding);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Makes the vectors for pieces that have none (for example after the practice page was saved), in batches.</summary>
    private async Task FillMissingVectorsAsync(CancellationToken ct)
    {
        List<(int PageId, int Position, string Text)> missing = [];
        await using (var read = await _db.OpenAsync(ct))
        {
            await using var cmd = new NpgsqlCommand("SELECT page_id, position, chunk_text FROM help_chunks WHERE embedding IS NULL ORDER BY page_id, position", read);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) missing.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }

        foreach (var batch in missing.Chunk(BatchSize))
        {
            var vectors = await EmbedDocumentsAsync(batch.Select(m => m.Text).ToList());
            await using var write = await _db.OpenAsync(ct);
            for (var i = 0; i < batch.Length; i++)
            {
                await using var update = new NpgsqlCommand("UPDATE help_chunks SET embedding = @embedding WHERE page_id = @page AND position = @position", write);
                update.Parameters.AddWithValue("embedding", new Vector(vectors[i]));
                update.Parameters.AddWithValue("page", batch[i].PageId);
                update.Parameters.AddWithValue("position", batch[i].Position);
                await update.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private async Task<HelpPiece?> ClosestAsync(float[] query, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT position, chunk_text FROM help_chunks
            WHERE embedding IS NOT NULL
            ORDER BY embedding <=> @query
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("query", new Vector(query));
        return await ReadPieceAsync(cmd, ct);
    }

    private async Task<HelpPiece?> KeywordPieceAsync(string question, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT position, chunk_text FROM help_chunks
            WHERE search_text @@ websearch_to_tsquery('english', @question)
            ORDER BY ts_rank(search_text, websearch_to_tsquery('english', @question)) DESC
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("question", question);
        return await ReadPieceAsync(cmd, ct);
    }

    private static async Task<HelpPiece?> ReadPieceAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new HelpPiece(reader.GetInt32(0), reader.GetString(1)) : null;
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
        return GoogleAsync(EmbedBatchPath, body, root =>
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
        return GoogleAsync(EmbedOnePath, body, root =>
            ReadValues(root.GetProperty("embedding").GetProperty("values")));
    }

    /// <summary>Calls Google through the platform gateway. Every failure becomes a SmartSearchPausedException, so the search can fall back.</summary>
    private static async Task<T> GoogleAsync<T>(string path, string body, Func<JsonElement, T> read)
    {
        if (!GoogleGateway.IsConfigured) throw new SmartSearchPausedException(UnavailableMessage);

        HttpResponseMessage response;
        try
        {
            response = await GoogleGateway.PostJsonAsync("gemini", path, body);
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
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed record HelpPiece(int Position, string Text);

/// <summary>The page with its pieces in order. Notice says why the pieces have no vectors yet, when they do not.</summary>
public sealed record HelpPage(int Id, string Body, string CutMode, IReadOnlyList<HelpPiece> Pieces, string? Notice);

/// <summary>Mode "meaning" = the closest piece by meaning; "words" = the best piece by the words of the question.</summary>
public sealed record HelpSearchResult(string Mode, string? Notice, HelpPiece? Piece);
