using GooberBox.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Services;

// Shared reads over user_relationships so the feed, comments, replies, and messaging all apply
// restrict/block the same way. Restrict is one-directional (owner's feed only); block is mutual.
public static class RelationshipQueries
{
    public const string Restrict = "restrict";
    public const string Block = "block";

    // Authors whose POSTS are hidden from `me`'s feed: everyone `me` restricted or blocked, plus everyone
    // who blocked `me` (block is mutual). Empty for anonymous viewers.
    public static async Task<HashSet<string>> FeedHiddenAuthorsAsync(this GooberBoxDbContext db, string me, CancellationToken ct = default)
    {
        var set = new HashSet<string>();
        if (string.IsNullOrEmpty(me)) return set;
        var rels = await db.UserRelationships
            .Where(r => r.OwnerUser == me || (r.TargetUser == me && r.Kind == Block))
            .Select(r => new { r.OwnerUser, r.TargetUser })
            .ToListAsync(ct);
        foreach (var r in rels)
            set.Add(r.OwnerUser == me ? r.TargetUser : r.OwnerUser);
        return set;
    }

    // Usernames mutually blocked with `me` (either direction). Their comments/replies are hidden from `me`
    // (restrict does NOT hide comments). Empty for anonymous viewers.
    public static async Task<HashSet<string>> MutualBlockedAsync(this GooberBoxDbContext db, string me, CancellationToken ct = default)
    {
        var set = new HashSet<string>();
        if (string.IsNullOrEmpty(me)) return set;
        var rows = await db.UserRelationships
            .Where(r => r.Kind == Block && (r.OwnerUser == me || r.TargetUser == me))
            .Select(r => new { r.OwnerUser, r.TargetUser })
            .ToListAsync(ct);
        foreach (var r in rows)
            set.Add(r.OwnerUser == me ? r.TargetUser : r.OwnerUser);
        return set;
    }

    // True if a block exists in either direction between a and b.
    public static Task<bool> IsBlockedEitherWayAsync(this GooberBoxDbContext db, string a, string b, CancellationToken ct = default) =>
        db.UserRelationships.AnyAsync(r => r.Kind == Block &&
            ((r.OwnerUser == a && r.TargetUser == b) || (r.OwnerUser == b && r.TargetUser == a)), ct);
}
