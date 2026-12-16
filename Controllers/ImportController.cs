using Backend.Domain;
using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Checks a pasted old-system visit list. Nothing is saved here.</summary>
[ApiController]
[Route("api/import")]
public class ImportController : ControllerBase
{
    private readonly CatalogStore _catalog;
    private readonly ClinicOptions _options;

    public ImportController(CatalogStore catalog, ClinicOptions options)
    {
        _catalog = catalog;
        _options = options;
    }

    /// <summary>POST api/import/check: says for each row whether it is ready or refused, and why.</summary>
    [HttpPost("check")]
    public async Task<IActionResult> Check([FromBody] ImportCheckRequest request, CancellationToken ct = default)
    {
        var services = (await _catalog.ServicesAsync(ct)).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            return Ok(VisitImportCheck.Check(request.Csv ?? "", services, _options.TimeZone()));
        }
        catch (FormatException ex)
        {
            return BadRequest(new ApiError("bad_header", ex.Message));
        }
    }
}
