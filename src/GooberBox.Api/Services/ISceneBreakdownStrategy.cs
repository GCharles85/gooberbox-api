namespace GooberBox.Api.Services;

// A scene's optional music (video-level default, or a per-scene override).
public record SceneMusic(bool Enabled, string Prompt);

// One spoken line: who says it, what, and an optional voice hint (used in Phase 2 to pick a voice per
// speaker). Phase 1 renders all of a scene's lines with a single voice.
public record NarrationLine(string Speaker, string Text, string? VoiceHint);

// A single scene. `Narration` is the flat text rendered by TTS (single voice in Phase 1). `Lines` and
// `Music` are only populated by the structured (auto) path; the legacy path leaves them null so the
// downstream ffmpeg/tts loop behaves exactly as before.
public record Scene(
    int Number, string Prompt, string Narration, int Duration,
    SceneMusic? Music = null, IReadOnlyList<NarrationLine>? Lines = null);

public record SceneBreakdown(
    int NumScenes, IReadOnlyList<Scene> Scenes, string Mode = "slideshow", SceneMusic? Music = null);

// Picks the OpenAI request shape (model + messages + optional response_format) and parses the reply into
// a SceneBreakdown. Two implementations, chosen by the Features:AutoNarrationMusic flag:
//   - LegacyTextBreakdownStrategy: gpt-4, free-text format, regex parse (the original behavior).
//   - StructuredJsonBreakdownStrategy: gpt-4o-mini, strict JSON schema, model-authored narration + music.
public interface ISceneBreakdownStrategy
{
    // The full chat-completions request body (serialized by the orchestrator).
    object BuildRequestBody(string prompt, int specifiedNumScenes, string? narrationGuidance);

    // Parse the model's message content into scenes. Returns an empty breakdown on unparseable output.
    SceneBreakdown Parse(string content);
}
