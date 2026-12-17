using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Inbox;
using Microsoft.AspNetCore.Mvc;

namespace ExtractionShooter.Server.Api.Controllers;

[ApiController]
[Route("inbox")]
public class InboxController : ControllerBase
{
    private readonly InboxService _inboxService;

    public InboxController(InboxService inboxService)
    {
        _inboxService = inboxService;
    }

    // TODO: take the user ID from the authenticated user rather than the request
    [HttpGet(Name = "get-inbox")]
    public async Task<IActionResult> Get([FromQuery] string userId)
    {
        var items = await _inboxService.GetAsync(userId);
        return Ok(new InboxResponse(items.Select(i => new InboxResponse.InboxItem(i.InstanceId, i.ConfigId)).ToList()));
    }

    [HttpPost("claim", Name = "claim-inbox")]
    public async Task<IActionResult> Claim(ClaimInboxRequest request)
    {
        var result = await _inboxService.ClaimAsync(request.UserId, request.ItemInstanceIds);
        if (result is null)
        {
            return Conflict("Can't claim inbox items while queued or in a match.");
        }

        return Ok(new ClaimInboxResponse(
            result.ClaimedItems.Select(i => new ClaimInboxResponse.ClaimedItem(i.InstanceId, i.ConfigId)).ToList(),
            result.RemainingCount));
    }
}
