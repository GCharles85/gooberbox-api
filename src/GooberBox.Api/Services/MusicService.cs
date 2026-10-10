namespace GooberBox.Api.Services;

// Port of interpolation/stability_text_to_music (generate_music): a background-music track from a
// text prompt via Stability's stable-audio-2 (multipart form, wav out).
public class MusicService(HttpClient http, IConfiguration config, ILogger<MusicService> logger)
{
    private string? ApiKey =>
        config["STABILITY_API_KEY"] ?? Environment.GetEnvironmentVariable("STABILITY_API_KEY");

    public async Task<bool> GenerateAsync(string prompt, int durationSeconds, string outputPath, CancellationToken ct = default)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("STABILITY_API_KEY not set; cannot generate music");
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        try
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent(prompt), "prompt" },
                { new StringContent(durationSeconds.ToString()), "duration" },
                { new StringContent("wav"), "output_format" },
                { new StringContent("30"), "steps" },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.stability.ai/v2beta/audio/stable-audio-2/text-to-audio") { Content = form };
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            req.Headers.TryAddWithoutValidation("Accept", "audio/*");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogError("Music failed ({Status}): {Body}", (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                return false;
            }

            await using var file = File.Create(outputPath);
            await resp.Content.CopyToAsync(file, ct);
            return true;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Music request error");
            return false;
        }
    }
}
