using Amazon.S3;
using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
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
        await db.UserFollows.Where(f => f.FollowerUser == me || f.FollowedUser == me).ExecuteDeleteAsync(ct);
        await db.UserRelationships.Where(r => r.OwnerUser == me || r.TargetUser == me).ExecuteDeleteAsync(ct);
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

    // GET /users/{username} — a user's public profile: follower/following counts, post stats, and their
    // posts, plus viewer-relative flags. Anonymous allowed (action buttons are gated client-side).
    // Mutual block hides content entirely (posts empty, blocked flags set) so the UI can show a blocked
    // state. Restrict does NOT hide posts here — it's feed-only, and this page is opened deliberately.
    [HttpGet("{username}")]
    [AllowAnonymous]
    public async Task<IActionResult> Profile(string username, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var target = username.Trim();
        if (target.Length == 0) return BadRequest(new { error = "username required" });
        if (!await db.Users.AnyAsync(u => u.Username == target, ct))
            return NotFound(new { error = "User not found" });

        var relationship = "none";
        var blockedMe = false;
        var iBlockThem = false;
        if (me.Length > 0 && me != target)
        {
            var rels = await db.UserRelationships
                .Where(r => (r.OwnerUser == me && r.TargetUser == target) || (r.OwnerUser == target && r.TargetUser == me))
                .Select(r => new { r.OwnerUser, r.Kind })
                .ToListAsync(ct);
            var mine = rels.FirstOrDefault(r => r.OwnerUser == me);
            if (mine != null) relationship = mine.Kind;
            iBlockThem = mine?.Kind == RelationshipQueries.Block;
            blockedMe = rels.Any(r => r.OwnerUser == target && r.Kind == RelationshipQueries.Block);
        }

        var followedByMe = me.Length > 0 && me != target &&
            await db.UserFollows.AnyAsync(f => f.FollowerUser == me && f.FollowedUser == target, ct);
        var followers = await db.UserFollows.CountAsync(f => f.FollowedUser == target, ct);
        var following = await db.UserFollows.CountAsync(f => f.FollowerUser == target, ct);

        var hideContent = iBlockThem || blockedMe;
        object posts = Array.Empty<object>();
        var postCount = 0;
        long totalLikes = 0;
        if (!hideContent)
        {
            var liked = me.Length == 0 ? new HashSet<string>()
                : (await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync(ct)).ToHashSet();
            var saved = me.Length == 0 ? new HashSet<string>()
                : (await db.SavedItems.Where(s => s.Username == me).Select(s => s.UploadId).ToListAsync(ct)).ToHashSet();
            var items = await db.Items
                .Where(i => i.UploadId != null && i.UploadedBy == target)
                .OrderByDescending(i => i.Likes)
                .Select(i => new { i.UploadId, i.Path, i.Likes, i.UploadedBy })
                .ToListAsync(ct);
            postCount = items.Count;
            totalLikes = items.Sum(i => (long)i.Likes);
            posts = items.Select(i => new
            {
                fileId = i.UploadId,
                path = i.Path,
                likes = i.Likes,
                uploadedBy = i.UploadedBy,
                likedByMe = liked.Contains(i.UploadId!),
                savedByMe = saved.Contains(i.UploadId!),
            }).ToList();
        }

        return Ok(new
        {
            username = target,
            followers,
            following,
            postCount,
            totalLikes,
            posts,
            viewer = new { followedByMe, relationship, blockedMe },
        });
    }

    // GET /users/{username}/followers — usernames following {username}, most-recent first.
    [HttpGet("{username}/followers")]
    [AllowAnonymous]
    public Task<IActionResult> Followers(string username, CancellationToken ct) => FollowList(username, following: false, ct);

    // GET /users/{username}/following — usernames {username} follows, most-recent first.
    [HttpGet("{username}/following")]
    [AllowAnonymous]
    public Task<IActionResult> Following(string username, CancellationToken ct) => FollowList(username, following: true, ct);

    private async Task<IActionResult> FollowList(string username, bool following, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        var target = username.Trim();
        if (!await db.Users.AnyAsync(u => u.Username == target, ct))
            return NotFound(new { error = "User not found" });

        var query = following
            ? db.UserFollows.Where(f => f.FollowerUser == target).OrderByDescending(f => f.Id).Select(f => f.FollowedUser)
            : db.UserFollows.Where(f => f.FollowedUser == target).OrderByDescending(f => f.Id).Select(f => f.FollowerUser);
        var names = await query.Take(500).ToListAsync(ct);

        // A mutually-blocked user never shows in the viewer's lists.
        var blocked = await db.MutualBlockedAsync(me, ct);
        if (blocked.Count > 0) names = names.Where(n => !blocked.Contains(n)).ToList();

        return Ok(names);
    }

    // POST /users/{username}/follow — toggle following. Direction decided from the DB so it can't desync.
    [HttpPost("{username}/follow")]
    public async Task<IActionResult> Follow(string username, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();
        var target = username.Trim();
        if (target == me) return BadRequest(new { error = "You can't follow yourself" });
        if (!await db.Users.AnyAsync(u => u.Username == target, ct))
            return NotFound(new { error = "User not found" });
        if (await db.IsBlockedEitherWayAsync(me, target, ct))
            return StatusCode(403, new { error = "You can't follow this user" });

        var existing = await db.UserFollows.FirstOrDefaultAsync(f => f.FollowerUser == me && f.FollowedUser == target, ct);
        bool following;
        if (existing is null)
        {
            db.UserFollows.Add(new UserFollow { FollowerUser = me, FollowedUser = target });
            following = true;
        }
        else
        {
            db.UserFollows.Remove(existing);
            following = false;
        }
        await db.SaveChangesAsync(ct);

        var followers = await db.UserFollows.CountAsync(f => f.FollowedUser == target, ct);
        return Ok(new { following, followers });
    }

    public record RelationshipInput(string? Kind);

    // PUT /users/{username}/relationship { kind: "none"|"restrict"|"block" } — set how the current user
    // relates to {username}. "none" clears it. Blocking also removes any follow in both directions.
    [HttpPut("{username}/relationship")]
    public async Task<IActionResult> SetRelationship(string username, [FromBody] RelationshipInput input, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();
        var target = username.Trim();
        if (target == me) return BadRequest(new { error = "You can't set a relationship with yourself" });
        if (!await db.Users.AnyAsync(u => u.Username == target, ct))
            return NotFound(new { error = "User not found" });

        var kind = (input?.Kind ?? "").Trim().ToLowerInvariant();
        if (kind != "none" && kind != RelationshipQueries.Restrict && kind != RelationshipQueries.Block)
            return BadRequest(new { error = "kind must be none, restrict, or block" });

        var existing = await db.UserRelationships.FirstOrDefaultAsync(r => r.OwnerUser == me && r.TargetUser == target, ct);
        if (kind == "none")
        {
            if (existing != null)
            {
                db.UserRelationships.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            return Ok(new { relationship = "none" });
        }

        if (existing is null)
            db.UserRelationships.Add(new UserRelationship { OwnerUser = me, TargetUser = target, Kind = kind });
        else
            existing.Kind = kind;

        if (kind == RelationshipQueries.Block)
            await db.UserFollows.Where(f =>
                (f.FollowerUser == me && f.FollowedUser == target) ||
                (f.FollowerUser == target && f.FollowedUser == me)).ExecuteDeleteAsync(ct);

        await db.SaveChangesAsync(ct);
        return Ok(new { relationship = kind });
    }
}
