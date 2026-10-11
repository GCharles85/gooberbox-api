using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GooberBox.Api.Services;

public record Scene(int Number, string Prompt, string Narration, int Duration);
public record SceneBreakdown(int NumScenes, IReadOnlyList<Scene> Scenes);

// Port of the prompt -> scene-breakdown step in interpolation/dream2img_actual.php.
// Asks OpenAI chat (gpt-4) to turn a free-text prompt into a fixed-format list of scenes, then
// parses that text into structured scenes {number, image prompt, narration, duration}.
// NOTE: the legacy also folds voice/music instructions into the system prompt; those are deferred
// until the TTS/music steps are migrated. This covers the core dream -> scenes behavior.
public partial class SceneBreakdownService(HttpClient http, IConfiguration config, ILogger<SceneBreakdownService> logger)
{
    private const string Endpoint = "https://api.openai.com/v1/chat/completions";
    private const string Model = "gpt-4";

    private string? ApiKey =>
        config["OPENAI_API_KEY"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

    public async Task<SceneBreakdown> GenerateAsync(string prompt, int specifiedNumScenes, string? narrationGuidance = null, CancellationToken ct = default)
    {
        var messages = new[]
        {
            new { role = "system", content = BuildSystemPrompt(specifiedNumScenes, narrationGuidance) },
            new { role = "user", content = $"Generate creative scene breakdowns for this prompt: {prompt}" },
            new { role = "assistant", content = "I'll analyze your prompt and create scene breakdowns." },
            new { role = "user", content = "Please generate the scene breakdown now." },
        };

        var output = await CallChatAsync(messages, ct);

        // Number of Scenes: N  (clamped 2..8, like the legacy)
        var numScenes = 2;
        var countMatch = NumScenesRegex().Match(output);
        if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var n))
            numScenes = Math.Max(2, Math.Min(8, n));

        var scenes = new List<Scene>();
        foreach (Match m in SceneRegex().Matches(output))
        {
            var number = int.TryParse(m.Groups[1].Value, out var num) ? num : scenes.Count + 1;
            scenes.Add(new Scene(
                Number: number,
                Prompt: m.Groups[2].Value.Trim(),
                Narration: m.Groups[3].Value.Trim(),
                Duration: LeadingInt(m.Groups[4].Value, fallback: 10)));
        }

        logger.LogInformation("Dream breakdown: {Count} scenes (declared {Declared})", scenes.Count, numScenes);
        return new SceneBreakdown(numScenes, scenes);
    }

    private static string BuildSystemPrompt(int specifiedNumScenes, string? narrationGuidance)
    {
        var sb = new StringBuilder();
        sb.Append("You are a creative director that breaks a video prompt into vivid visual scenes. ");
        if (specifiedNumScenes > 0)
            sb.Append($"Create EXACTLY {specifiedNumScenes} scenes, numbered Scene 1 through Scene {specifiedNumScenes}, and set 'Number of Scenes:' to {specifiedNumScenes}. ");
        else
            sb.Append("Count the number of scenes (minimum 2, maximum 8) based on narrative transitions in the dream description. ");

        sb.Append("Output in EXACTLY this format:\n\n");
        sb.Append("Number of Scenes: [2-8]\n\n");
        sb.Append("Scene 1:\n");
        sb.Append("Image: [detailed image prompt for scene 1 — artistic style, lighting, mood, specific visual details]\n");
        sb.Append("Narration: [2-3 sentence narration, ~5-10 seconds when spoken]\n");
        sb.Append("Duration: [estimated seconds for this scene]\n\n");
        sb.Append("[Continue for all scenes...]\n\n");

        var sceneRule = specifiedNumScenes > 0 ? $"EXACTLY {specifiedNumScenes} scenes" : "between 2 and 8 scenes";
        sb.Append($"CRITICAL RULES: You MUST ALWAYS output the exact format above with {sceneRule} ");
        sb.Append("(Number of Scenes:, then Scene N: with Image:, Narration:, Duration: lines). ");
        sb.Append("NEVER ask for clarification, NEVER apologize, NEVER reply conversationally. ");
        sb.Append("If the prompt is short, vague, or a single phrase, creatively invent vivid, specific visual details to build a full video. ");
        if (!string.IsNullOrWhiteSpace(narrationGuidance))
            sb.Append($"For the narration, follow this guidance: {narrationGuidance.Trim()} ");
        sb.Append("Begin your reply with 'Number of Scenes:'.");
        return sb.ToString();
    }

    private async Task<string> CallChatAsync(object[] messages, CancellationToken ct)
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
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { model = Model, messages, temperature = 0.8 }),
                Encoding.UTF8, "application/json");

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

    // intval-style: take the leading integer (e.g. "10 seconds" -> 10), else the fallback.
    private static int LeadingInt(string? text, int fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var m = LeadingIntRegex().Match(text);
        return m.Success && int.TryParse(m.Value, out var v) ? v : fallback;
    }

    [GeneratedRegex(@"Number of Scenes:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NumScenesRegex();

    [GeneratedRegex(@"Scene\s+(\d+):\s*\n+Image:\s*([^\n]+)\s*\n+Narration:\s*([^\n]+(?:\n[^\n]+)*?)(?:\s*\n+Duration:\s*([^\n]+)|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SceneRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex LeadingIntRegex();
}
