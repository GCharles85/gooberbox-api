using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the `saved_items` table (per-user bookmarks). Mirrors UserLike: unique on (username, uploadId),
// no extra columns and no save-count on items — saves are private, there's nothing public to count.
// Ordering by Id DESC gives most-recently-saved first.
[Table("saved_items")]
public class SavedItem
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("username")]
    public string Username { get; set; } = "";

    [Column("uploadId")]
    public string UploadId { get; set; } = "";
}
