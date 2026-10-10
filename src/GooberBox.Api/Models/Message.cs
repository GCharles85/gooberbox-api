using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `messages` table (shared with legacy PHP). Lowercase name matters on RDS.
[Table("messages")]
public class Message
{
    [Key]
    [Column("message_id")]
    public int MessageId { get; set; }

    [Column("conversation_id")]
    public int? ConversationId { get; set; }

    [Column("sender_user")]
    public string SenderUser { get; set; } = "";

    [Column("receiver_user")]
    public string ReceiverUser { get; set; } = "";

    [Column("content")]
    public string? Content { get; set; }

    // DEFAULT CURRENT_TIMESTAMP — let MySQL set it.
    [Column("timestamp")]
    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
    public DateTime Timestamp { get; set; }
}
