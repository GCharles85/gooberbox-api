using System.Text.Json;
using System.Text.Json.Serialization;

namespace GooberBox.Api.Services;

// The flag-ON path: the model authors narration AND music from the same prompt and returns strict JSON.
// Uses OpenAI Structured Outputs (response_format json_schema, strict) so parsing is deterministic —
// no regex. Requires gpt-4o-2024-08-06 / gpt-4o-mini or later (bare gpt-4 only does loose JSON mode).
// No user narration/music guidance is accepted on this path (the model writes everything).
public class StructuredJsonBreakdownStrategy : ISceneBreakdownStrategy
{
    // Pinned snapshot (cheapest model that supports strict structured outputs). Bump to gpt-4.1-mini
    // here if multi-scene / dialogue quality needs it — the contract is identical.
    private const string Model = "gpt-4o-mini-2024-07-18";

    public object BuildRequestBody(string prompt, int specifiedNumScenes, string? narrationGuidance)
    {
        // narrationGuidance is intentionally ignored: the flag-ON path does not accept user direction.
        var messages = new object[]
        {
            new { role = "system", content = BuildSystemPrompt(specifiedNumScenes) },
            new { role = "user", content = $"Prompt: {prompt}" },
        };
        return new
        {
            model = Model,
            messages,
            temperature = 0.8,
            response_format = ResponseFormat,
        };
    }

    public SceneBreakdown Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return new SceneBreakdown(0, []);
        JsonBreakdown? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<JsonBreakdown>(content, JsonOpts);
        }
        catch (JsonException)
        {
            return new SceneBreakdown(0, []);
        }
        if (parsed?.Scenes is null || parsed.Scenes.Count == 0) return new SceneBreakdown(0, []);

        var scenes = new List<Scene>(parsed.Scenes.Count);
        foreach (var s in parsed.Scenes)
        {
            var lines = (s.Narration ?? [])
                .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
                .Select(l => new NarrationLine(
                    string.IsNullOrWhiteSpace(l!.Speaker) ? "Narrator" : l.Speaker!.Trim(),
                    l.Text!.Trim(),
                    string.IsNullOrWhiteSpace(l.VoiceHint) ? null : l.VoiceHint!.Trim()))
                .ToList();

            scenes.Add(new Scene(
                Number: s.Number > 0 ? s.Number : scenes.Count + 1,
                Prompt: (s.Image ?? "").Trim(),
                // Phase 1: one voice per scene — render the lines as a single joined narration.
                Narration: string.Join(" ", lines.Select(l => l.Text)),
                Duration: s.Duration > 0 ? s.Duration : 10,
                Music: ToMusic(s.Music),
                Lines: lines));
        }

        var numScenes = parsed.NumScenes > 0 ? parsed.NumScenes : scenes.Count;
        var mode = parsed.Mode is "film" or "slideshow" ? parsed.Mode : "slideshow";
        return new SceneBreakdown(numScenes, scenes, mode, ToMusic(parsed.Music));
    }

    private static SceneMusic? ToMusic(JsonMusic? m) =>
        m is null ? null : new SceneMusic(m.Enabled, (m.Prompt ?? "").Trim());

    private static string BuildSystemPrompt(int specifiedNumScenes)
    {
        var count = specifiedNumScenes > 0
            ? $"Produce EXACTLY {specifiedNumScenes} scenes and set numScenes to {specifiedNumScenes}."
            : "Choose between 2 and 8 scenes based on the narrative, and set numScenes accordingly.";
        return
            "You are a creative director for an AI video generator. Turn the user's prompt into a video " +
            "broken into vivid visual scenes, and ALSO author the narration and music yourself — the user " +
            "gives no separate narration or music direction; their PROMPT is the only source of preferences. " +
            count + " " +
            "By DEFAULT author BOTH a spoken narration and a background music score: set the video-level " +
            "'music' enabled=true with a fitting prompt, and give each scene narration. Only leave a scene's " +
            "'narration' empty if the user's prompt asks for no narration/voiceover/silence; only set music " +
            "enabled=false everywhere if the prompt asks for no music or silence. If the prompt describes a " +
            "musical style or mood, use it as the music prompt. " +
            "When the prompt contains or implies a conversation or multiple characters, set mode \"film\" and " +
            "give each distinct character its OWN consistent 'speaker' name used across all scenes, with each " +
            "character's lines as separate 'narration' entries and a 'voiceHint' describing their voice. " +
            "The 'voiceHint' MUST state the speaker's gender first — \"female\" or \"male\" (e.g. \"female, " +
            "young, warm\" or \"male, older, gruff\") — so the right voice is chosen; match the gender the " +
            "prompt specifies. Reserve distinct speakers for genuinely different characters; otherwise set " +
            "mode \"slideshow\" with a single \"Narrator\" speaker. " +
            "For each scene write a detailed 'image' prompt (style, lighting, mood, specific detail), a " +
            "'duration' in seconds, an optional 'music' cue, and a 'narration' array of lines, each with a " +
            "'speaker' and 'text' (and an optional 'voiceHint'). " +
            "A narration line's 'text' is spoken WORD-FOR-WORD by a voice actor: write ONLY words meant to " +
            "be heard. Never put sound-effect descriptions, stage directions, parentheticals, bracketed " +
            "cues, or labels like 'SFX:'/'Narrator:' inside 'text' — e.g. never write \"bark, playful sound " +
            "effect\". Put delivery or tone in 'voiceHint' (which is not spoken); anything that should be an " +
            "actual sound belongs in the scene's 'music' cue or the 'image' prompt, never in the narration. " +
            "Use the video-level 'music' as the default " +
            "score; set a scene's 'music' only to override it, or null to use the default. Set enabled=false " +
            "when a scene should be silent of music. " +
            "Invent vivid, specific detail for short or vague prompts. Never ask for clarification, never " +
            "apologize, never reply with anything except the required JSON.";
    }

    // Strict JSON schema: every property must be listed in `required`; optional fields use nullable
    // unions ([..,"null"]); additionalProperties must be false everywhere.
    private static object MusicSchema => new
    {
        type = new[] { "object", "null" },
        additionalProperties = false,
        properties = new
        {
            enabled = new { type = "boolean" },
            prompt = new { type = "string" },
        },
        required = new[] { "enabled", "prompt" },
    };

    private static object ResponseFormat => new
    {
        type = "json_schema",
        json_schema = new
        {
            name = "scene_breakdown",
            strict = true,
            schema = new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    mode = new { type = "string", @enum = new[] { "slideshow", "film" } },
                    numScenes = new { type = "integer" },
                    music = MusicSchema,
                    scenes = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            properties = new
                            {
                                number = new { type = "integer" },
                                image = new { type = "string" },
                                duration = new { type = "integer" },
                                music = MusicSchema,
                                narration = new
                                {
                                    type = "array",
                                    items = new
                                    {
                                        type = "object",
                                        additionalProperties = false,
                                        properties = new
                                        {
                                            speaker = new { type = "string" },
                                            text = new { type = "string" },
                                            voiceHint = new { type = new[] { "string", "null" } },
                                        },
                                        required = new[] { "speaker", "text", "voiceHint" },
                                    },
                                },
                            },
                            required = new[] { "number", "image", "duration", "music", "narration" },
                        },
                    },
                },
                required = new[] { "mode", "numScenes", "music", "scenes" },
            },
        },
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    // DTOs matching the schema (nullable where the schema allows null).
    private sealed record JsonBreakdown(
        [property: JsonPropertyName("mode")] string? Mode,
        [property: JsonPropertyName("numScenes")] int NumScenes,
        [property: JsonPropertyName("music")] JsonMusic? Music,
        [property: JsonPropertyName("scenes")] List<JsonScene>? Scenes);

    private sealed record JsonScene(
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("image")] string? Image,
        [property: JsonPropertyName("duration")] int Duration,
        [property: JsonPropertyName("music")] JsonMusic? Music,
        [property: JsonPropertyName("narration")] List<JsonNarration>? Narration);

    private sealed record JsonMusic(
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("prompt")] string? Prompt);

    private sealed record JsonNarration(
        [property: JsonPropertyName("speaker")] string? Speaker,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("voiceHint")] string? VoiceHint);
}
