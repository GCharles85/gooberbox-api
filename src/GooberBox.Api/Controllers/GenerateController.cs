using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("generate")]
[Authorize]
public class GenerateController(ImageGenService imageGen, SceneBreakdownService sceneBreakdown) : ControllerBase
{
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
