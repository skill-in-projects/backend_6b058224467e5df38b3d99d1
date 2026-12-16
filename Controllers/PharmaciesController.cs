using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Pharmacies near the clinic: public and read only, except the refresh, which asks Google once.</summary>
[ApiController]
[Route("api/pharmacies")]
public class PharmaciesController : ControllerBase
{
    private readonly NearbyPharmacies _pharmacies;

    public PharmaciesController(NearbyPharmacies pharmacies) => _pharmacies = pharmacies;

    /// <summary>GET api/pharmacies: the saved list, nearest first. Reads the database only.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await _pharmacies.ListAsync(ct));

    /// <summary>POST api/pharmacies/refresh: asks Google once and saves the list. Each press uses the project's credits.</summary>
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(CancellationToken ct) => Ok(await _pharmacies.RefreshAsync(ct));
}
