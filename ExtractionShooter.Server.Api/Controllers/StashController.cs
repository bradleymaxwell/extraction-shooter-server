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

    // TODO: take the user ID from the authenticated user rather than the request
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string userId)
    {
        var stashSlots = await _stashService.GetAsync(userId);
        return Ok(new StashResponse(stashSlots.Select(s => new StashResponse.StashSlot(s.Slot, s.Item.InstanceId, s.Item.ConfigId, s.IsEquipped)).ToList()));
    }

    [HttpPost(Name = "equip")]
    public async Task<IActionResult> Equip(EquipRequest request)
    {
        return await _stashService.EquipAsync(request.UserId, request.Slot) switch
        {
            EquipResult.Equipped => Ok(),
            EquipResult.SlotEmpty => NotFound($"Stash slot {request.Slot} is empty."),
            EquipResult.MatchLocked => Conflict("Can't change loadout while queued or in a match."),
            var result => throw new InvalidOperationException($"Unhandled equip result {result}.")
        };
    }
}
