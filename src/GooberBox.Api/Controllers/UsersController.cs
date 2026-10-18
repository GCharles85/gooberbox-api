using Amazon.S3;
using GooberBox.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("users")]
[Authorize]
public class UsersController(GooberBoxDbContext db, IAmazonS3 s3, IConfiguration config, IWebHostEnvironment env) : ControllerBase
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

    // DELETE /users/me — delete the current account and all its data (ports delete.php deleteUser,
    // self branch): comments, messages, posts (+ their S3 objects), then the user row. Clears the cookie.
    [HttpDelete("me")]
    public async Task<IActionResult> DeleteMe(CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var myItems = await db.Items.Where(i => i.UploadedBy == me && i.UploadId != null)
            .Select(i => i.UploadId!).ToListAsync(ct);
        var paths = await db.Items.Where(i => i.UploadedBy == me && i.Path != null).Select(i => i.Path!).ToListAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Order matters (FKs): replies -> comments, messages -> users, user_ai_settings -> users.
        // Remove the user's own content AND everything attached to the user's posts (others' comments,
        // replies on those comments, and likes) so deleting an account leaves no orphans.
        await db.Replies.Where(r =>
            r.Username == me ||
            db.Comments.Any(c => c.CommentId == r.CommentId && (c.Username == me || (c.Name != null && myItems.Contains(c.Name)))))
            .ExecuteDeleteAsync(ct);
        await db.Comments.Where(c => c.Username == me || (c.Name != null && myItems.Contains(c.Name))).ExecuteDeleteAsync(ct);
        await db.Messages.Where(m => m.SenderUser == me || m.ReceiverUser == me).ExecuteDeleteAsync(ct);
        await db.UserLikes.Where(l => l.Username == me || myItems.Contains(l.UploadId)).ExecuteDeleteAsync(ct);
        await db.SavedItems.Where(s => s.Username == me || myItems.Contains(s.UploadId)).ExecuteDeleteAsync(ct);
        await db.Items.Where(i => i.UploadedBy == me).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM user_ai_settings WHERE user_id = {me}", ct);
        await db.Users.Where(u => u.Username == me).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);

        var bucket = config["S3:Bucket"] ?? "gooberbucketgc6788test";
        foreach (var path in paths)
        {
            try { await s3.DeleteObjectAsync(bucket, path, ct); } catch (AmazonS3Exception) { /* best effort */ }
        }

        Response.Cookies.Delete("gb_auth", new CookieOptions
        {
            HttpOnly = true,
            Secure = !env.IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            Path = "/",
        });
        return Ok(new { success = true, logout = true });
    }
}
