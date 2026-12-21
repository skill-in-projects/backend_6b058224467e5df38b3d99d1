using Npgsql;

namespace Backend.Services;

/// <summary>
/// Practice only: a small shop checkout. Placing an order runs every step (reserve stock, charge the card, send the
/// confirmation, notify the warehouse) inside the checkout request, so the customer waits for all of them. The card charge
/// comes from a test payment provider with scripted delays and results; no real money moves. Every statement is safe to run again.
/// </summary>
public sealed class OrderQueue
{
    /// <summary>How long checking and reserving stock takes in the practice data.</summary>
    public const double StockCheckSeconds = 0.2;

    /// <summary>How long the test payment provider takes before it gives up.</summary>
    public const double ProviderTimeoutSeconds = 30;

    private static readonly (string Sku, string Name, int OnHand)[] PracticeStock =
    [
        ("BM-01", "Blue Mug", 2),
        ("OT-01", "Oak Tray", 5),
        ("LA-01", "Linen Apron", 3),
    ];

    // The practice orders in the order they arrive. The provider script is the test payment provider's answer for that order.
    private static readonly PracticeOrder[] PracticeOrders =
    [
        new("BM-01", 1, new ProviderScript(2, "approved", 1, 1)),
        new("OT-01", 2, new ProviderScript(3, "approved", 1, 1)),
        new("BM-01", 1, new ProviderScript(2, "approved", 2, 1)),
        new("LA-01", 1, new ProviderScript(2, "declined", 1, 1)),
        new("BM-01", 1, new ProviderScript(2, "approved", 1, 1)),
        new("OT-01", 1, new ProviderScript(6, "approved", 3, 1)),
        new("LA-01", 2, new ProviderScript(2, "approved", 1, 1)),
        new("OT-01", 1, new ProviderScript(ProviderTimeoutSeconds, "no_answer", 1, 1)),
    ];

    // Orders typed into the form use the provider's normal answer: the charge is approved after 2 s.
    private static readonly ProviderScript NormalAnswer = new(2, "approved", 1, 1);

    private readonly Database _db;

    public OrderQueue(Database db) => _db = db;

    /// <summary>Creates the tables and saves the practice stock once, when the stock table is empty.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS oq_stock (
                sku         text PRIMARY KEY,
                name        text NOT NULL,
                on_hand     integer NOT NULL
            );
            CREATE TABLE IF NOT EXISTS oq_orders (
                order_id      text PRIMARY KEY,
                sku           text NOT NULL,
                quantity      integer NOT NULL,
                status        text NOT NULL,
                message       text NOT NULL,
                wait_seconds  numeric(8,1) NOT NULL,
                created_at    timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS oq_jobs (
                id           bigserial PRIMARY KEY,
                order_id     text NOT NULL,
                kind         text NOT NULL,
                status       text NOT NULL DEFAULT 'waiting' CHECK (status IN ('waiting', 'running', 'done', 'failed')),
                attempts     integer NOT NULL DEFAULT 0,
                seconds      numeric(8,1) NOT NULL,
                outcome      text NOT NULL DEFAULT 'ok' CHECK (outcome IN ('ok', 'failed')),
                last_error   text,
                created_at   timestamptz NOT NULL DEFAULT now(),
                finished_at  timestamptz
            );
            """, conn))
            await create.ExecuteNonQueryAsync(ct);

        await using var count = new NpgsqlCommand("SELECT count(*) FROM oq_stock", conn);
        if ((long)(await count.ExecuteScalarAsync(ct))! > 0) return;

        await using var tx = await conn.BeginTransactionAsync(ct);
        await SetPracticeStockAsync(conn, tx, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The stock counts, the orders with the customer's wait, and the newest 50 jobs.</summary>
    public async Task<OrderQueueState> StateAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);

        var stock = new List<OrderQueueStockItem>();
        await using (var read = new NpgsqlCommand("SELECT sku, name, on_hand FROM oq_stock ORDER BY sku", conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                stock.Add(new OrderQueueStockItem(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }

        var orders = new List<OrderQueueOrder>();
        await using (var read = new NpgsqlCommand("""
            SELECT o.order_id, o.sku, COALESCE(s.name, o.sku), o.quantity, o.status, o.message, o.wait_seconds
            FROM oq_orders o LEFT JOIN oq_stock s ON s.sku = o.sku
            ORDER BY o.order_id
            """, conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                orders.Add(new OrderQueueOrder(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetString(4), reader.GetString(5), reader.GetDecimal(6)));
        }

        var jobs = new List<OrderQueueJob>();
        await using (var read = new NpgsqlCommand("""
            SELECT id, order_id, kind, status, attempts, seconds, outcome, last_error, created_at, finished_at
            FROM oq_jobs ORDER BY id DESC LIMIT 50
            """, conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                jobs.Add(new OrderQueueJob(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4), reader.GetDecimal(5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.GetFieldValue<DateTimeOffset>(8),
                    reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9)));
        }

        return new OrderQueueState(stock, orders, jobs);
    }

    /// <summary>Starts over: clears the orders and jobs, resets the stock, then places the practice orders one by one.</summary>
    public async Task<OrderQueueState> ReplayAsync(CancellationToken ct)
    {
        await using (var conn = await _db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await using (var clear = new NpgsqlCommand("DELETE FROM oq_jobs; DELETE FROM oq_orders;", conn, tx))
                await clear.ExecuteNonQueryAsync(ct);
            await SetPracticeStockAsync(conn, tx, ct);
            await tx.CommitAsync(ct);
        }

        await using (var conn = await _db.OpenAsync(ct))
        {
            foreach (var order in PracticeOrders)
                await CheckoutAsync(conn, order.Sku, order.Quantity, order.Provider, ct);
        }
        return await StateAsync(ct);
    }

    /// <summary>Places one order typed into the checkout form.</summary>
    public async Task<OrderQueueState> PlaceOrderAsync(string sku, int quantity, CancellationToken ct)
    {
        await using (var conn = await _db.OpenAsync(ct))
            await CheckoutAsync(conn, sku, quantity, NormalAnswer, ct);
        return await StateAsync(ct);
    }

    /// <summary>
    /// The plain checkout: every step runs here, and the customer gets the answer only after the last one. The stock row is
    /// locked while it is checked, so two checkouts cannot both take the last unit. The customer's wait is the sum of the
    /// steps that ran.
    /// </summary>
    private static async Task CheckoutAsync(NpgsqlConnection conn, string sku, int quantity, ProviderScript provider, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using var next = new NpgsqlCommand("SELECT COALESCE(MAX(CAST(substring(order_id FROM 3) AS integer)), 100) + 1 FROM oq_orders", conn, tx);
        var orderId = $"O-{(int)(await next.ExecuteScalarAsync(ct))!}";

        int? onHand;
        await using (var read = new NpgsqlCommand("SELECT on_hand FROM oq_stock WHERE sku = @sku FOR UPDATE", conn, tx))
        {
            read.Parameters.AddWithValue("sku", sku);
            onHand = (int?)(await read.ExecuteScalarAsync(ct));
        }

        var waited = StockCheckSeconds;
        string status;
        string message;
        if (onHand is null)
        {
            status = "not_found";
            message = "Item not found";
        }
        else if (onHand < quantity)
        {
            status = "out_of_stock";
            message = "Out of stock";
        }
        else
        {
            waited += provider.ChargeSeconds;
            if (provider.ChargeResult == "declined")
            {
                status = "declined";
                message = "Card declined";
            }
            else if (provider.ChargeResult == "no_answer")
            {
                status = "no_answer";
                message = "The payment did not go through. Nothing was charged.";
            }
            else
            {
                waited += provider.EmailSeconds + provider.WarehouseSeconds;
                status = "placed";
                message = "Order placed";
                await using var reserve = new NpgsqlCommand("UPDATE oq_stock SET on_hand = on_hand - @quantity WHERE sku = @sku", conn, tx);
                reserve.Parameters.AddWithValue("quantity", quantity);
                reserve.Parameters.AddWithValue("sku", sku);
                await reserve.ExecuteNonQueryAsync(ct);
            }
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO oq_orders (order_id, sku, quantity, status, message, wait_seconds)
            VALUES (@orderId, @sku, @quantity, @status, @message, @wait)
            """, conn, tx))
        {
            insert.Parameters.AddWithValue("orderId", orderId);
            insert.Parameters.AddWithValue("sku", sku);
            insert.Parameters.AddWithValue("quantity", quantity);
            insert.Parameters.AddWithValue("status", status);
            insert.Parameters.AddWithValue("message", message);
            insert.Parameters.AddWithValue("wait", (decimal)Math.Round(waited, 1));
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task SetPracticeStockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        foreach (var item in PracticeStock)
        {
            await using var seed = new NpgsqlCommand("""
                INSERT INTO oq_stock (sku, name, on_hand) VALUES (@sku, @name, @onHand)
                ON CONFLICT (sku) DO UPDATE SET name = EXCLUDED.name, on_hand = EXCLUDED.on_hand
                """, conn, tx);
            seed.Parameters.AddWithValue("sku", item.Sku);
            seed.Parameters.AddWithValue("name", item.Name);
            seed.Parameters.AddWithValue("onHand", item.OnHand);
            await seed.ExecuteNonQueryAsync(ct);
        }
    }
}

/// <summary>
/// The test payment provider's answer for one order: how long the charge takes, whether it is "approved", "declined" or
/// "no_answer", and how long the confirmation and the warehouse notice take after an approved charge.
/// </summary>
public sealed record ProviderScript(double ChargeSeconds, string ChargeResult, double EmailSeconds, double WarehouseSeconds);

public sealed record PracticeOrder(string Sku, int Quantity, ProviderScript Provider);

public sealed record OrderQueueStockItem(string Sku, string Name, int OnHand);

public sealed record OrderQueueOrder(string OrderId, string Sku, string Name, int Quantity, string Status, string Message, decimal WaitSeconds);

public sealed record OrderQueueJob(long Id, string OrderId, string Kind, string Status, int Attempts, decimal Seconds, string Outcome,
    string? LastError, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt);

public sealed record OrderQueueState(IReadOnlyList<OrderQueueStockItem> Stock, IReadOnlyList<OrderQueueOrder> Orders,
    IReadOnlyList<OrderQueueJob> Jobs);
