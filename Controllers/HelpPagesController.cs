using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: the help page editor and the test question. Public, since the practice page holds made-up text.</summary>
[ApiController]
[Route("api/help")]
public class HelpPagesController(HelpPages pages) : ControllerBase
{
    /// <summary>GET api/help/page: the practice page with its pieces, in order.</summary>
    [HttpGet("page")]
    public async Task<IActionResult> Get(CancellationToken ct) => Ok(await pages.GetAsync(ct));

    /// <summary>PUT api/help/page: saves the text and cuts it into pieces again. Each save may use the project's credits.</summary>
    [HttpPut("page")]
    public async Task<IActionResult> Save([FromBody] HelpPageSaveRequest request, CancellationToken ct)
    {
        var body = request.Body ?? "";
        if (body.Trim().Length == 0 || body.Length > HelpPages.MaxBodyLength)
            return this.Error(new ApiError("bad_body", $"Type the page text, up to {HelpPages.MaxBodyLength} characters."));
        if (request.CutMode is not HelpPages.CutParagraph)
            return this.Error(new ApiError("bad_cut", "Choose how to cut the page."));
        return Ok(await pages.SaveAsync(body, request.CutMode, ct));
    }

    /// <summary>GET api/help/search?question=...: the single closest piece of the saved page.</summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? question, CancellationToken ct)
    {
        var text = (question ?? "").Trim();
        if (text.Length == 0 || text.Length > TreatmentSearch.MaxQueryLength)
            return this.Error(new ApiError("bad_question", $"Type a question of up to {TreatmentSearch.MaxQueryLength} characters."));
        return Ok(await pages.SearchAsync(text, ct));
    }
}

public sealed record HelpPageSaveRequest(string? Body, string? CutMode);
