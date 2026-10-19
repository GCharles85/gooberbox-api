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
    VideoStoreService videoStore,
    GenerationJobs jobs,
    TextModerationService moderation,
    IConfiguration config,
    ILogger<GenerateController> logger) : ControllerBase
{
    private bool AutoNarrationMusic => config.GetValue<bool>("Features:AutoNarrationMusic");

    // GET /generate/config — feature flags the generate UI adapts to (e.g. hide the narration/music
    // direction inputs when the model authors them).
    [HttpGet("config")]
    [AllowAnonymous]
    public IActionResult GenConfig() => Ok(new { autoNarrationMusic = AutoNarrationMusic });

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
        string? Prompt, int NumScenes = 0, bool Voice = true, bool Music = false, string? VoiceId = null,
        bool Save = false, string? MusicPrompt = null, string? NarrationPrompt = null, string? JobId = null);

    // POST /generate/video { prompt, numScenes?, voice?, music?, voiceId?, musicPrompt?, narrationPrompt?, save?, jobId? }:
    // prompt -> scenes (gpt-4) -> image per scene (gpt-image-2) -> optional narration (ElevenLabs) +
    // optional music (Stability) -> clip per scene with audio -> concat -> (save: S3 + items row).
    // Runs under a registry token (NOT the request connection) so it survives a client reload and can be
    // cancelled via /generate/jobs/{jobId}/stop; poll /generate/jobs/{jobId} for status. See migration/video-generation.md.
    [HttpPost("video")]
    public async Task<IActionResult> Video([FromBody] VideoInput input)
    {
        var prompt = input?.Prompt?.Trim() ?? "";
        if (prompt.Length == 0) return BadRequest(new { error = "prompt required" });

        // Screen the prompt + optional narration/music prompts before spending any external API call.
        foreach (var t in new[] { input!.Prompt, input.NarrationPrompt, input.MusicPrompt })
            if (moderation.Check(t).Flagged)
                return BadRequest(new { error = TextModerationService.Warning, reason = "language" });

        var me = User.FindFirst("sub")?.Value ?? "anonymous";
        var jobId = string.IsNullOrWhiteSpace(input!.JobId) ? Guid.NewGuid().ToString("N") : input.JobId!.Trim();
        var ct = jobs.Register(jobId);

        var dir = Path.Combine(Path.GetTempPath(), "gooberbox-video", Guid.NewGuid().ToString("N"));
        try
        {
            var breakdown = await sceneBreakdown.GenerateAsync(prompt, Math.Max(0, input.NumScenes), input.NarrationPrompt, ct);
            if (breakdown.Scenes.Count == 0)
            {
                jobs.Fail(jobId, "no scenes produced");
                return UnprocessableEntity(new { jobId, error = "no scenes produced (is OPENAI_API_KEY set?)" });
            }

            Directory.CreateDirectory(dir);

            string final;
            if (AutoNarrationMusic)
            {
                // The model authored the narration + music. Screen that generated text before any
                // external spend (it's spoken/played in a public video — the moderation boundary).
                foreach (var scene in breakdown.Scenes)
                    if (moderation.Check(scene.Narration).Flagged ||
                        (scene.Music is { Enabled: true } sm && moderation.Check(sm.Prompt).Flagged))
                    {
                        jobs.Fail(jobId, "generated content flagged");
                        return UnprocessableEntity(new { jobId, error = TextModerationService.Warning, reason = "language" });
                    }
                if (breakdown.Music is { Enabled: true } vmod && moderation.Check(vmod.Prompt).Flagged)
                {
                    jobs.Fail(jobId, "generated content flagged");
                    return UnprocessableEntity(new { jobId, error = TextModerationService.Warning, reason = "language" });
                }

                // Hands-off: the breakdown drives everything — no user Voice/Music/voiceId gating. Assign a
                // stable voice to each distinct speaker so characters keep their voice across scenes.
                var voiceMap = await tts.AssignVoicesAsync(
                    breakdown.Scenes.SelectMany(s => s.Lines ?? []), ct);

                // Video-level score (the fallback for scenes without their own music), if the model enabled it.
                string? sharedMusic = null;
                if (breakdown.Music is { Enabled: true } vmusic)
                {
                    var totalSeconds = Math.Max(1, breakdown.Scenes.Sum(s => s.Duration));
                    var candidate = Path.Combine(dir, "music_shared.wav");
                    var text = string.IsNullOrWhiteSpace(vmusic.Prompt) ? prompt : vmusic.Prompt;
                    if (await music.GenerateAsync(text, totalSeconds, candidate, ct)) sharedMusic = candidate;
                }

                var clipScenes = new List<(string Image, int Seconds, string? Voice, string? Music)>();
                foreach (var scene in breakdown.Scenes)
                {
                    var sceneDir = Path.Combine(dir, $"scene_{scene.Number}");
                    var images = await imageGen.GenerateSceneImagesAsync([scene.Prompt], sceneDir, ct);
                    if (images.Count == 0) continue;

                    // One voice for a single speaker; a concatenated dialogue track for multiple speakers.
                    var voicePath = await BuildSceneVoiceAsync(scene, voiceMap, sceneDir, ct);

                    // Per-scene music: the scene's own track if it overrode it; else the video-level
                    // track; an explicit enabled=false leaves the scene silent of music.
                    string? sceneMusic = null;
                    if (scene.Music is { Enabled: true } smusic)
                    {
                        var candidate = Path.Combine(sceneDir, "music.wav");
                        var text = string.IsNullOrWhiteSpace(smusic.Prompt) ? prompt : smusic.Prompt;
                        if (await music.GenerateAsync(text, Math.Max(1, scene.Duration), candidate, ct)) sceneMusic = candidate;
                    }
                    else if (scene.Music is null)
                    {
                        sceneMusic = sharedMusic;
                    }

                    clipScenes.Add((images[0], scene.Duration, voicePath, sceneMusic));
                }
                if (clipScenes.Count == 0)
                {
                    jobs.Fail(jobId, "no images produced");
                    return UnprocessableEntity(new { jobId, error = "no images produced" });
                }
                final = await ffmpeg.BuildVideoWithAudioAsync(clipScenes, dir, ct);
            }
            else
            {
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
                    var spoken = NarrationText.Sanitize(scene.Narration); // strip non-spoken cues so TTS doesn't read them
                    if (input.Voice && spoken.Length > 0)
                    {
                        var candidate = Path.Combine(sceneDir, "voice.audio");
                        if (await tts.GenerateAsync(spoken, candidate, input.VoiceId, ct)) voicePath = candidate;
                    }
                    clipScenes.Add((images[0], scene.Duration, voicePath));
                }
                if (clipScenes.Count == 0)
                {
                    jobs.Fail(jobId, "no images produced");
                    return UnprocessableEntity(new { jobId, error = "no images produced" });
                }

                final = await ffmpeg.BuildVideoWithAudioAsync(clipScenes, musicPath, dir, ct);
            }

            if (input.Save)
            {
                // Don't interrupt the save itself (so it can't leave a half-uploaded object); instead, if
                // Stop landed during it, roll the save back — remove it from S3 + the feed.
                var saved = await videoStore.SaveAsync(final, me, prompt, CancellationToken.None);
                if (ct.IsCancellationRequested)
                {
                    await videoStore.UnsaveAsync(saved);
                    jobs.MarkCanceled(jobId);
                    return StatusCode(499, new { status = "canceled", jobId });
                }
                jobs.Complete(jobId, saved.UploadId);
                return Ok(new { status = "success", jobId, uploadId = saved.UploadId, path = saved.Path, itemId = saved.ItemId });
            }

            var bytes = await System.IO.File.ReadAllBytesAsync(final, ct);
            jobs.Complete(jobId, "");
            return File(bytes, "video/mp4", "video.mp4");
        }
        catch (OperationCanceledException)
        {
            jobs.MarkCanceled(jobId);
            logger.LogInformation("Generation {JobId} canceled", jobId);
            return StatusCode(499, new { status = "canceled", jobId });
        }
        catch (Exception e)
        {
            jobs.Fail(jobId, e.Message);
            logger.LogError(e, "Generation {JobId} failed", jobId);
            return StatusCode(500, new { status = "error", jobId, error = e.Message });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    // Build one scene's narration track from the model's per-speaker lines (hands-off path). One distinct
    // speaker -> a single TTS call in that speaker's voice; multiple speakers -> TTS each line in its own
    // voice and concatenate them into a dialogue track (CreateSceneWithAudioAsync then stretches the scene
    // to fit it). Narration is sanitized so the voice never reads non-spoken cues. Null = silent scene.
    private async Task<string?> BuildSceneVoiceAsync(Scene scene, IReadOnlyDictionary<string, string> voiceMap, string sceneDir, CancellationToken ct)
    {
        var lines = (scene.Lines ?? [])
            .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
            .ToList();

        // No per-speaker lines: fall back to the joined narration (single voice).
        if (lines.Count == 0)
        {
            var spoken = NarrationText.Sanitize(scene.Narration);
            if (spoken.Length == 0) return null;
            var candidate = Path.Combine(sceneDir, "voice.audio");
            return await tts.GenerateAsync(spoken, candidate, VoiceFor("Narrator", voiceMap), ct) ? candidate : null;
        }

        var distinct = lines.Select(l => l.Speaker).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (distinct <= 1)
        {
            var spoken = NarrationText.Sanitize(string.Join(" ", lines.Select(l => l.Text)));
            if (spoken.Length == 0) return null;
            var candidate = Path.Combine(sceneDir, "voice.audio");
            return await tts.GenerateAsync(spoken, candidate, VoiceFor(lines[0].Speaker, voiceMap), ct) ? candidate : null;
        }

        // Multiple speakers: one clip per line in its speaker's voice, then concatenate into a dialogue track.
        var linePaths = new List<string>();
        var i = 0;
        foreach (var line in lines)
        {
            var spoken = NarrationText.Sanitize(line.Text);
            if (spoken.Length == 0) continue;
            var p = Path.Combine(sceneDir, $"line_{i++}.audio");
            if (await tts.GenerateAsync(spoken, p, VoiceFor(line.Speaker, voiceMap), ct)) linePaths.Add(p);
        }
        if (linePaths.Count == 0) return null;
        var combined = Path.Combine(sceneDir, "voice_combined.wav");
        return await ffmpeg.CombineDialogueAsync(linePaths, combined, ct: ct);
    }

    private static string? VoiceFor(string? speaker, IReadOnlyDictionary<string, string> map) =>
        !string.IsNullOrWhiteSpace(speaker) && map.TryGetValue(speaker.Trim(), out var v) ? v : null;

    // GET /generate/voices — available narrator voices (id + name) for the narration picker.
    [HttpGet("voices")]
    public async Task<IActionResult> Voices(CancellationToken ct)
    {
        var voices = await tts.ListVoicesAsync(ct);
        return Ok(voices.Select(v => new { id = v.Id, name = v.Name, description = v.Description }));
    }

    // GET /generate/jobs/{jobId} — poll a generation's status: { status: running|done|error|canceled|unknown, uploadId?, error? }.
    [HttpGet("jobs/{jobId}")]
    public IActionResult JobStatus(string jobId) => Ok(jobs.Status(jobId));

    // POST /generate/jobs/{jobId}/stop — cancel a running generation (also kills its ffmpeg process).
    [HttpPost("jobs/{jobId}/stop")]
    public IActionResult StopJob(string jobId) => Ok(new { stopped = jobs.Cancel(jobId) });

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
            mode = result.Mode,
            music = result.Music,
            scenes = result.Scenes.Select(s => new { s.Number, s.Prompt, s.Narration, s.Duration, s.Music, lines = s.Lines }),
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
