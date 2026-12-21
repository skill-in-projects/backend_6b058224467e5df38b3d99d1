using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Practice only: a supplier file is loaded in steps. Every row first lands in a staging table with its status.
/// Rows that pass the checks update the inventory table by SKU. Rows that fail go to the rejects table with a reason.
/// </summary>
public sealed class ShopStock
{
    public const string Header = "sku,name,warehouse,quantity,unit_price";
    public const int MaxFileLength = 200000;
    private const string LoadedStatus = "loaded";
    private const string RejectedStatus = "rejected";

    private static readonly Regex WholeNumber = new(@"^-?[0-9]+$");
    private static readonly Regex PlainDecimal = new(@"^[0-9]+(\.[0-9]+)?$");

    // Practice data: made-up items. The catalog and the inventory are saved once, when the catalog table is empty.
    private static readonly (string Sku, string Name, string Warehouse, int Quantity, decimal UnitPrice)[] PracticeStock =
    [
        ("NL-1001", "Steel shelf bracket", "TLV", 100, 4.50m),
        ("NL-1002", "Wall anchor pack", "TLV", 15, 2.10m),
        ("NL-1003", "Cable ties 100pc", "TLV", 80, 3.20m),
        ("NL-1004", "Hinge set", "TLV", 30, 6.40m),
        ("NL-1005", "Door handle", "TLV", 22, 7.90m),
        ("NL-1006", "Drawer slide", "TLV", 58, 12.00m),
        ("NL-1007", "Corner brace", "HFA", 44, 1.80m),
        ("NL-1008", "Shelf pin pack", "TLV", 300, 0.60m),
    ];

    private readonly Database _db;

    public ShopStock(Database db) => _db = db;

    /// <summary>Creates the stock tables and saves the practice catalog and inventory once. Every statement is safe to run again.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS stock_catalog (
                sku        text PRIMARY KEY,
                name       text NOT NULL,
                warehouse  text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS stock_inventory (
                sku         text PRIMARY KEY,
                name        text NOT NULL,
                warehouse   text NOT NULL,
                quantity    integer NOT NULL,
                unit_price  numeric(10,2) NOT NULL,
                updated_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS stock_uploads (
                id          serial PRIMARY KEY,
                loaded      integer NOT NULL DEFAULT 0,
                rejected    integer NOT NULL DEFAULT 0,
                created_at  timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS stock_staging (
                upload_id        integer NOT NULL REFERENCES stock_uploads(id) ON DELETE CASCADE,
                row_no           integer NOT NULL,
                sku              text NOT NULL,
                name             text NOT NULL,
                warehouse        text NOT NULL,
                quantity_text    text NOT NULL,
                unit_price_text  text NOT NULL,
                status           text NOT NULL CHECK (status IN ('loaded', 'rejected')),
                PRIMARY KEY (upload_id, row_no)
            );
            CREATE TABLE IF NOT EXISTS stock_rejects (
                upload_id        integer NOT NULL REFERENCES stock_uploads(id) ON DELETE CASCADE,
                row_no           integer NOT NULL,
                sku              text NOT NULL,
                name             text NOT NULL,
                warehouse        text NOT NULL,
                quantity_text    text NOT NULL,
                unit_price_text  text NOT NULL,
                reason           text NOT NULL,
                PRIMARY KEY (upload_id, row_no)
            );
            """, conn))
            await create.ExecuteNonQueryAsync(ct);

        await using var count = new NpgsqlCommand("SELECT count(*) FROM stock_catalog", conn);
        if ((long)(await count.ExecuteScalarAsync(ct))! > 0) return;

        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var item in PracticeStock)
        {
            await using var catalog = new NpgsqlCommand("""
                INSERT INTO stock_catalog (sku, name, warehouse) VALUES (@sku, @name, @warehouse)
                ON CONFLICT (sku) DO NOTHING
                """, conn, tx);
            catalog.Parameters.AddWithValue("sku", item.Sku);
            catalog.Parameters.AddWithValue("name", item.Name);
            catalog.Parameters.AddWithValue("warehouse", item.Warehouse);
            await catalog.ExecuteNonQueryAsync(ct);

            await using var stock = new NpgsqlCommand("""
                INSERT INTO stock_inventory (sku, name, warehouse, quantity, unit_price) VALUES (@sku, @name, @warehouse, @quantity, @unitPrice)
                ON CONFLICT (sku) DO NOTHING
                """, conn, tx);
            stock.Parameters.AddWithValue("sku", item.Sku);
            stock.Parameters.AddWithValue("name", item.Name);
            stock.Parameters.AddWithValue("warehouse", item.Warehouse);
            stock.Parameters.AddWithValue("quantity", item.Quantity);
            stock.Parameters.AddWithValue("unitPrice", item.UnitPrice);
            await stock.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>The inventory table (with whether each SKU is in the catalog) and the newest upload's counts and rejected rows.</summary>
    public async Task<ShopStockState> StateAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);

        var inventory = new List<ShopStockItem>();
        await using (var read = new NpgsqlCommand("""
            SELECT i.sku, i.name, i.warehouse, i.quantity, i.unit_price, c.sku IS NOT NULL
            FROM stock_inventory i
            LEFT JOIN stock_catalog c ON c.sku = i.sku
            ORDER BY i.sku
            """, conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                inventory.Add(new ShopStockItem(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetInt32(3), reader.GetDecimal(4), reader.GetBoolean(5)));
            }
        }

        ShopStockUpload? lastUpload = null;
        await using (var read = new NpgsqlCommand("SELECT id, loaded, rejected FROM stock_uploads ORDER BY id DESC LIMIT 1", conn))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                lastUpload = new ShopStockUpload(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), []);
        }
        if (lastUpload is not null)
            lastUpload = lastUpload with { Rejects = await RejectsAsync(conn, lastUpload.UploadId, ct) };

        return new ShopStockState(inventory, lastUpload);
    }

    /// <summary>Checks the file, lands every row in staging, then moves the rows that passed into the inventory and the others into rejects. One transaction.</summary>
    public async Task<ShopStockUpload> UploadAsync(string csv, CancellationToken ct)
    {
        var rows = Parse(csv);
        await using var conn = await _db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int uploadId;
        await using (var start = new NpgsqlCommand("INSERT INTO stock_uploads DEFAULT VALUES RETURNING id", conn, tx))
            uploadId = (int)(await start.ExecuteScalarAsync(ct))!;

        foreach (var row in rows)
        {
            await using var stage = new NpgsqlCommand("""
                INSERT INTO stock_staging (upload_id, row_no, sku, name, warehouse, quantity_text, unit_price_text, status)
                VALUES (@uploadId, @rowNo, @sku, @name, @warehouse, @quantity, @unitPrice, @status)
                """, conn, tx);
            stage.Parameters.AddWithValue("uploadId", uploadId);
            stage.Parameters.AddWithValue("rowNo", row.Row);
            stage.Parameters.AddWithValue("sku", row.Sku);
            stage.Parameters.AddWithValue("name", row.Name);
            stage.Parameters.AddWithValue("warehouse", row.Warehouse);
            stage.Parameters.AddWithValue("quantity", row.QuantityText);
            stage.Parameters.AddWithValue("unitPrice", row.UnitPriceText);
            stage.Parameters.AddWithValue("status", row.Reason is null ? LoadedStatus : RejectedStatus);
            await stage.ExecuteNonQueryAsync(ct);

            if (row.Reason is null)
            {
                await using var move = new NpgsqlCommand("""
                    INSERT INTO stock_inventory (sku, name, warehouse, quantity, unit_price, updated_at)
                    VALUES (@sku, @name, @warehouse, @quantity, @unitPrice, now())
                    ON CONFLICT (sku) DO UPDATE SET name = EXCLUDED.name, warehouse = EXCLUDED.warehouse,
                        quantity = EXCLUDED.quantity, unit_price = EXCLUDED.unit_price, updated_at = now()
                    """, conn, tx);
                move.Parameters.AddWithValue("sku", row.Sku);
                move.Parameters.AddWithValue("name", row.Name);
                move.Parameters.AddWithValue("warehouse", row.Warehouse);
                move.Parameters.AddWithValue("quantity", row.Quantity);
                move.Parameters.AddWithValue("unitPrice", row.UnitPrice);
                await move.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await using var reject = new NpgsqlCommand("""
                    INSERT INTO stock_rejects (upload_id, row_no, sku, name, warehouse, quantity_text, unit_price_text, reason)
                    VALUES (@uploadId, @rowNo, @sku, @name, @warehouse, @quantity, @unitPrice, @reason)
                    """, conn, tx);
                reject.Parameters.AddWithValue("uploadId", uploadId);
                reject.Parameters.AddWithValue("rowNo", row.Row);
                reject.Parameters.AddWithValue("sku", row.Sku);
                reject.Parameters.AddWithValue("name", row.Name);
                reject.Parameters.AddWithValue("warehouse", row.Warehouse);
                reject.Parameters.AddWithValue("quantity", row.QuantityText);
                reject.Parameters.AddWithValue("unitPrice", row.UnitPriceText);
                reject.Parameters.AddWithValue("reason", row.Reason);
                await reject.ExecuteNonQueryAsync(ct);
            }
        }

        var loaded = rows.Count(r => r.Reason is null);
        var rejected = rows.Count - loaded;
        await using (var count = new NpgsqlCommand("UPDATE stock_uploads SET loaded = @loaded, rejected = @rejected WHERE id = @uploadId", conn, tx))
        {
            count.Parameters.AddWithValue("loaded", loaded);
            count.Parameters.AddWithValue("rejected", rejected);
            count.Parameters.AddWithValue("uploadId", uploadId);
            await count.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        var rejects = rows.Where(r => r.Reason is not null)
            .Select(r => new ShopStockReject(r.Row, r.Sku, r.Name, r.Warehouse, r.QuantityText, r.UnitPriceText, r.Reason!))
            .ToList();
        return new ShopStockUpload(uploadId, loaded, rejected, rejects);
    }

    private static async Task<IReadOnlyList<ShopStockReject>> RejectsAsync(NpgsqlConnection conn, int uploadId, CancellationToken ct)
    {
        var rejects = new List<ShopStockReject>();
        await using var read = new NpgsqlCommand("""
            SELECT row_no, sku, name, warehouse, quantity_text, unit_price_text, reason
            FROM stock_rejects
            WHERE upload_id = @uploadId
            ORDER BY row_no
            """, conn);
        read.Parameters.AddWithValue("uploadId", uploadId);
        await using var reader = await read.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rejects.Add(new ShopStockReject(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        }
        return rejects;
    }

    /// <summary>Reads the header and each data row. Row numbers start at 1 under the header.</summary>
    private static List<ParsedRow> Parse(string csv)
    {
        var lines = csv.Replace("\r\n", "\n").Split('\n').Where(line => line.Trim().Length > 0).ToList();
        if (lines.Count == 0 || !string.Equals(string.Join(",", SplitLine(lines[0])), Header, StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"The first line must be the column names: {Header}");
        if (lines.Count == 1) throw new FormatException("The file has no rows under the column names.");

        return lines.Skip(1).Select((line, i) => Check(i + 1, SplitLine(line))).ToList();
    }

    /// <summary>Plain checks only: the SKU is filled in, the quantity is a whole number (optional minus), the unit price is a plain number (optional dot).</summary>
    private static ParsedRow Check(int row, string[] cells)
    {
        var sku = Cell(cells, 0);
        var name = Cell(cells, 1);
        var warehouse = Cell(cells, 2);
        var quantityText = Cell(cells, 3);
        var unitPriceText = Cell(cells, 4);

        string? reason = null;
        var quantity = 0;
        var unitPrice = 0m;
        if (cells.Length != 5) reason = $"The row has {cells.Length} columns, it needs 5";
        else if (sku.Length == 0) reason = "The SKU is empty";
        else if (quantityText.Length == 0) reason = "The quantity is empty";
        else if (!WholeNumber.IsMatch(quantityText) || !int.TryParse(quantityText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out quantity))
            reason = $"The quantity \"{quantityText}\" is not a plain whole number";
        else if (unitPriceText.Length == 0) reason = "The unit price is empty";
        else if (!PlainDecimal.IsMatch(unitPriceText) || !decimal.TryParse(unitPriceText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out unitPrice))
            reason = $"The unit price \"{unitPriceText}\" is not a plain number";

        return new ParsedRow(row, sku, name, warehouse, quantityText, unitPriceText, reason, quantity, unitPrice);
    }

    /// <summary>Splits one CSV line. A comma inside double quotes stays in its cell, so "1,200" is one cell.</summary>
    private static string[] SplitLine(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') quoted = !quoted;
            else if (ch == ',' && !quoted)
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString().Trim());
        return cells.ToArray();
    }

    private static string Cell(string[] cells, int index) => index < cells.Length ? cells[index] : "";

    private sealed record ParsedRow(int Row, string Sku, string Name, string Warehouse, string QuantityText, string UnitPriceText,
        string? Reason, int Quantity, decimal UnitPrice);
}

public sealed record ShopStockItem(string Sku, string Name, string Warehouse, int Quantity, decimal UnitPrice, bool InCatalog);

/// <summary>A row as it came in the file, with the reason it was rejected.</summary>
public sealed record ShopStockReject(int Row, string Sku, string Name, string Warehouse, string Quantity, string UnitPrice, string Reason);

public sealed record ShopStockUpload(int UploadId, int Loaded, int Rejected, IReadOnlyList<ShopStockReject> Rejects);

public sealed record ShopStockState(IReadOnlyList<ShopStockItem> Inventory, ShopStockUpload? LastUpload);
