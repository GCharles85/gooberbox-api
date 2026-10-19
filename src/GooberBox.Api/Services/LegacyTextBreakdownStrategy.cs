using System.Text;
using System.Text.RegularExpressions;

namespace GooberBox.Api.Services;

// The original prompt -> scenes behavior (port of interpolation/dream2img_actual.php): gpt-4 is asked
// for a fixed free-text format, parsed with regex. One narration string per scene, no per-scene music.
// This is the flag-OFF path and is byte-for-byte the pre-refactor behavior.
public partial class LegacyTextBreakdownStrategy : ISceneBreakdownStrategy
{
    private const string Model = "gpt-4";

    public object BuildRequestBody(string prompt, int specifiedNumScenes, string? narrationGuidance)
    {
        var messages = new[]
        {
            new { role = "system", content = BuildSystemPrompt(specifiedNumScenes, narrationGuidance) },
            new { role = "user", content = $"Generate creative scene breakdowns for this prompt: {prompt}" },
            new { role = "assistant", content = "I'll analyze your prompt and create scene breakdowns." },
            new { role = "user", content = "Please generate the scene breakdown now." },
        };
        return new { model = Model, messages, temperature = 0.8 };
    }

    public SceneBreakdown Parse(string output)
    {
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
