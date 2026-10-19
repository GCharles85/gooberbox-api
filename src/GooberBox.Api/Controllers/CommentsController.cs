using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

// Comment-centric operations keyed by the global CommentID: delete (ports delete.php deleteComment)
// and replies (ports post_replies.php + a list endpoint).
[ApiController]
[Route("comments")]
public class CommentsController(GooberBoxDbContext db, IConfiguration config, TextModerationService moderation) : ControllerBase
{
    private bool IsAdmin(string user) => user == (config["Admin:Username"] ?? "bumbameal882");

    // DELETE /comments/{commentId} — owner or admin only.
    [HttpDelete("{commentId:int}")]
    [Authorize]
    public async Task<IActionResult> Delete(int commentId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var comment = await db.Comments.FindAsync(commentId);
        if (comment is null) return NotFound(new { error = "Comment not found" });
        if (comment.Username != me && !IsAdmin(me)) return Forbid();

        // Replies have an FK to the comment, so remove them first.
        await db.Replies.Where(r => r.CommentId == commentId).ExecuteDeleteAsync();
        db.Comments.Remove(comment);
        await db.SaveChangesAsync();
        return Ok(new { success = "Comment deleted successfully" });
    }

    // GET /comments/{commentId}/replies — oldest first, anonymous ok.
    [HttpGet("{commentId:int}/replies")]
    public async Task<IActionResult> GetReplies(int commentId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var replies = await db.Replies
            .Where(r => r.CommentId == commentId)
            .OrderBy(r => r.CreatedAt)
            .Select(r => new { id = r.ReplyId, username = r.Username, name = r.Name, content = r.Content, createdAt = r.CreatedAt })
            .ToListAsync();

        // Block is mutual: hide replies by anyone blocked in either direction. (Restrict keeps replies.)
        var blocked = await db.MutualBlockedAsync(me);
        if (blocked.Count > 0)
            replies = replies.Where(r => r.username == null || !blocked.Contains(r.username)).ToList();

        return Ok(replies);
    }

    public record ReplyInput(string? Content, string? Name);

    // POST /comments/{commentId}/replies — add a reply (login enforced).
    [HttpPost("{commentId:int}/replies")]
    [Authorize]
    public async Task<IActionResult> AddReply(int commentId, [FromBody] ReplyInput input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var content = input?.Content?.Trim() ?? "";
        if (content.Length == 0)
            return BadRequest(new { success = false, message = "Missing comment ID or content." });
        if (moderation.Check(content).Flagged)
            return BadRequest(new { error = TextModerationService.Warning, reason = "language" });
        if (!await db.Comments.AnyAsync(c => c.CommentId == commentId))
            return NotFound(new { success = false, message = "Comment not found" });

        var reply = new Reply { CommentId = commentId, Username = me, Name = input!.Name, Content = content };
        db.Replies.Add(reply);
        await db.SaveChangesAsync();
        await db.Entry(reply).ReloadAsync();

        return Ok(new
        {
            success = true,
            reply = new { id = reply.ReplyId, username = reply.Username, name = reply.Name, content = reply.Content, createdAt = reply.CreatedAt },
        });
    }

    // DELETE /comments/{commentId}/replies/{replyId} — the reply's author, the parent comment's owner,
    // or an admin can delete it.
    [HttpDelete("{commentId:int}/replies/{replyId:int}")]
    [Authorize]
    public async Task<IActionResult> DeleteReply(int commentId, int replyId)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var reply = await db.Replies.FirstOrDefaultAsync(r => r.ReplyId == replyId);
        if (reply is null) return NotFound(new { error = "Reply not found" });

        var parentOwner = await db.Comments.Where(c => c.CommentId == reply.CommentId).Select(c => c.Username).FirstOrDefaultAsync();
        if (reply.Username != me && parentOwner != me && !IsAdmin(me)) return Forbid();

        db.Replies.Remove(reply);
        await db.SaveChangesAsync();
        return Ok(new { success = "Reply deleted successfully" });
    }
}
