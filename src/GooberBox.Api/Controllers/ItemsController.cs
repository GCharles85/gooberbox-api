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

    public record SaveItemInput(string? Name, string? Path, string? UploadId, string? Keywords, string? Description);

    // POST /items — insert an items row (uploaded_by = the JWT user). Ports save_video_item.php's DB
    // insert; the S3 upload is handled by VideoStoreService in the generation flow.
    [HttpPost]
    [Authorize]
    public async Task<IActionResult> Save([FromBody] SaveItemInput input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(input?.Name) || string.IsNullOrWhiteSpace(input.Path) || string.IsNullOrWhiteSpace(input.UploadId))
            return BadRequest(new { status = "error", message = "Missing required field (name, path, uploadId)" });

        static string Trunc(string s, int max) => s.Length <= max ? s : s[..max];

        var item = new Item
        {
            Name = Trunc(input.Name.Trim(), 100),
            Keywords = Trunc(string.IsNullOrWhiteSpace(input.Keywords) ? "dream, video, generated" : input.Keywords!.Trim(), 100),
            Path = Trunc(input.Path.Trim(), 100),
            Description = string.IsNullOrWhiteSpace(input.Description) ? $"Dream video generated on {DateTime.Now:yyyy-MM-dd HH:mm:ss}" : input.Description,
            UploadedBy = me,
            UploadId = input.UploadId.Trim(),
        };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return Ok(new { status = "success", message = "Video saved to items table", itemId = item.Id });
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

    // GET /items/{fileId}/comments — comments on a post, oldest first. Anonymous allowed.
    [HttpGet("{fileId}/comments")]
    public async Task<IActionResult> GetComments(string fileId)
    {
        var comments = await db.Comments
            .Where(c => c.Name == fileId)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new { id = c.CommentId, content = c.Content, username = c.Username, createdAt = c.CreatedAt })
            .ToListAsync();
        return Ok(comments);
    }

    public record CommentInput(string? Content);

    // POST /items/{fileId}/comments — add a comment. Replaces legacy post_comment.php, but
    // ENFORCES login (the legacy version inserted a null username when logged out — the "null Today" bug).
    [HttpPost("{fileId}/comments")]
    [Authorize]
    public async Task<IActionResult> AddComment(string fileId, [FromBody] CommentInput input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var content = input?.Content?.Trim() ?? "";
        if (content.Length == 0)
            return BadRequest(new { success = false, message = "Missing required fields" });

        if (!await db.Items.AnyAsync(i => i.UploadId == fileId))
            return NotFound(new { error = "Item not found" });

        var comment = new Comment { Username = me, Content = content, Name = fileId };
        db.Comments.Add(comment);
        await db.SaveChangesAsync();
        await db.Entry(comment).ReloadAsync(); // pick up the DB-generated CreatedAt

        return Ok(new
        {
            success = true,
            comment = new { id = comment.CommentId, content = comment.Content, username = comment.Username, createdAt = comment.CreatedAt },
        });
    }
}
