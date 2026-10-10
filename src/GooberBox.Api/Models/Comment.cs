using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `Comments` table (shared with legacy PHP).
// NOTE: the `Name` column stores the post's uploadId — that's how a comment links to a post.
[Table("Comments")]
public class Comment
{
    [Key]
    [Column("CommentID")]
    public int CommentId { get; set; }

    [Column("Content")]
    public string Content { get; set; } = "";

    // DB column is `DEFAULT CURRENT_TIMESTAMP`; let MySQL set it (don't send 0001-01-01).
    [Column("CreatedAt")]
    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
    public DateTime CreatedAt { get; set; }

    [Column("Name")]
    public string? Name { get; set; }

    [Column("Username")]
    public string? Username { get; set; }
}
