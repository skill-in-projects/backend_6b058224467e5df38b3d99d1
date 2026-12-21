using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: the stock upload and the shop stock list. Public, since the practice data is made up.</summary>
[ApiController]
[Route("api/shop-stock")]
public class ShopStockController(ShopStock stock) : ControllerBase
{
    /// <summary>GET api/shop-stock/state: the inventory table and the newest upload's counts and rejected rows.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct) => Ok(await stock.StateAsync(ct));

    /// <summary>POST api/shop-stock/upload: loads a CSV file. Rows that fail a check are listed as rejected, not loaded.</summary>
    [HttpPost("upload")]
    public async Task<IActionResult> Upload([FromBody] ShopStockUploadRequest request, CancellationToken ct)
    {
        var csv = request.Csv ?? "";
        if (csv.Trim().Length == 0 || csv.Length > ShopStock.MaxFileLength)
            return this.Error(new ApiError("bad_file", $"Choose a CSV file of up to {ShopStock.MaxFileLength} characters."));
        try
        {
            return Ok(await stock.UploadAsync(csv, ct));
        }
        catch (FormatException ex)
        {
            return this.Error(new ApiError("bad_header", ex.Message));
        }
    }
}

public sealed record ShopStockUploadRequest(string? Csv);
