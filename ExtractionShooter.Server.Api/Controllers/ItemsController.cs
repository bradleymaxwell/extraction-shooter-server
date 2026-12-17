using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Stash;
using Microsoft.AspNetCore.Mvc;

namespace ExtractionShooter.Server.Api.Controllers;

[ApiController]
[Route("items")]
public class ItemsController : ControllerBase
{
    private readonly ItemCatalog _itemCatalog;

    public ItemsController(ItemCatalog itemCatalog)
    {
        _itemCatalog = itemCatalog;
    }

    /// <summary>The item manifest. It only changes on deploy, so clients can fetch it once and cache it.</summary>
    [HttpGet]
    public IActionResult GetAll()
    {
        return Ok(_itemCatalog.All.Select(i => new ItemResponse(i.Id, i.Name, i.Slot, i.Rarity, i.GearScore)).ToList());
    }
}
