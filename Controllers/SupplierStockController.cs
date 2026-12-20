using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: the supplier stock import. Public, since the practice data is made up.</summary>
[ApiController]
[Route("api/supplier-stock")]
public class SupplierStockController(SupplierStock stock) : ControllerBase
{
    /// <summary>GET api/supplier-stock/state: the inventory table and the rows kept aside by the newest import.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct) => Ok(await stock.StateAsync(ct));

    /// <summary>POST api/supplier-stock/import: loads a CSV file. Rows that fail a check are kept aside, not loaded.</summary>
    [HttpPost("import")]
    public async Task<IActionResult> Import([FromBody] SupplierStockImportRequest request, CancellationToken ct)
    {
        var csv = request.Csv ?? "";
        if (csv.Trim().Length == 0 || csv.Length > SupplierStock.MaxFileLength)
            return this.Error(new ApiError("bad_file", $"Choose a CSV file of up to {SupplierStock.MaxFileLength} characters."));
        try
        {
            return Ok(await stock.ImportAsync(csv, ct));
        }
        catch (FormatException ex)
        {
            return this.Error(new ApiError("bad_header", ex.Message));
        }
    }
}

public sealed record SupplierStockImportRequest(string? Csv);
