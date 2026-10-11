using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("generate")]
[Authorize]
public class GenerateController(
    ImageGenService imageGen,
    SceneBreakdownService sceneBreakdown,
    FfmpegService ffmpeg,
    TtsService tts,
    MusicService music,
    VideoStoreService videoStore) : ControllerBase
{
    // GET /generate/selftest — confirm ffmpeg is present and the clip+concat path works end to end,
    // using blank frames (no OpenAI key / credits). Also the prod check that ffmpeg is on the box.
    [HttpGet("selftest")]
    public async Task<IActionResult> SelfTest(CancellationToken ct)
    {
        var (available, version) = await ffmpeg.ProbeAsync(ct);
        if (!available) return Ok(new { ffmpeg = false, version });

        var dir = Path.Combine(Path.GetTempPath(), "gooberbox-ffmpeg", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var f1 = Path.Combine(dir, "f1.png");
            var f2 = Path.Combine(dir, "f2.png");
            await System.IO.File.WriteAllBytesAsync(f1, BlankPng.Create(512, 512), ct);
            await System.IO.File.WriteAllBytesAsync(f2, BlankPng.Create(512, 512), ct);

            var final = await ffmpeg.BuildVideoAsync([(f1, 2), (f2, 3)], dir, ct);
            var bytes = await System.IO.File.ReadAllBytesAsync(final, ct);

            // Also exercise the audio-mux path with a synthesized silent track (no external APIs).
            var silence = Path.Combine(dir, "silence.wav");
            await ffmpeg.SynthSilenceAsync(1.5, silence, ct);
            var sceneWithAudio = Path.Combine(dir, "scene_audio.mp4");
            await ffmpeg.CreateSceneWithAudioAsync(f1, silence, musicPath: null, sceneWithAudio, sceneDuration: 2, ct: ct);
            var audioMux = await ffmpeg.HasAudioStreamAsync(sceneWithAudio, ct);

            // Exercise the finalize (volume boost + faststart) on the clip that has audio.
            var finalized = await ffmpeg.FinalizeAsync(sceneWithAudio, ct);
            var finalizeOk = await ffmpeg.HasAudioStreamAsync(finalized, ct);

            return Ok(new { ffmpeg = true, version, videoBytes = bytes.Length, audioMux, finalizeOk });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    public record VideoInput(
        string? Prompt, int NumScenes = 0, bool Voice = true, bool Music = false,
        string? VoiceId = null, bool Save = false, string? MusicPrompt = null, string? NarrationPrompt = null);

    // POST /generate/video { prompt, numScenes?, voice?, music?, voiceId?, musicPrompt?, narrationPrompt?, save? }:
    // prompt -> scenes (gpt-4) -> image per scene (gpt-image-2) -> optional narration (ElevenLabs) +
    // optional music (Stability) -> clip per scene with audio -> concat -> (save: S3 + items row). Returns the mp4
    // (or {uploadId,path,itemId} when save).
    [HttpPost("video")]
    public async Task<IActionResult> Video([FromBody] VideoInput input, CancellationToken ct)
    {
        var prompt = input?.Prompt?.Trim() ?? "";
        if (prompt.Length == 0) return BadRequest(new { error = "prompt required" });

        var breakdown = await sceneBreakdown.GenerateAsync(prompt, Math.Max(0, input!.NumScenes), input.NarrationPrompt, ct);
        if (breakdown.Scenes.Count == 0)
            return UnprocessableEntity(new { error = "no scenes produced (is OPENAI_API_KEY set?)" });

        var dir = Path.Combine(Path.GetTempPath(), "gooberbox-video", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);

            // One shared music track (sized to the whole video) if requested and the key is set.
            string? musicPath = null;
            if (input.Music)
            {
                var totalSeconds = Math.Max(1, breakdown.Scenes.Sum(s => s.Duration));
                var candidate = Path.Combine(dir, "music.wav");
                var musicText = string.IsNullOrWhiteSpace(input.MusicPrompt) ? prompt : input.MusicPrompt!.Trim();
                if (await music.GenerateAsync(musicText, totalSeconds, candidate, ct)) musicPath = candidate;
            }

            var clipScenes = new List<(string Image, int Seconds, string? Voice)>();
            foreach (var scene in breakdown.Scenes)
            {
                var sceneDir = Path.Combine(dir, $"scene_{scene.Number}");
                var images = await imageGen.GenerateSceneImagesAsync([scene.Prompt], sceneDir, ct);
                if (images.Count == 0) continue;

                string? voicePath = null;
                if (input.Voice && !string.IsNullOrWhiteSpace(scene.Narration))
                {
                    var candidate = Path.Combine(sceneDir, "voice.audio");
                    if (await tts.GenerateAsync(scene.Narration, candidate, input.VoiceId, ct)) voicePath = candidate;
                }
                clipScenes.Add((images[0], scene.Duration, voicePath));
            }
            if (clipScenes.Count == 0)
                return UnprocessableEntity(new { error = "no images produced" });

            var final = await ffmpeg.BuildVideoWithAudioAsync(clipScenes, musicPath, dir, ct);

            // Save to the feed: finalize + upload to S3 + insert the items row.
            if (input.Save)
            {
                var me = User.FindFirst("sub")?.Value ?? "anonymous";
                var saved = await videoStore.SaveAsync(final, me, prompt, ct);
                return Ok(new { status = "success", uploadId = saved.UploadId, path = saved.Path, itemId = saved.ItemId });
            }

            var bytes = await System.IO.File.ReadAllBytesAsync(final, ct);
            return File(bytes, "video/mp4", "video.mp4");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    public record ScenesInput(string? Prompt, int NumScenes = 0, string? NarrationPrompt = null);

    // POST /generate/scenes { prompt, numScenes? } — prompt -> structured scene breakdown (gpt-4).
    // First step of the generation pipeline; each scene's prompt feeds /generate/images.
    [HttpPost("scenes")]
    public async Task<IActionResult> Scenes([FromBody] ScenesInput input, CancellationToken ct)
    {
        var prompt = input?.Prompt?.Trim() ?? "";
        if (prompt.Length == 0) return BadRequest(new { error = "prompt required" });

        var result = await sceneBreakdown.GenerateAsync(prompt, Math.Max(0, input!.NumScenes), input.NarrationPrompt, ct);
        return Ok(new
        {
            numScenes = result.NumScenes,
            scenes = result.Scenes.Select(s => new { s.Number, s.Prompt, s.Narration, s.Duration }),
        });
    }

    public record ImagesInput(List<string>? Prompts);

    // POST /generate/images { prompts: [...] } — generate one frame per prompt (gpt-image-2).
    // Returns each frame as a data URL. This exercises the image-gen step of the pipeline on its own;
    // the full prompt->video flow (POST /generate/video) calls ImageGenService directly.
    [HttpPost("images")]
    public async Task<IActionResult> Images([FromBody] ImagesInput input, CancellationToken ct)
    {
        var prompts = (input?.Prompts ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToList();
        if (prompts.Count == 0) return BadRequest(new { error = "prompts required" });
        if (prompts.Count > 6) return BadRequest(new { error = "max 6 prompts" });

        var dir = Path.Combine(Path.GetTempPath(), "gooberbox-imggen", Guid.NewGuid().ToString("N"));
        try
        {
            var files = await imageGen.GenerateSceneImagesAsync(prompts, dir, ct);
            var frames = new List<object>();
            for (var i = 0; i < files.Count; i++)
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(files[i], ct);
                frames.Add(new { frame = i + 1, bytes = bytes.Length, dataUrl = $"data:image/png;base64,{Convert.ToBase64String(bytes)}" });
            }
            return Ok(new { count = frames.Count, frames });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
