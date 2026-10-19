using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the `user_follows` table (directional: follower_user -> followed_user). Keyed by username to
// match the rest of the schema. UNIQUE(follower_user, followed_user) keeps follow/unfollow idempotent.
[Table("user_follows")]
public class UserFollow
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("follower_user")]
    public string FollowerUser { get; set; } = "";

    [Column("followed_user")]
    public string FollowedUser { get; set; } = "";
}
