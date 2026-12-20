using System.Globalization;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Practice only: a supplier stock file is loaded in two steps. Every row first lands in a staging table with its status.
/// Rows that pass the checks then update the inventory table by SKU. Rows that fail are kept aside with their reason.
/// </summary>
public sealed class SupplierStock
{
    public const string Header = "sku,name,qty,unit_price,currency";
    public const int MaxFileLength = 200000;
    private const string LoadedStatus = "loaded";
    private const string KeptAsideStatus = "kept_aside";

    // Practice data: ten made-up stock rows. They are saved once, when the inventory table is empty.
    private static readonly (string Sku, string Name, int Stock, decimal PriceEur)[] PracticeInventory =
    [
        ("NW-1001", "Hex bolt M8", 100, 0.12m),
        ("NW-1002", "Hex nut M8", 50, 0.05m),
        ("NW-1003", "Washer M8", 300, 0.03m),
        ("NW-1004", "Spring washer M8", 80, 0.07m),
        ("NW-1005", "Threaded rod M8 1m", 12, 2.40m),
        ("NW-1006", "Wing nut M8", 40, 0.29m),
        ("NW-1007", "Anchor bolt M10", 10, 1.85m),
        ("NW-1008", "Lock nut M10", 900, 0.09m),
        ("NW-1009", "Eye bolt M10", 5, 3.20m),
        ("NW-1010", "Carriage bolt M10", 45, 0.95m),
    ];

    private const string UpsertSql = """
        INSERT INTO inventory_items (sku, name, stock, price_eur, updated_at)
        VALUES (@sku, @name, @stock, @priceEur, now())
        ON CONFLICT (sku) DO UPDATE SET name = EXCLUDED.name, stock = EXCLUDED.stock, price_eur = EXCLUDED.price_eur, updated_at = now()
        """;

    private readonly Database _db;

    public SupplierStock(Database db) => _db = db;

    /// <summary>Creates the import, staging and inventory tables and saves the practice inventory once. Every statement is safe to run again.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS supplier_stock_imports (
                id          serial PRIMARY KEY,
                created_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS supplier_stock_staging (
                import_id        integer NOT NULL REFERENCES supplier_stock_imports(id) ON DELETE CASCADE,
                row_no           integer NOT NULL,
                sku              text NOT NULL DEFAULT '',
                name             text NOT NULL DEFAULT '',
                qty_text         text NOT NULL DEFAULT '',
                unit_price_text  text NOT NULL DEFAULT '',
                currency         text NOT NULL DEFAULT '',
                status           text NOT NULL CHECK (status IN ('loaded', 'kept_aside')),
                reason           text,
                PRIMARY KEY (import_id, row_no)
            );
            CREATE TABLE IF NOT EXISTS inventory_items (
                sku         text PRIMARY KEY,
                name        text NOT NULL,
                stock       integer NOT NULL,
                price_eur   numeric(10,2) NOT NULL,
                updated_at  timestamptz NOT NULL DEFAULT now()
            );
            """, conn))
            await create.ExecuteNonQueryAsync(ct);

        await using var count = new NpgsqlCommand("SELECT count(*) FROM inventory_items", conn);
        if ((long)(await count.ExecuteScalarAsync(ct))! > 0) return;

        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var item in PracticeInventory)
        {
            await using var seed = new NpgsqlCommand("""
                INSERT INTO inventory_items (sku, name, stock, price_eur) VALUES (@sku, @name, @stock, @priceEur)
                ON CONFLICT (sku) DO NOTHING
                """, conn, tx);
            seed.Parameters.AddWithValue("sku", item.Sku);
            seed.Parameters.AddWithValue("name", item.Name);
            seed.Parameters.AddWithValue("stock", item.Stock);
            seed.Parameters.AddWithValue("priceEur", item.PriceEur);
            await seed.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>The inventory table and the rows kept aside by the newest import.</summary>
    public async Task<SupplierStockState> StateAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);

        var inventory = new List<SupplierStockItem>();
        await using (var read = new NpgsqlCommand("SELECT sku, name, stock, price_eur FROM inventory_items ORDER BY sku", conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                inventory.Add(new SupplierStockItem(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetDecimal(3)));
        }

        var keptAside = new List<SupplierStockRow>();
        await using (var read = new NpgsqlCommand("""
            SELECT row_no, sku, name, qty_text, unit_price_text, currency, reason
            FROM supplier_stock_staging
            WHERE import_id = (SELECT max(id) FROM supplier_stock_imports) AND status = @status
            ORDER BY row_no
            """, conn))
        {
            read.Parameters.AddWithValue("status", KeptAsideStatus);
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                keptAside.Add(new SupplierStockRow(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6)));
            }
        }

        return new SupplierStockState(inventory, keptAside);
    }

    /// <summary>Checks the file, lands every row in staging, then moves the rows that passed into the inventory. One transaction.</summary>
    public async Task<SupplierStockImportResult> ImportAsync(string csv, CancellationToken ct)
    {
        var rows = Parse(csv);
        await using var conn = await _db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int importId;
        await using (var start = new NpgsqlCommand("INSERT INTO supplier_stock_imports DEFAULT VALUES RETURNING id", conn, tx))
            importId = (int)(await start.ExecuteScalarAsync(ct))!;

        foreach (var row in rows)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO supplier_stock_staging (import_id, row_no, sku, name, qty_text, unit_price_text, currency, status, reason)
                VALUES (@importId, @rowNo, @sku, @name, @qty, @unitPrice, @currency, @status, @reason)
                """, conn, tx);
            insert.Parameters.AddWithValue("importId", importId);
            insert.Parameters.AddWithValue("rowNo", row.Row);
            insert.Parameters.AddWithValue("sku", row.Sku);
            insert.Parameters.AddWithValue("name", row.Name);
            insert.Parameters.AddWithValue("qty", row.Qty);
            insert.Parameters.AddWithValue("unitPrice", row.UnitPrice);
            insert.Parameters.AddWithValue("currency", row.Currency);
            insert.Parameters.AddWithValue("status", row.Reason is null ? LoadedStatus : KeptAsideStatus);
            insert.Parameters.AddWithValue("reason", (object?)row.Reason ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }

        foreach (var row in rows.Where(r => r.Reason is null))
        {
            await using var move = new NpgsqlCommand(UpsertSql, conn, tx);
            move.Parameters.AddWithValue("sku", row.Sku);
            move.Parameters.AddWithValue("name", row.Name);
            move.Parameters.AddWithValue("stock", row.Stock);
            move.Parameters.AddWithValue("priceEur", row.Price);
            await move.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new SupplierStockImportResult(importId, rows.Count(r => r.Reason is null), rows.Count(r => r.Reason is not null));
    }

    /// <summary>Reads the header and each data row. Row numbers start at 1 under the header.</summary>
    private static List<ParsedRow> Parse(string csv)
    {
        var lines = csv.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        if (lines.Count == 0 || !string.Equals(lines[0], Header, StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"The first line must be the column names: {Header}");
        if (lines.Count == 1) throw new FormatException("The file has no rows under the column names.");

        var rows = new List<ParsedRow>();
        for (var i = 1; i < lines.Count; i++)
            rows.Add(Check(i, lines[i].Split(',').Select(cell => cell.Trim()).ToArray()));
        return rows;
    }

    /// <summary>Type checks only: text columns must not be empty, qty must be a whole number, unit_price must be a number.</summary>
    private static ParsedRow Check(int row, string[] cells)
    {
        var sku = Cell(cells, 0);
        var name = Cell(cells, 1);
        var qty = Cell(cells, 2);
        var unitPrice = Cell(cells, 3);
        var currency = Cell(cells, 4);

        string? reason = null;
        var stock = 0;
        var price = 0m;
        if (cells.Length != 5) reason = $"The row has {cells.Length} columns, it needs 5";
        else if (sku.Length == 0) reason = "The SKU is empty";
        else if (name.Length == 0) reason = "The name is empty";
        else if (!int.TryParse(qty, NumberStyles.Integer, CultureInfo.InvariantCulture, out stock))
            reason = qty.Length == 0 ? "The quantity is empty" : $"The quantity \"{qty}\" is not a whole number";
        else if (!decimal.TryParse(unitPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out price))
            reason = unitPrice.Length == 0 ? "The unit price is empty" : $"The unit price \"{unitPrice}\" is not a number";
        else if (currency.Length == 0) reason = "The currency is empty";

        return new ParsedRow(row, sku, name, qty, unitPrice, currency, reason, stock, price);
    }

    private static string Cell(string[] cells, int index) => index < cells.Length ? cells[index] : "";

    private sealed record ParsedRow(int Row, string Sku, string Name, string Qty, string UnitPrice, string Currency, string? Reason, int Stock, decimal Price);
}

public sealed record SupplierStockItem(string Sku, string Name, int Stock, decimal PriceEur);

/// <summary>A row as it came in the file. Used for the rows kept aside, with the reason.</summary>
public sealed record SupplierStockRow(int Row, string Sku, string Name, string Qty, string UnitPrice, string Currency, string? Reason);

public sealed record SupplierStockState(IReadOnlyList<SupplierStockItem> Inventory, IReadOnlyList<SupplierStockRow> KeptAside);

public sealed record SupplierStockImportResult(int ImportId, int Loaded, int KeptAside);
