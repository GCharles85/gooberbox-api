using Amazon.S3;
using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("items")]
public class ItemsController(GooberBoxDbContext db, IAmazonS3 s3, IConfiguration config, TextModerationService moderation) : ControllerBase
{
    private bool IsAdmin(string user) => user == (config["Admin:Username"] ?? "bumbameal882");
    // GET /items  (via gateway: /api/items) — the community feed, most-liked first.
    // Anonymous allowed (mirrors legacy community.php); likedByMe/savedByMe are false when logged out
    // (no "me" to look up, so the sets are empty — same for both).
    [HttpGet]
    public async Task<IActionResult> Feed()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var liked = string.IsNullOrEmpty(me)
            ? new HashSet<string>()
            : (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync()).ToHashSet();
        var saved = string.IsNullOrEmpty(me)
            ? new HashSet<string>()
            : (await db.SavedItems.Where(s => s.Username == me).Select(s => s.UploadId).ToListAsync()).ToHashSet();

        // Hide posts by anyone the viewer restricted/blocked (and anyone who blocked them — block is mutual).
        var hidden = await db.FeedHiddenAuthorsAsync(me);

        // The viewer's own posts first (newest first, by Id), then everyone else's by most-liked. The two
        // groups are separated by the primary sort, so the CASE secondary key only ever compares within a
        // group (Id among own, Likes among others). For anonymous viewers (me ""), UploadedBy == me is
        // false for all rows, so this reduces to the most-liked ordering.
        var items = await db.Items
            .Where(i => i.UploadId != null)
            .OrderByDescending(i => i.UploadedBy == me)
            .ThenByDescending(i => i.UploadedBy == me ? i.Id : i.Likes)
            .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .ToListAsync();

        var feed = items
            .Where(i => i.UploadedBy == null || !hidden.Contains(i.UploadedBy))
            .Select(i => new
        {
            fileId = i.UploadId,
            path = i.Path,
            likes = i.Likes,
            uploadedBy = i.UploadedBy,
            likedByMe = liked.Contains(i.UploadId!),
            savedByMe = saved.Contains(i.UploadId!),
        });
        return Ok(feed);
    }

    // GET /items/{fileId} — one post, in the same shape as the feed. Anonymous allowed (the post is
    // public), so a shared /p/<fileId> link opens for anyone. 404 if it doesn't exist. Literal routes
    // ("saved", "mine") win over this {fileId} param in attribute routing, so there's no collision.
    [HttpGet("{fileId}")]
    public async Task<IActionResult> GetOne(string fileId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var item = await db.Items
            .Where(i => i.UploadId == fileId)
            .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .FirstOrDefaultAsync();
        if (item is null) return NotFound(new { error = "Post not found" });

        var likedByMe = !string.IsNullOrEmpty(me) &&
            await db.UserLikes.AnyAsync(l => l.Username == me && l.UploadId == fileId);
        var savedByMe = !string.IsNullOrEmpty(me) &&
            await db.SavedItems.AnyAsync(s => s.Username == me && s.UploadId == fileId);

        return Ok(new
        {
            fileId = item.UploadId,
            path = item.Path,
            likes = item.Likes,
            uploadedBy = item.UploadedBy,
            likedByMe,
            savedByMe,
        });
    }

    // GET /items/mine — the current user's own posts + profile stats (post count, total likes).
    [HttpGet("mine")]
    [Authorize]
    public async Task<IActionResult> Mine()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var liked = (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync()).ToHashSet();
        var saved = (await db.SavedItems.Where(s => s.Username == me).Select(s => s.UploadId).ToListAsync()).ToHashSet();
        var items = await db.Items
            .Where(i => i.UploadId != null && i.UploadedBy == me)
            .OrderByDescending(i => i.Likes)
            .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .ToListAsync();

        var posts = items.Select(i => new
        {
            fileId = i.UploadId,
            path = i.Path,
            likes = i.Likes,
            uploadedBy = i.UploadedBy,
            likedByMe = liked.Contains(i.UploadId!),
            savedByMe = saved.Contains(i.UploadId!),
        }).ToList();

        var followers = await db.UserFollows.CountAsync(f => f.FollowedUser == me);
        var following = await db.UserFollows.CountAsync(f => f.FollowerUser == me);

        return Ok(new { postCount = posts.Count, totalLikes = posts.Sum(p => p.likes), followers, following, posts });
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

    // DELETE /items/{fileId} — delete a post (owner or admin). Ports delete.php deletePost:
    // remove its comments + the items row (transaction), then the S3 object.
    [HttpDelete("{fileId}")]
    [Authorize]
    public async Task<IActionResult> DeletePost(string fileId, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        // Match by uploadId, or fall back to the filename inside Path (older rows can have null uploadId).
        var item = await db.Items.FirstOrDefaultAsync(
            i => i.UploadId == fileId || (i.Path != null && i.Path.Contains(fileId)), ct);
        if (item is null) return NotFound(new { error = "Post not found" });
        if (item.UploadedBy != me && !IsAdmin(me)) return Forbid();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Replies -> Comments FK: clear replies on this post's comments before the comments.
        await db.Replies.Where(r => db.Comments.Any(c => c.CommentId == r.CommentId && c.Name == fileId)).ExecuteDeleteAsync(ct);
        await db.Comments.Where(c => c.Name == fileId).ExecuteDeleteAsync(ct);
        await db.UserLikes.Where(l => l.UploadId == fileId).ExecuteDeleteAsync(ct);
        await db.SavedItems.Where(s => s.UploadId == fileId).ExecuteDeleteAsync(ct);
        await db.Items.Where(i => i.Id == item.Id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);

        if (!string.IsNullOrEmpty(item.Path))
        {
            try { await s3.DeleteObjectAsync(config["S3:Bucket"] ?? "gooberbucketgc6788test", item.Path, ct); }
            catch (AmazonS3Exception) { /* row is gone; S3 cleanup is best-effort */ }
        }
        return Ok(new { success = "Post deleted successfully" });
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

    // POST /items/{fileId}/save — toggle the current user's private bookmark. Direction decided from the
    // DB (not a client flag), so it can't desync. No counter on items — saves are private, nothing public
    // to count. The UNIQUE(username, uploadId) on saved_items keeps this idempotent.
    [HttpPost("{fileId}/save")]
    [Authorize]
    public async Task<IActionResult> ToggleSave(string fileId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        if (!await db.Items.AnyAsync(i => i.UploadId == fileId))
            return NotFound(new { error = "Item not found" });

        var existing = await db.SavedItems.FirstOrDefaultAsync(s => s.Username == me && s.UploadId == fileId);
        string action;
        if (existing is null)
        {
            db.SavedItems.Add(new SavedItem { Username = me, UploadId = fileId });
            action = "saved";
        }
        else
        {
            db.SavedItems.Remove(existing);
            action = "unsaved";
        }
        await db.SaveChangesAsync();

        return Ok(new { success = true, action, fileId });
    }

    // GET /items/saved — the current user's bookmarked posts, most-recently-saved first (saved_items.id
    // DESC). Same shape as the feed. savedByMe is always true here; likedByMe computed as usual. Saved
    // rows whose item was deleted won't join, so they're simply absent (and cleanup removes them anyway).
    [HttpGet("saved")]
    [Authorize]
    public async Task<IActionResult> Saved()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var liked = (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync()).ToHashSet();

        var rows = await db.SavedItems
            .Where(s => s.Username == me)
            .OrderByDescending(s => s.Id)
            .Join(db.Items.Where(i => i.UploadId != null),
                s => s.UploadId, i => i.UploadId,
                (s, i) => new { s.Id, i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .ToListAsync();

        var posts = rows.Select(i => new
        {
            fileId = i.UploadId,
            path = i.Path,
            likes = i.Likes,
            uploadedBy = i.UploadedBy,
            likedByMe = liked.Contains(i.UploadId!),
            savedByMe = true,
        });
        return Ok(posts);
    }

    // GET /items/following — posts by people the current user follows, newest first (items.ID DESC).
    // Same shape as the feed. Applies the same restrict/block hiding as the main feed. Empty array when
    // the user follows no one (or none of them have posts).
    [HttpGet("following")]
    [Authorize]
    public async Task<IActionResult> Following()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var followed = await db.UserFollows.Where(f => f.FollowerUser == me).Select(f => f.FollowedUser).ToListAsync();
        if (followed.Count == 0) return Ok(Array.Empty<object>());

        var liked = (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync()).ToHashSet();
        var saved = (await db.SavedItems.Where(s => s.Username == me).Select(s => s.UploadId).ToListAsync()).ToHashSet();
        var hidden = await db.FeedHiddenAuthorsAsync(me);

        var items = await db.Items
            .Where(i => i.UploadId != null && i.UploadedBy != null && followed.Contains(i.UploadedBy))
            .OrderByDescending(i => i.Id)
            .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
            .ToListAsync();

        var feed = items
            .Where(i => i.UploadedBy == null || !hidden.Contains(i.UploadedBy))
            .Select(i => new
            {
                fileId = i.UploadId,
                path = i.Path,
                likes = i.Likes,
                uploadedBy = i.UploadedBy,
                likedByMe = liked.Contains(i.UploadId!),
                savedByMe = saved.Contains(i.UploadId!),
            });
        return Ok(feed);
    }

    // GET /items/{fileId}/comments — comments on a post, oldest first. Anonymous allowed.
    [HttpGet("{fileId}/comments")]
    public async Task<IActionResult> GetComments(string fileId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var comments = await db.Comments
            .Where(c => c.Name == fileId)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new { id = c.CommentId, content = c.Content, username = c.Username, createdAt = c.CreatedAt })
            .ToListAsync();

        // Block is mutual: hide comments by anyone blocked in either direction. (Restrict keeps comments.)
        var blocked = await db.MutualBlockedAsync(me);
        if (blocked.Count > 0)
            comments = comments.Where(c => c.username == null || !blocked.Contains(c.username)).ToList();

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
        if (moderation.Check(content).Flagged)
            return BadRequest(new { error = TextModerationService.Warning, reason = "language" });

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
