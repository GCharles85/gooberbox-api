using System.Net.Http.Headers;

namespace GooberBox.Api.Services;

// Port of interpolation/stability_text_to_music (generate_music): a background-music track from a
// text prompt via Stability's stable-audio-2 (multipart form, wav out).
public class MusicService(HttpClient http, IConfiguration config, ILogger<MusicService> logger)
{
    private string? ApiKey =>
        config["STABILITY_API_KEY"] ?? Environment.GetEnvironmentVariable("STABILITY_API_KEY");

    // A multipart field whose Content-Disposition name is explicitly QUOTED (name="x"). .NET emits bare
    // `name=x` for simple names, which Stability's strict parser rejects ("Content-Disposition … missing a
    // name" → 400). Quoting it is what actually makes the form parse. (No Content-Type on the part.)
    private static StringContent Field(string value, string name)
    {
        var c = new StringContent(value);
        c.Headers.ContentType = null;
        c.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = $"\"{name}\"" };
        return c;
    }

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
            // Quoted part names (Field) are the real fix; also use an explicit unquoted boundary since
            // .NET otherwise quotes it in the Content-Type. Verified: this form returns 200 + a wav.
            var boundary = $"----GooberBox{Guid.NewGuid():N}";
            using var form = new MultipartFormDataContent(boundary)
            {
                Field(prompt, "prompt"),
                Field(durationSeconds.ToString(), "duration"),
                Field("wav", "output_format"),
                Field("30", "steps"),
            };
            form.Headers.Remove("Content-Type");
            form.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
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
