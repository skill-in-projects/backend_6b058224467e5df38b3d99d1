using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Search by meaning over the treatments: public, read only (the answer is written from the clinic's own list).</summary>
[ApiController]
[Route("api/treatments")]
public class TreatmentSearchController : ControllerBase
{
    private readonly TreatmentSearch _search;

    public TreatmentSearchController(TreatmentSearch search) => _search = search;

    /// <summary>GET api/treatments/search?question=something for back pain: the 3 closest treatments and a short answer
    /// written from them. Each search uses the project's credits.</summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? question, CancellationToken ct)
    {
        var text = (question ?? "").Trim();
        if (text.Length == 0 || text.Length > TreatmentSearch.MaxQueryLength)
            return this.Error(new ApiError("bad_question", $"Type a question of up to {TreatmentSearch.MaxQueryLength} characters."));
        return Ok(await _search.SearchAsync(text, ct));
    }
}
