using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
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
            .Select(m => new { m.ConversationId, m.MessageId, m.SenderUser, m.ReceiverUser, m.Timestamp })
            .ToListAsync();

        var convos = mine
            .GroupBy(m => m.ConversationId!.Value)
            .Select(g =>
            {
                var last = g.OrderByDescending(x => x.MessageId).First();
                return new
                {
                    conversationId = g.Key,
                    participant = g.Select(x => x.SenderUser == me ? x.ReceiverUser : x.SenderUser).First(),
                    lastMessageTime = g.Max(x => x.Timestamp),
                    lastMessageId = last.MessageId, // for client-side unread tracking
                    lastSender = last.SenderUser,
                };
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

        if (await db.IsBlockedEitherWayAsync(me, other))
            return StatusCode(403, new { status = "failed", message = "You can't message this user." });

        // Existing conversation between the two (either direction)?
        var existing = await db.Messages
            .Where(m => m.ConversationId != null &&
                ((m.SenderUser == me && m.ReceiverUser == other) ||
                 (m.SenderUser == other && m.ReceiverUser == me)))
            .Select(m => m.ConversationId)
            .FirstOrDefaultAsync();

        if (existing != null)
            return Ok(new { status = "success", conversationId = existing.Value, isNew = false, username = other });

        // Create the empty conversation row; the caller sends the first real message right after, so we
        // no longer seed a "Conversation started" message (the UI opens a draft and creates on first send).
        var convo = new Conversation();
        db.Conversations.Add(convo);
        await db.SaveChangesAsync();

        return Ok(new { status = "success", conversationId = convo.ConversationId, isNew = true, username = other });
    }
}
