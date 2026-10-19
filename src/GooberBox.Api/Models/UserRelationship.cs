using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the `user_relationships` table: one row per (owner_user, target_user) with Kind "restrict" or
// "block" (mutually exclusive — setting one replaces the other). owner_user is who initiated it.
// Restrict is read one-way (hides the target's posts from the owner's feed only); block is read both ways.
[Table("user_relationships")]
public class UserRelationship
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("owner_user")]
    public string OwnerUser { get; set; } = "";

    [Column("target_user")]
    public string TargetUser { get; set; } = "";

    // "restrict" | "block"
    [Column("kind")]
    public string Kind { get; set; } = "";
}
