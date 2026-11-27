using GooberBox.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Services;

// One post as a given viewer sees it — the single shape every post list returns (community, following,
// saved, mine, a user's profile, the single-post permalink). Serialized camelCase:
// { fileId, path, likes, uploadedBy, likedByMe, savedByMe, authorFollowedByMe }.
public record FeedItemDto(
    string FileId,
    string? Path,
    int Likes,
    string? UploadedBy,
    bool LikedByMe,
    bool SavedByMe,
    bool AuthorFollowedByMe);

// The viewer's likes, saves, and follows, loaded once per request and used to fill the per-viewer flags
// on each post. All sets are empty for an anonymous viewer, so every flag is false.
public sealed class ViewerSets(string me, HashSet<string> liked, HashSet<string> saved, HashSet<string> followed)
{
    // Usernames the viewer follows.
    public IReadOnlySet<string> Followed => followed;

    // Never "following" yourself, so the viewer's own posts always get false.
    public FeedItemDto ToFeedItem(string uploadId, string? path, int likes, string? uploadedBy) => new(
        uploadId,
        path,
        likes,
        uploadedBy,
        liked.Contains(uploadId),
        saved.Contains(uploadId),
        uploadedBy != null && uploadedBy != me && followed.Contains(uploadedBy));
}

public static class FeedItems
{
    public static async Task<ViewerSets> ViewerSetsAsync(this GooberBoxDbContext db, string me, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(me)) return new ViewerSets("", [], [], []);

        var liked = await db.UserLikes.Where(l => l.Username == me).Select(l => l.UploadId).ToListAsync(ct);
        var saved = await db.SavedItems.Where(s => s.Username == me).Select(s => s.UploadId).ToListAsync(ct);
        var followed = await db.UserFollows.Where(f => f.FollowerUser == me).Select(f => f.FollowedUser).ToListAsync(ct);
        return new ViewerSets(me, [.. liked], [.. saved], [.. followed]);
    }
}
