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
        var pwError = ValidatePassword(c.Password);
        if (pwError is not null) return BadRequest(new { error = pwError });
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

    // Strong-password policy, enforced on registration only (existing users keep their hashes).
    // Returns null if OK, otherwise the first failed rule as a user-facing message.
    //
    // ASCII-only character classes, matching the frontend regexes EXACTLY (passwordChecks in App.tsx):
    // [a-z], [A-Z], [0-9], and symbol = [^A-Za-z0-9]. Deliberately NOT char.IsLower/IsDigit/etc, which
    // are Unicode-aware and would disagree with the client (e.g. 'é' or '٣' would be a letter/digit
    // server-side but a symbol client-side). Both sides compare UTF-16 units for the repeat check.
    private static string? ValidatePassword(string pw)
    {
        static bool IsLowerAscii(char ch) => ch is >= 'a' and <= 'z';
        static bool IsUpperAscii(char ch) => ch is >= 'A' and <= 'Z';
        static bool IsDigitAscii(char ch) => ch is >= '0' and <= '9';
        static bool IsAlnumAscii(char ch) => IsLowerAscii(ch) || IsUpperAscii(ch) || IsDigitAscii(ch);

        if (pw.Length < 8) return "Password must be at least 8 characters.";
        if (!pw.Any(IsLowerAscii)) return "Password must include a lowercase letter.";
        if (!pw.Any(IsUpperAscii)) return "Password must include an uppercase letter.";
        if (!pw.Any(IsDigitAscii)) return "Password must include a number.";
        if (!pw.Any(ch => !IsAlnumAscii(ch))) return "Password must include a symbol.";
        for (var i = 1; i < pw.Length; i++)
            if (pw[i] == pw[i - 1]) return "Password must not repeat the same character twice in a row.";
        return null;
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
