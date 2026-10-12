using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("auth")]
public class AuthController(GooberBoxDbContext db, JwtService jwt, IWebHostEnvironment env) : ControllerBase
{
    public const string CookieName = "gb_auth";

    // Secure cookies everywhere except local http dev — prod is served over HTTPS (CloudFront).
    private bool SecureCookie => !env.IsDevelopment();

    public record Credentials(string Username, string Password);

    // POST /auth/login  (via gateway: /api/auth/login)
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] Credentials c)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == c.Username);
        // Verifies the existing PHP bcrypt hashes ($2y$...) — no password resets needed.
        if (user is null || string.IsNullOrEmpty(user.PasswordHash) ||
            !BCrypt.Net.BCrypt.Verify(c.Password, user.PasswordHash))
        {
            return Unauthorized(new { error = "Invalid username or password" });
        }
        IssueCookie(user);
        return Ok(new { username = user.Username, role = user.Role });
    }

    // POST /auth/register
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] Credentials c)
    {
        if (string.IsNullOrWhiteSpace(c.Username) || string.IsNullOrWhiteSpace(c.Password))
            return BadRequest(new { error = "Username and password are required" });
        if (await db.Users.AnyAsync(u => u.Username == c.Username))
            return Conflict(new { error = "Username already taken" });

        var user = new User
        {
            Username = c.Username,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(c.Password), // bcrypt, compatible with PHP password_verify
            Role = "user",
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        IssueCookie(user);
        return Ok(new { username = user.Username, role = user.Role });
    }

    // GET /auth/me — who am I (reads the JWT cookie)
    [HttpGet("me")]
    [Authorize]
    public IActionResult Me() => Ok(new
    {
        username = User.FindFirst("sub")?.Value,
        role = User.FindFirst("role")?.Value,
    });

    // POST /auth/logout
    [HttpPost("logout")]
    public IActionResult Logout()
    {
        // Match the attributes the cookie was set with, so the browser actually clears it.
        Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = SecureCookie,
            SameSite = SameSiteMode.Lax,
            Path = "/",
        });
        return Ok(new { ok = true });
    }

    private void IssueCookie(User user)
    {
        var (token, expiresUtc) = jwt.Issue(user.Username, user.Role);
        Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = SecureCookie,
            SameSite = SameSiteMode.Lax,
            Expires = expiresUtc,
            Path = "/",
        });
    }
}
