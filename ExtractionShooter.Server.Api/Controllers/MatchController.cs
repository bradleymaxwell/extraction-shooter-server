using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Matches;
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
        await _matchService.QueueAsync(request.UserIds, MatchService.MapId);
        return Ok();
    }
}