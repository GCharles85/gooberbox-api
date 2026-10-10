using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("generate")]
[Authorize]
public class GenerateController(ImageGenService imageGen, SceneBreakdownService sceneBreakdown, FfmpegService ffmpeg) : ControllerBase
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
            return Ok(new { ffmpeg = true, version, videoBytes = bytes.Length });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    // POST /generate/video { dream, numScenes? } — the (nearly) full pipeline so far:
    // dream -> scenes (gpt-4) -> one image per scene (gpt-image-2) -> clip per scene -> concat.
    // Returns the mp4. Audio (TTS/music) and the S3 save (save_video_item) are still to come.
    [HttpPost("video")]
    public async Task<IActionResult> Video([FromBody] ScenesInput input, CancellationToken ct)
    {
        var dream = input?.Dream?.Trim() ?? "";
        if (dream.Length == 0) return BadRequest(new { error = "dream required" });

        var breakdown = await sceneBreakdown.GenerateAsync(dream, Math.Max(0, input!.NumScenes), ct);
        if (breakdown.Scenes.Count == 0)
            return UnprocessableEntity(new { error = "no scenes produced (is OPENAI_API_KEY set?)" });

        var dir = Path.Combine(Path.GetTempPath(), "gooberbox-video", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var clipScenes = new List<(string Image, int Seconds)>();
            foreach (var scene in breakdown.Scenes)
            {
                var sceneDir = Path.Combine(dir, $"scene_{scene.Number}");
                var images = await imageGen.GenerateSceneImagesAsync([scene.Prompt], sceneDir, ct);
                if (images.Count > 0)
                    clipScenes.Add((images[0], scene.Duration));
            }
            if (clipScenes.Count == 0)
                return UnprocessableEntity(new { error = "no images produced" });

            var final = await ffmpeg.BuildVideoAsync(clipScenes, dir, ct);
            var bytes = await System.IO.File.ReadAllBytesAsync(final, ct);
            return File(bytes, "video/mp4", "dream.mp4");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    public record ScenesInput(string? Dream, int NumScenes = 0);

    // POST /generate/scenes { dream, numScenes? } — dream -> structured scene breakdown (gpt-4).
    // First step of the generation pipeline; each scene's prompt feeds /generate/images.
    [HttpPost("scenes")]
    public async Task<IActionResult> Scenes([FromBody] ScenesInput input, CancellationToken ct)
    {
        var dream = input?.Dream?.Trim() ?? "";
        if (dream.Length == 0) return BadRequest(new { error = "dream required" });

        var result = await sceneBreakdown.GenerateAsync(dream, Math.Max(0, input!.NumScenes), ct);
        return Ok(new
        {
            numScenes = result.NumScenes,
            scenes = result.Scenes.Select(s => new { s.Number, s.Prompt, s.Narration, s.Duration }),
        });
    }

    public record ImagesInput(List<string>? Prompts);

    // POST /generate/images { prompts: [...] } — generate one frame per prompt (gpt-image-2).
    // Returns each frame as a data URL. This exercises the image-gen step of the pipeline on its own;
    // the full dream->video orchestrator will call ImageGenService directly.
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
