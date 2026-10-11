using System.Text;
using System.Text.Json;

namespace GooberBox.Api.Services;

// Port of src/ai_config.php (AIService.callOpenAI) used by the "AI Assistant" chat: a short, friendly
// reply from OpenAI chat given the recent conversation history.
public class AiChatService(HttpClient http, IConfiguration config, ILogger<AiChatService> logger)
{
    private const string Endpoint = "https://api.openai.com/v1/chat/completions";
    private const string Model = "gpt-3.5-turbo";
    private const string SystemMessage = "You're a friendly assistant in a chat app. Respond clearly and helpfully to user messages.";
    private const string ErrorReply = "Sorry, I encountered an error processing your request.";

    private string? ApiKey =>
        config["OPENAI_API_KEY"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

    public async Task<string> GenerateAsync(string conversationHistory, string userMessage, string receiver, CancellationToken ct = default)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("OPENAI_API_KEY not set; cannot generate AI reply");
            return ErrorReply;
        }

        var messages = new List<object> { new { role = "system", content = SystemMessage } };
        if (!string.IsNullOrEmpty(conversationHistory))
            messages.Add(new { role = "user", content = $"Here's my conversation history with {receiver}:\n{conversationHistory}" });
        messages.Add(new { role = "user", content = $"\"{userMessage}\"" });

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { model = Model, messages, max_tokens = 50, temperature = 0.7 }),
                Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogError("AI chat failed ({Status}): {Body}", (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                return ErrorReply;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim() ?? ErrorReply;
        }
        catch (Exception e)
        {
            logger.LogError(e, "AI chat request error");
            return ErrorReply;
        }
    }
}
