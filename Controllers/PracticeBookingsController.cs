using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: a made-up visit table, kept apart from the real bookings, and plain-words questions about it.
/// Only totals and visit rows without names leave here.</summary>
[ApiController]
[Route("api/practice/bookings")]
public class PracticeBookingsController(PracticeBookingQuestions questions) : ControllerBase
{
    [HttpPost("load")]
    public async Task<IActionResult> Load([FromBody] PracticeLoadRequest request, CancellationToken ct)
    {
        try
        {
            await questions.LoadAsync(request.Visits ?? [], ct);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError("bad_visits", ex.Message));
        }
        return NoContent();
    }

    [HttpPost("clear")]
    public async Task<IActionResult> Clear(CancellationToken ct)
    {
        await questions.ClearAsync(ct);
        return NoContent();
    }

    [HttpPost("ask")]
    public async Task<IActionResult> Ask([FromBody] PracticeAskRequest request, CancellationToken ct)
    {
        var question = (request.Question ?? "").Trim();
        if (question.Length == 0 || question.Length > 300) return BadRequest(new ApiError("bad_question", "Type a question of up to 300 characters."));
        return Ok(await questions.AskAsync(question, ct));
    }
}

public sealed record PracticeLoadRequest(List<PracticeVisit>? Visits);

public sealed record PracticeAskRequest(string? Question);
