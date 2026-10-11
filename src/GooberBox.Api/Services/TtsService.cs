using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GooberBox.Api.Services;

// Port of interpolation/elevenlabs_tts/11labs_text_to_speech.php (generate_tts): narration audio
// from text via ElevenLabs. Uses the given voice id, else the first available voice, else a fallback.
public class TtsService(HttpClient http, IConfiguration config, ILogger<TtsService> logger)
{
    private const string FallbackVoiceId = "G3zrXA9moYrFCgwBAvxJ"; // W. Darth Oxley (legacy fallback)

    private string? ApiKey =>
        config["ELEVENLABS_API_KEY"] ?? Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");

    public async Task<bool> GenerateAsync(string text, string outputPath, string? voiceId = null, CancellationToken ct = default)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("ELEVENLABS_API_KEY not set; cannot generate narration");
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        voiceId ??= await PickFirstVoiceAsync(key, ct) ?? FallbackVoiceId;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}");
            req.Headers.TryAddWithoutValidation("xi-api-key", key);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    text,
                    model_id = "eleven_multilingual_v2",
                    voice_settings = new { stability = 0.5, similarity_boost = 0.75 },
                }),
                Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogError("TTS failed ({Status}): {Body}", (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                return false;
            }

            await using var file = File.Create(outputPath);
            await resp.Content.CopyToAsync(file, ct);
            return true;
        }
        catch (Exception e)
        {
            logger.LogError(e, "TTS request error");
            return false;
        }
    }

    public record Voice(string Id, string Name, string Description);

    private static readonly Regex UrlRegex = new(@"\b(?:https?://|www\.)\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    // Clean voice text for display: drop URLs and control chars, collapse whitespace, cap length.
    private static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = UrlRegex.Replace(text, "");
        cleaned = new string(cleaned.Where(c => !char.IsControl(c)).ToArray());
        cleaned = WhitespaceRegex.Replace(cleaned, " ").Trim(' ', '-', '–', '—', ',', '.', ';', ':');
        return cleaned.Length > 140 ? cleaned[..140].TrimEnd() + "…" : cleaned;
    }

    // List the available ElevenLabs voices (id, name, sanitized description) for the narrator picker.
    public async Task<IReadOnlyList<Voice>> ListVoicesAsync(CancellationToken ct = default)
    {
        var key = ApiKey;
        if (string.IsNullOrEmpty(key)) return [];
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
            req.Headers.TryAddWithoutValidation("xi-api-key", key);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return [];

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("voices", out var voices)) return [];

            return voices.EnumerateArray()
                .Select(v =>
                {
                    var id = v.GetProperty("voice_id").GetString() ?? "";
                    var name = Sanitize(v.TryGetProperty("name", out var n) ? n.GetString() : "");
                    var desc = Sanitize(v.TryGetProperty("description", out var d) ? d.GetString() : "");
                    return new Voice(id, name.Length > 0 ? name : id, desc.Length > 0 ? desc : "description not available");
                })
                .Where(v => v.Id.Length > 0)
                .ToList();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not list ElevenLabs voices");
            return [];
        }
    }

    private async Task<string?> PickFirstVoiceAsync(string key, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
            req.Headers.TryAddWithoutValidation("xi-api-key", key);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("voices", out var voices) && voices.GetArrayLength() > 0)
                return voices[0].GetProperty("voice_id").GetString();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not list ElevenLabs voices; using fallback");
        }
        return null;
    }
}
