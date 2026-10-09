using GooberBox.Api.Data;
using GooberBox.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("items")]
public class ItemsController(GooberBoxDbContext db) : ControllerBase
{
    // GET /items  (via gateway: /api/items) — the community feed, most-liked first.
    // Anonymous allowed (mirrors legacy community.php); likedByMe is false when logged out.
    [HttpGet]
    public async Task<IActionResult> Feed()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var liked = string.IsNullOrEmpty(me)
            ? new HashSet<string>()
            : (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync()).ToHashSet();

        var items = await db.Items
            .Where(i => i.UploadId != null)
            .OrderByDescending(i => i.Likes)
            .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .ToListAsync();

        var feed = items.Select(i => new
        {
            fileId = i.UploadId,
            path = i.Path,
            likes = i.Likes,
            uploadedBy = i.UploadedBy,
            likedByMe = liked.Contains(i.UploadId!),
        });
        return Ok(feed);
    }

    // POST /items/{fileId}/like — toggle the current user's like. Replaces legacy toggle_like.php,
    // but decides the direction from the DB (not a client-supplied flag), so it can't desync.
    [HttpPost("{fileId}/like")]
    [Authorize]
    public async Task<IActionResult> ToggleLike(string fileId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        if (!await db.Items.AnyAsync(i => i.UploadId == fileId))
            return NotFound(new { error = "Item not found" });

        await using var tx = await db.Database.BeginTransactionAsync();

        var existing = await db.UserLikes.FirstOrDefaultAsync(l => l.Username == me && l.UploadId == fileId);
        string action;
        if (existing is null)
        {
            db.UserLikes.Add(new UserLike { Username = me, UploadId = fileId });
            await db.SaveChangesAsync();
            await db.Items.Where(i => i.UploadId == fileId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Likes, i => i.Likes + 1));
            action = "liked";
        }
        else
        {
            db.UserLikes.Remove(existing);
            await db.SaveChangesAsync();
            await db.Items.Where(i => i.UploadId == fileId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Likes, i => i.Likes > 0 ? i.Likes - 1 : 0));
            action = "unliked";
        }

        var newLikeCount = await db.Items.Where(i => i.UploadId == fileId).Select(i => i.Likes).FirstAsync();
        await tx.CommitAsync();

        return Ok(new { success = true, action, fileId, newLikeCount });
    }
}
