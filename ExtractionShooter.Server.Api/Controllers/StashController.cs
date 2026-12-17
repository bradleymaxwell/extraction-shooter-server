using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Stash;
using Microsoft.AspNetCore.Mvc;

namespace ExtractionShooter.Server.Api.Controllers;

[ApiController]
[Route("stash")]
public class StashController : ControllerBase
{
    private readonly StashService _stashService;

    public StashController(StashService stashService)
    {
        _stashService = stashService;
    }

    [HttpPost("equip-best", Name = "equip-best")]
    public async Task<IActionResult> EquipBest(EquipBestRequest request)
    {
        // TODO: take the user ID from the authenticated user rather than the request body
        if (!await _stashService.EquipBestAsync(request.UserId))
        {
            return Conflict("Can't change loadout while queued or in a match.");
        }

        return Ok();
    }
}
