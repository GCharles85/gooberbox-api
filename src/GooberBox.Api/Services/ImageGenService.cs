using System.Text;
using System.Text.Json;

namespace GooberBox.Api.Services;

// Port of interpolation/image_gen/gpt_image.php (generate_scene_images): turns a list of scene
// prompts into PNG frames via OpenAI's Images API (gpt-image-2), saved as frame_1.png, frame_2.png...
// Keeps the legacy fallback chain so a failed frame never breaks the sequence:
//   failed frame -> reuse previous frame -> pull a future frame -> blank black frame.
public class ImageGenService(HttpClient http, IConfiguration config, ILogger<ImageGenService> logger)
{
    private const string Endpoint = "https://api.openai.com/v1/images/generations";
    private const string Model = "gpt-image-2";

    private string? ApiKey =>
        config["OPENAI_API_KEY"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

    public async Task<List<string>> GenerateSceneImagesAsync(
        IReadOnlyList<string> prompts, string outputDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDir);
        var generated = new List<string>();

        for (var index = 0; index < prompts.Count; index++)
        {
            var framePath = Path.Combine(outputDir, $"frame_{index + 1}.png");

            var bytes = await TryGenerateAsync(prompts[index], ct);
            if (bytes is not null)
            {
                await File.WriteAllBytesAsync(framePath, bytes, ct);
                logger.LogInformation("Saved Frame {N}", index + 1);
                generated.Add(framePath);
                continue;
            }

            // Fallback 1: reuse the previous frame.
            if (index > 0)
            {
                var prev = Path.Combine(outputDir, $"frame_{index}.png");
                if (File.Exists(prev))
                {
                    File.Copy(prev, framePath, overwrite: true);
                    logger.LogWarning("Frame {N}: reused previous frame", index + 1);
                    generated.Add(framePath);
                    continue;
                }
            }

            // Fallback 2: pull a later frame (generating it early if needed).
            for (var j = index + 1; j < prompts.Count; j++)
            {
                var future = Path.Combine(outputDir, $"frame_{j + 1}.png");
                if (!File.Exists(future))
                {
                    var futureBytes = await TryGenerateAsync(prompts[j], ct);
                    if (futureBytes is not null)
                        await File.WriteAllBytesAsync(future, futureBytes, ct);
                }
                if (File.Exists(future))
                {
                    File.Copy(future, framePath, overwrite: true);
                    logger.LogWarning("Frame {N}: reused future frame", index + 1);
                    generated.Add(framePath);
                    break;
                }
            }
            if (generated.Contains(framePath)) continue;

            // Fallback 3: a blank black frame so the sequence stays intact.
            await File.WriteAllBytesAsync(framePath, BlankPng.Create(1024, 1024), ct);
            logger.LogWarning("Frame {N}: blank fallback", index + 1);
            generated.Add(framePath);
        }

        return generated;
    }

    // Returns the decoded PNG bytes, or null if the API call failed (so the caller can fall back).
    private async Task<byte[]?> TryGenerateAsync(string prompt, CancellationToken ct)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("OPENAI_API_KEY not set; cannot generate images");
            return null;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { model = Model, prompt, n = 1, size = "1024x1024" }),
                Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                var snippet = prompt.Length > 100 ? prompt[..100] + "..." : prompt;
                logger.LogError("Image gen failed ({Status}) for prompt '{Prompt}': {Body}",
                    (int)resp.StatusCode, snippet.ReplaceLineEndings(" "), body);
                // A content-moderation block is a real content issue — fail the whole generation with a
                // clear message instead of silently falling back to a blank frame.
                if (body.Contains("moderation_blocked", StringComparison.OrdinalIgnoreCase))
                    throw new ContentBlockedException("A scene in your prompt was blocked by the content safety system. Please try a different prompt.");
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString();
            return string.IsNullOrEmpty(b64) ? null : Convert.FromBase64String(b64);
        }
        catch (ContentBlockedException)
        {
            throw; // propagate so the generation fails with the moderation message
        }
        catch (Exception e)
        {
            logger.LogError(e, "Image gen request error");
            return null;
        }
    }
}

// Thrown when the content-safety system rejects a prompt/scene; surfaced to the user as the job error.
public class ContentBlockedException(string message) : Exception(message);
