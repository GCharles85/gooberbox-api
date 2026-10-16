using System.Text.RegularExpressions;
using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("auth")]
public class AuthController(
    GooberBoxDbContext db,
    JwtService jwt,
    IWebHostEnvironment env,
    EmailService email,
    PasswordResetService reset,
    TextModerationService moderation,
    IConfiguration config,
    ILogger<AuthController> logger) : ControllerBase
{
    public const string CookieName = "gb_auth";

    // Secure cookies everywhere except local http dev — prod is served over HTTPS (CloudFront).
    private bool SecureCookie => !env.IsDevelopment();

    public record Credentials(string Username, string Password, string? Email = null);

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
        return Ok(new { username = user.Username, role = user.Role, email = user.Email });
    }

    // POST /auth/register — email is optional (needed only for password reset later).
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] Credentials c)
    {
        if (string.IsNullOrWhiteSpace(c.Username) || string.IsNullOrWhiteSpace(c.Password))
            return BadRequest(new { error = "Username and password are required" });
        var pwError = ValidatePassword(c.Password);
        if (pwError is not null) return BadRequest(new { error = pwError });
        if (await db.Users.AnyAsync(u => u.Username == c.Username))
            return Conflict(new { error = "Username already taken" });

        var emailAddr = NormalizeEmail(c.Email);
        if (emailAddr is not null)
        {
            if (!IsValidEmail(emailAddr)) return BadRequest(new { error = "That email address doesn't look valid." });
            if (EmailHasProfanity(emailAddr)) return BadRequest(new { error = TextModerationService.Warning, reason = "language" });
            if (await db.Users.AnyAsync(u => u.Email == emailAddr)) return Conflict(new { error = "That email is already in use." });
        }

        var user = new User
        {
            Username = c.Username,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(c.Password), // bcrypt, compatible with PHP password_verify
            Role = "user",
            Email = emailAddr,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        IssueCookie(user);
        return Ok(new { username = user.Username, role = user.Role, email = user.Email });
    }

    // GET /auth/me — who am I (reads the JWT cookie, plus the current email from the DB)
    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var username = User.FindFirst("sub")?.Value;
        var email = username is null
            ? null
            : await db.Users.Where(u => u.Username == username).Select(u => u.Email).FirstOrDefaultAsync();
        return Ok(new { username, role = User.FindFirst("role")?.Value, email });
    }

    public record EmailInput(string? Email);

    // PATCH /auth/email — set, change, or clear the current user's email (blank/null clears it).
    [HttpPatch("email")]
    [Authorize]
    public async Task<IActionResult> UpdateEmail([FromBody] EmailInput input)
    {
        var username = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(username)) return Unauthorized();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
        if (user is null) return Unauthorized();

        var emailAddr = NormalizeEmail(input?.Email);
        if (emailAddr is not null)
        {
            if (!IsValidEmail(emailAddr)) return BadRequest(new { error = "That email address doesn't look valid." });
            if (EmailHasProfanity(emailAddr)) return BadRequest(new { error = TextModerationService.Warning, reason = "language" });
            if (await db.Users.AnyAsync(u => u.Email == emailAddr && u.UserId != user.UserId))
                return Conflict(new { error = "That email is already in use." });
        }
        user.Email = emailAddr;
        await db.SaveChangesAsync();
        return Ok(new { email = user.Email });
    }

    public record ForgotInput(string? Identifier);

    // POST /auth/forgot — take a username OR email; if it matches an account that has an email on file,
    // send a reset link there. ALWAYS returns the same response so it can't be used to probe which
    // usernames/emails exist.
    [HttpPost("forgot")]
    public async Task<IActionResult> Forgot([FromBody] ForgotInput input, CancellationToken ct)
    {
        var id = (input?.Identifier ?? "").Trim();
        if (id.Length > 0)
        {
            var idLower = id.ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(
                u => u.Username == id || (u.Email != null && u.Email == idLower), ct);
            if (user is not null && !string.IsNullOrEmpty(user.Email))
            {
                var token = reset.Issue(user);
                var baseUrl = (config["App:BaseUrl"] ?? "https://gooberboks.com").TrimEnd('/');
                var link = $"{baseUrl}/reset?token={Uri.EscapeDataString(token)}";
                // Dev-only: surface the link in the logs so reset can be tested without the mailbox.
                if (env.IsDevelopment())
                    logger.LogInformation("DEV password-reset link for {User}: {Link}", user.Username, link);
                try { await email.SendPasswordResetAsync(user.Email!, user.Username, link, ct); }
                catch (Exception ex) { logger.LogError(ex, "Password-reset email failed for {User}", user.Username); }
            }
        }
        return Ok(new { ok = true });
    }

    public record ResetInput(string? Token, string? Password);

    // POST /auth/reset — verify the token (signature + 10-min expiry, bound to the current hash), enforce
    // the password policy, set the new hash. No auto-login; the client returns the user to /login.
    [HttpPost("reset")]
    public async Task<IActionResult> Reset([FromBody] ResetInput input)
    {
        const string invalid = "This reset link is invalid or has expired.";
        var parsed = reset.Read(input?.Token);
        if (parsed is null) return BadRequest(new { error = invalid });
        var (userId, exp, sig) = parsed.Value;
        if (reset.IsExpired(exp)) return BadRequest(new { error = invalid });

        var user = await db.Users.FirstOrDefaultAsync(u => u.UserId == userId);
        if (user is null || !reset.Verify(userId, exp, sig, user.PasswordHash))
            return BadRequest(new { error = invalid });

        var pwError = ValidatePassword(input?.Password ?? "");
        if (pwError is not null) return BadRequest(new { error = pwError });

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(input!.Password);
        await db.SaveChangesAsync();
        return Ok(new { ok = true });
    }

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

    private static string? NormalizeEmail(string? raw)
    {
        var e = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(e) ? null : e;
    }

    // Permissive format check: something@something.tld with no spaces. Real validation is deliverability,
    // which only sending can confirm.
    private static bool IsValidEmail(string email) => Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$");

    // Screen an email for profanity. The separators (@ . _ - +) become spaces so the moderation filter
    // sees the local part as word tokens (catches "foul.word@…" and standalone foul words); profanity
    // concatenated into one token can still slip, the same deterrent limit as elsewhere.
    private bool EmailHasProfanity(string email) =>
        moderation.Check(email.Replace('@', ' ').Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').Replace('+', ' ')).Flagged;

    // Strong-password policy, enforced on registration and reset (existing users keep their hashes at login).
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
