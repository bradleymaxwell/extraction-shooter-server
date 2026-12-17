using ExtractionShooter.Server.Api.Contracts;
using ExtractionShooter.Server.Services.Users;
using Microsoft.AspNetCore.Mvc;

namespace ExtractionShooter.Server.Api.Controllers;

[ApiController]
[Route("user")]
public class UserController : ControllerBase
{
    private readonly UserService _userService;

    public UserController(UserService userService)
    {
        _userService = userService;
    }

    [HttpPost(Name = "create")]
    public async Task<IActionResult> Create()
    {
        var user = await _userService.CreateAsync();
        return Ok(new CreateUserResponse(user.UserId));
    }
}
