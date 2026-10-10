using GooberBox.Api.Data;
using GooberBox.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("conversations")]
[Authorize]
public class ConversationsController(GooberBoxDbContext db) : ControllerBase
{
    // GET /conversations — conversations the current user is in, newest activity first.
    // Derived from `messages` (the `participants` table is unused), replacing get_conversations.php.
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var mine = await db.Messages
            .Where(m => m.ConversationId != null && (m.SenderUser == me || m.ReceiverUser == me))
            .Select(m => new { m.ConversationId, m.SenderUser, m.ReceiverUser, m.Timestamp })
            .ToListAsync();

        var convos = mine
            .GroupBy(m => m.ConversationId!.Value)
            .Select(g => new
            {
                conversationId = g.Key,
                participant = g.Select(x => x.SenderUser == me ? x.ReceiverUser : x.SenderUser).First(),
                lastMessageTime = g.Max(x => x.Timestamp),
            })
            .OrderByDescending(c => c.lastMessageTime)
            .ToList();

        return Ok(convos);
    }

    public record NewConversation(string? Username);

    // POST /conversations { username } — find-or-create a 1:1 conversation. Replaces create_conversation.php.
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] NewConversation input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var other = input?.Username?.Trim() ?? "";
        if (other.Length == 0)
            return BadRequest(new { status = "failed", message = "Missing username" });

        if (!await db.Users.AnyAsync(u => u.Username == other))
            return NotFound(new { status = "failed", message = "User not found" });

        // Existing conversation between the two (either direction)?
        var existing = await db.Messages
            .Where(m => m.ConversationId != null &&
                ((m.SenderUser == me && m.ReceiverUser == other) ||
                 (m.SenderUser == other && m.ReceiverUser == me)))
            .Select(m => m.ConversationId)
            .FirstOrDefaultAsync();

        if (existing != null)
            return Ok(new { status = "success", conversationId = existing.Value, isNew = false, username = other });

        await using var tx = await db.Database.BeginTransactionAsync();
        var convo = new Conversation();
        db.Conversations.Add(convo);
        await db.SaveChangesAsync();
        // Seed message so the conversation appears in list queries (which derive from messages).
        db.Messages.Add(new Message
        {
            ConversationId = convo.ConversationId,
            SenderUser = me,
            ReceiverUser = other,
            Content = "Conversation started",
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        return Ok(new { status = "success", conversationId = convo.ConversationId, isNew = true, username = other });
    }
}
