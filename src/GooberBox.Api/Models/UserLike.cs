using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `user_likes` table (shared with legacy PHP). Unique on (username, uploadId).
[Table("user_likes")]
public class UserLike
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("username")]
    public string Username { get; set; } = "";

    [Column("uploadId")]
    public string UploadId { get; set; } = "";
}
