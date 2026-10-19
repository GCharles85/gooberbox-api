using System.Text;
using System.Text.Json;

namespace GooberBox.Api.Services;

// Orchestrates prompt -> scene breakdown. Owns the OpenAI HttpClient and the send; the request shape
// and the parsing live in an ISceneBreakdownStrategy chosen by the Features:AutoNarrationMusic flag:
//   OFF -> LegacyTextBreakdownStrategy (gpt-4, text + regex, original behavior).
//   ON  -> StructuredJsonBreakdownStrategy (gpt-4o-mini, strict JSON, model-authored narration + music).
// See migration/auto-narration-music-plan.md.
public class SceneBreakdownService(HttpClient http, IConfiguration config, ILogger<SceneBreakdownService> logger)
{
    private const string Endpoint = "https://api.openai.com/v1/chat/completions";

    private string? ApiKey =>
        config["OPENAI_API_KEY"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

    private bool AutoNarrationMusic => config.GetValue<bool>("Features:AutoNarrationMusic");

    public async Task<SceneBreakdown> GenerateAsync(string prompt, int specifiedNumScenes, string? narrationGuidance = null, CancellationToken ct = default)
    {
        // On the auto path the model authors narration/music, so any user guidance is dropped.
        ISceneBreakdownStrategy strategy = AutoNarrationMusic
            ? new StructuredJsonBreakdownStrategy()
            : new LegacyTextBreakdownStrategy();
        var guidance = AutoNarrationMusic ? null : narrationGuidance;

        var body = strategy.BuildRequestBody(prompt, specifiedNumScenes, guidance);
        var content = await CallChatAsync(body, ct);
        var breakdown = strategy.Parse(content);

        logger.LogInformation("Scene breakdown ({Mode}, auto={Auto}): {Count} scenes (declared {Declared})",
            breakdown.Mode, AutoNarrationMusic, breakdown.Scenes.Count, breakdown.NumScenes);
        return breakdown;
    }

    private async Task<string> CallChatAsync(object body, CancellationToken ct)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("OPENAI_API_KEY not set; cannot generate scene breakdown");
            return "";
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogError("Chat completion failed ({Status}): {Body}",
                    (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                return "";
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        }
        catch (Exception e)
        {
            logger.LogError(e, "Chat completion request error");
            return "";
        }
    }
}
