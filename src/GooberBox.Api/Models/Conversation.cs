using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `conversations` table (shared with legacy PHP).
[Table("conversations")]
public class Conversation
{
    [Key]
    [Column("conversation_id")]
    public int ConversationId { get; set; }

    [Column("created_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
    public DateTime CreatedAt { get; set; }
}
