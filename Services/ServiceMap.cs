using Npgsql;

namespace Backend.Services;

/// <summary>
/// Practice only: three made-up services in one app. Orders, Inventory and Payments each keep their own tables, and an order
/// calls them one after another, keeping a trace of every call. Every statement is safe to run again.
/// </summary>
public sealed class ServiceMap
{
    // Practice data: NW-1009 has one unit left, so O-104 and O-105 both want the last one.
    private static readonly (string Sku, string Name, int OnHand, decimal PriceEur)[] PracticeStock =
    [
        ("NW-1001", "Hex bolt M8", 240, 0.12m),
        ("NW-1002", "Hex nut M8", 50, 0.05m),
        ("NW-1003", "Washer M8", 300, 0.03m),
        ("NW-1009", "Eye bolt M10", 1, 3.20m),
    ];

    // Each inner list is sent together: its stock is checked for every order before any of them is saved.
    private static readonly OrderRequest[][] PracticeBatches =
    [
        [new("Shop North", "NW-1001", 2)],
        [new("Shop South", "NW-1002", 3)],
        [new("Shop North", "NW-1003", 10)],
        [new("Shop East", "NW-1009", 1), new("Shop West", "NW-1009", 1)],
    ];

    private readonly Database _db;

    public ServiceMap(Database db) => _db = db;

    /// <summary>Creates the tables and saves the practice stock once, when the stock table is empty.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS sm_stock_items (
                sku        text PRIMARY KEY,
                name       text NOT NULL,
                on_hand    integer NOT NULL,
                price_eur  numeric(10,2) NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sm_orders (
                order_id    text PRIMARY KEY,
                customer    text NOT NULL,
                sku         text NOT NULL,
                quantity    integer NOT NULL,
                status      text NOT NULL CHECK (status IN ('saved', 'refused')),
                created_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS sm_payments (
                order_id    text PRIMARY KEY REFERENCES sm_orders(order_id),
                amount_eur  numeric(10,2) NOT NULL,
                status      text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sm_trace (
                id          serial PRIMARY KEY,
                order_id    text NOT NULL,
                service     text NOT NULL,
                action      text NOT NULL,
                detail      text NOT NULL,
                stock_after integer,
                created_at  timestamptz NOT NULL DEFAULT now()
            );
            """, conn))
            await create.ExecuteNonQueryAsync(ct);

        await using var count = new NpgsqlCommand("SELECT count(*) FROM sm_stock_items", conn);
        if ((long)(await count.ExecuteScalarAsync(ct))! > 0) return;

        await using var tx = await conn.BeginTransactionAsync(ct);
        await SetPracticeStockAsync(conn, tx, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The stock counts, every order with its amount, and each order's trace.</summary>
    public async Task<ServiceMapState> StateAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);

        var stock = new List<ServiceMapStockItem>();
        await using (var read = new NpgsqlCommand("SELECT sku, name, on_hand, price_eur FROM sm_stock_items ORDER BY sku", conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                stock.Add(new ServiceMapStockItem(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetDecimal(3)));
        }

        var orders = new List<(string OrderId, string Customer, string Sku, int Quantity, string Status, decimal? AmountEur)>();
        await using (var read = new NpgsqlCommand("""
            SELECT o.order_id, o.customer, o.sku, o.quantity, o.status, p.amount_eur
            FROM sm_orders o LEFT JOIN sm_payments p ON p.order_id = o.order_id
            ORDER BY o.order_id
            """, conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                orders.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetDecimal(5)));
        }

        var traces = new Dictionary<string, List<ServiceMapTraceStep>>();
        await using (var read = new NpgsqlCommand("SELECT order_id, service, action, detail, stock_after FROM sm_trace ORDER BY id", conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var orderId = reader.GetString(0);
                if (!traces.TryGetValue(orderId, out var steps)) traces[orderId] = steps = [];
                steps.Add(new ServiceMapTraceStep(reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4)));
            }
        }

        return new ServiceMapState(stock,
            orders.Select(o => new ServiceMapOrder(o.OrderId, o.Customer, o.Sku, o.Quantity, o.Status, o.AmountEur,
                traces.TryGetValue(o.OrderId, out var steps) ? steps : [])).ToList());
    }

    /// <summary>Starts over: clears the orders and resets the stock, then sends the practice orders batch by batch.</summary>
    public async Task<ServiceMapState> ReplayAsync(CancellationToken ct)
    {
        await using (var conn = await _db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await using (var clear = new NpgsqlCommand("DELETE FROM sm_trace; DELETE FROM sm_payments; DELETE FROM sm_orders;", conn, tx))
                await clear.ExecuteNonQueryAsync(ct);
            await SetPracticeStockAsync(conn, tx, ct);

            foreach (var batch in PracticeBatches)
                await PlaceAsync(conn, tx, batch, ct);
            await tx.CommitAsync(ct);
        }
        return await StateAsync(ct);
    }

    /// <summary>Places one order sent from the order form.</summary>
    public async Task<ServiceMapState> PlaceOrderAsync(OrderRequest request, CancellationToken ct)
    {
        await using (var conn = await _db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await PlaceAsync(conn, tx, [request], ct);
            await tx.CommitAsync(ct);
        }
        return await StateAsync(ct);
    }

    /// <summary>
    /// Runs one batch. First every order is received, its stock is checked and its payment approved; nothing is saved yet.
    /// Then each order is saved, and each saved order takes its quantity from the stock count.
    /// </summary>
    private static async Task PlaceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IReadOnlyList<OrderRequest> batch, CancellationToken ct)
    {
        var nextNumber = await NextOrderNumberAsync(conn, tx, ct);
        var placed = new List<(string OrderId, OrderRequest Request, string? Refusal, decimal AmountEur)>();

        foreach (var request in batch)
        {
            var orderId = $"O-{nextNumber++}";
            await TraceAsync(conn, tx, orderId, "Orders", "Order received", $"{request.Quantity} x {request.Sku} for {request.Customer}", null, ct);

            int? onHand = null;
            decimal priceEur = 0m;
            await using (var read = new NpgsqlCommand("SELECT on_hand, price_eur FROM sm_stock_items WHERE sku = @sku", conn, tx))
            {
                read.Parameters.AddWithValue("sku", request.Sku);
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    onHand = reader.GetInt32(0);
                    priceEur = reader.GetDecimal(1);
                }
            }

            string? refusal = null;
            if (onHand is null) refusal = "Item not found";
            else if (onHand < request.Quantity) refusal = "Not enough stock";

            var checkDetail = onHand is null ? "Item not found" : $"Stock seen: {onHand}, needed: {request.Quantity}";
            await TraceAsync(conn, tx, orderId, "Inventory", "Stock checked", checkDetail, onHand, ct);

            var amount = priceEur * request.Quantity;
            if (refusal is null)
                await TraceAsync(conn, tx, orderId, "Payments", "Payment approved", $"EUR {amount:0.00} (practice: every payment is approved)", null, ct);

            placed.Add((orderId, request, refusal, amount));
        }

        foreach (var order in placed)
        {
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO sm_orders (order_id, customer, sku, quantity, status)
                VALUES (@orderId, @customer, @sku, @quantity, @status)
                """, conn, tx))
            {
                insert.Parameters.AddWithValue("orderId", order.OrderId);
                insert.Parameters.AddWithValue("customer", order.Request.Customer);
                insert.Parameters.AddWithValue("sku", order.Request.Sku);
                insert.Parameters.AddWithValue("quantity", order.Request.Quantity);
                insert.Parameters.AddWithValue("status", order.Refusal is null ? "saved" : "refused");
                await insert.ExecuteNonQueryAsync(ct);
            }

            if (order.Refusal is not null)
            {
                await TraceAsync(conn, tx, order.OrderId, "Orders", "Order refused", order.Refusal, null, ct);
                continue;
            }

            await using (var pay = new NpgsqlCommand("INSERT INTO sm_payments (order_id, amount_eur, status) VALUES (@orderId, @amount, 'approved')", conn, tx))
            {
                pay.Parameters.AddWithValue("orderId", order.OrderId);
                pay.Parameters.AddWithValue("amount", order.AmountEur);
                await pay.ExecuteNonQueryAsync(ct);
            }
            await TraceAsync(conn, tx, order.OrderId, "Orders", "Order saved", $"Saved as {order.OrderId}", null, ct);

            int stockAfter;
            await using (var reserve = new NpgsqlCommand("UPDATE sm_stock_items SET on_hand = on_hand - @quantity WHERE sku = @sku RETURNING on_hand", conn, tx))
            {
                reserve.Parameters.AddWithValue("quantity", order.Request.Quantity);
                reserve.Parameters.AddWithValue("sku", order.Request.Sku);
                stockAfter = (int)(await reserve.ExecuteScalarAsync(ct))!;
            }
            await TraceAsync(conn, tx, order.OrderId, "Inventory", "Stock reserved", $"Stock after: {stockAfter}", stockAfter, ct);
        }
    }

    private static async Task TraceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string orderId, string service, string action,
        string detail, int? stockAfter, CancellationToken ct)
    {
        await using var trace = new NpgsqlCommand("""
            INSERT INTO sm_trace (order_id, service, action, detail, stock_after)
            VALUES (@orderId, @service, @action, @detail, @stockAfter)
            """, conn, tx);
        trace.Parameters.AddWithValue("orderId", orderId);
        trace.Parameters.AddWithValue("service", service);
        trace.Parameters.AddWithValue("action", action);
        trace.Parameters.AddWithValue("detail", detail);
        trace.Parameters.AddWithValue("stockAfter", (object?)stockAfter ?? DBNull.Value);
        await trace.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> NextOrderNumberAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var next = new NpgsqlCommand("SELECT COALESCE(MAX(CAST(substring(order_id FROM 3) AS integer)), 100) + 1 FROM sm_orders", conn, tx);
        return (int)(await next.ExecuteScalarAsync(ct))!;
    }

    private static async Task SetPracticeStockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        foreach (var item in PracticeStock)
        {
            await using var seed = new NpgsqlCommand("""
                INSERT INTO sm_stock_items (sku, name, on_hand, price_eur) VALUES (@sku, @name, @onHand, @priceEur)
                ON CONFLICT (sku) DO UPDATE SET name = EXCLUDED.name, on_hand = EXCLUDED.on_hand, price_eur = EXCLUDED.price_eur
                """, conn, tx);
            seed.Parameters.AddWithValue("sku", item.Sku);
            seed.Parameters.AddWithValue("name", item.Name);
            seed.Parameters.AddWithValue("onHand", item.OnHand);
            seed.Parameters.AddWithValue("priceEur", item.PriceEur);
            await seed.ExecuteNonQueryAsync(ct);
        }
    }
}

public sealed record OrderRequest(string Customer, string Sku, int Quantity);

public sealed record ServiceMapStockItem(string Sku, string Name, int OnHand, decimal PriceEur);

/// <summary>One call in an order's trace: which service was called, what it did, and the stock count after it when known.</summary>
public sealed record ServiceMapTraceStep(string Service, string Action, string Detail, int? StockAfter);

public sealed record ServiceMapOrder(string OrderId, string Customer, string Sku, int Quantity, string Status, decimal? AmountEur,
    IReadOnlyList<ServiceMapTraceStep> Trace);

public sealed record ServiceMapState(IReadOnlyList<ServiceMapStockItem> Stock, IReadOnlyList<ServiceMapOrder> Orders);
