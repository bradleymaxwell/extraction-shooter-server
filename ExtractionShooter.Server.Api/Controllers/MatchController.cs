using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Matches;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace ExtractionShooter.Server.Api.Controllers;

[ApiController]
[Route("match")]
public class MatchController : ControllerBase
{
    private readonly MatchService _matchService;
    
    public MatchController(MatchService matchService)
    {
        _matchService = matchService;
    }

    [HttpPost(Name = "queue")]
    public async Task<IActionResult> Queue(QueueRequest request)
    {
        if (!await _matchService.QueueAsync(request.UserIds, MatchService.MapId))
        {
            return Conflict("One or more players are already queued or in a match.");
        }

        return Ok();
    }

    // TODO: take the user ID from the authenticated user rather than the request
    [HttpGet("status", Name = "match-status")]
    public async Task<IActionResult> GetStatus([FromQuery] string userId)
    {
        var status = await _matchService.GetStatusAsync(userId);
        return Ok(new MatchStatusResponse(JsonNamingPolicy.CamelCase.ConvertName(status.ToString())));
    }
}