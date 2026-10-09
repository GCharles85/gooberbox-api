using GooberBox.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("users")]
[Authorize]
public class UsersController(GooberBoxDbContext db) : ControllerBase
{
    // GET /users/search?term=...   (via gateway: /api/users/search)
    // Replaces legacy api/search_users.php. Returns a JSON array of matching usernames,
    // excluding the current user; role='user' only; max 10.
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? term)
    {
        term = term?.Trim() ?? "";
        if (term.Length < 2)
            return BadRequest(new { error = "Search term too short" });

        var me = User.FindFirst("sub")?.Value ?? "";
        var like = $"%{term}%";

        var users = await db.Users
            .Where(u => u.Role == "user" && u.Username != me && EF.Functions.Like(u.Username, like))
            .OrderBy(u => u.Username)
            .Select(u => u.Username)
            .Take(10)
            .ToListAsync();

        return Ok(users);
    }
}
