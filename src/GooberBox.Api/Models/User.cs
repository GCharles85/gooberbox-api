using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `Users` table (shared with the legacy PHP app).
// Column casing matters on Linux/RDS, so names are pinned explicitly.
[Table("Users")]
public class User
{
    [Key]
    [Column("UserID")]
    public int UserId { get; set; }

    [Column("Username")]
    public string Username { get; set; } = "";

    [Column("Email")]
    public string? Email { get; set; }

    [Column("PasswordHash")]
    public string PasswordHash { get; set; } = "";

    [Column("role")]
    public string Role { get; set; } = "user";
}
