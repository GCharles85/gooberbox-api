using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `Replies` table (replies to a comment). Shared with legacy PHP.
[Table("Replies")]
public class Reply
{
    [Key]
    [Column("ReplyID")]
    public int ReplyId { get; set; }

    [Column("CommentID")]
    public int CommentId { get; set; }

    [Column("Username")]
    public string? Username { get; set; }

    [Column("Name")]
    public string? Name { get; set; }

    [Column("Content")]
    public string Content { get; set; } = "";

    [Column("CreatedAt")]
    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
    public DateTime CreatedAt { get; set; }
}
