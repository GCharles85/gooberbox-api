using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GooberBox.Api.Services;

// Port of interpolation/elevenlabs_tts/11labs_text_to_speech.php (generate_tts): narration audio
// from text via ElevenLabs. Uses the given voice id, else the first available voice, else a fallback.
public class TtsService(HttpClient http, IConfiguration config, ILogger<TtsService> logger)
{
    public const string DefaultVoiceId = "G3zrXA9moYrFCgwBAvxJ"; // W. Darth Oxley (legacy fallback)

    private static readonly Regex FemaleHint = new(
        @"\b(female|woman|women|girl|lady|she|her|hers|mrs|ms|miss|mother|mom|mum|sister|daughter|aunt|grandma|queen|princess|actress|waitress)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MaleHint = new(
        @"\b(male|man|men|boy|guy|dude|gentleman|he|him|his|mr|father|dad|brother|son|uncle|grandpa|king|prince|actor|waiter)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Desired gender for a speaker from its name + voiceHint ("female"/"male"/null when unclear).
    private static string? DesiredGender(string speaker, string? hint)
    {
        var t = $"{speaker} {hint}";
        var f = FemaleHint.IsMatch(t);
        var m = MaleHint.IsMatch(t);
        return f == m ? null : f ? "female" : "male"; // null if neither or both
    }

    // Assign a stable voice to each distinct speaker (first-appearance order), honoring the gender implied
    // by each speaker's name/voiceHint so a "two women" scene doesn't get a man's voice. Prefers an unused
    // voice of the right gender, falls back to the other gender, then any voice; cycles if short on voices.
    // Used by the hands-off multi-narrator path so each character keeps the same voice across scenes.
    public async Task<Dictionary<string, string>> AssignVoicesAsync(IEnumerable<NarrationLine> lines, CancellationToken ct = default)
    {
        var voices = (await ListVoicesAsync(ct)).Where(v => v.Id.Length > 0).ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Distinct speakers in first-appearance order, each with its first voiceHint.
        var speakers = new List<(string Speaker, string? Hint)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines)
        {
            var sp = (l?.Speaker ?? "").Trim();
            if (sp.Length == 0 || !seen.Add(sp)) continue;
            speakers.Add((sp, l!.VoiceHint));
        }
        if (speakers.Count == 0) return map;

        if (voices.Count == 0)
        {
            foreach (var (sp, _) in speakers) map[sp] = DefaultVoiceId;
            return map;
        }

        var female = new Queue<string>(voices.Where(v => v.Gender == "female").Select(v => v.Id));
        var male = new Queue<string>(voices.Where(v => v.Gender == "male").Select(v => v.Id));
        var any = new Queue<string>(voices.Select(v => v.Id));
        var used = new HashSet<string>();

        // First unused id from the preferred queues (in order), else cycle the first non-empty queue.
        string Pick(params Queue<string>[] prefs)
        {
            foreach (var q in prefs)
                for (var k = q.Count; k > 0; k--)
                {
                    var id = q.Dequeue();
                    q.Enqueue(id);
                    if (used.Add(id)) return id;
                }
            var src = Array.Find(prefs, q => q.Count > 0) ?? any;
            var pick = src.Dequeue();
            src.Enqueue(pick);
            return pick;
        }

        foreach (var (sp, hint) in speakers)
            map[sp] = DesiredGender(sp, hint) switch
            {
                "female" => Pick(female, any, male),
                "male" => Pick(male, any, female),
                _ => Pick(any),
            };
        return map;
    }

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
        voiceId ??= await PickFirstVoiceAsync(key, ct) ?? DefaultVoiceId;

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

    public record Voice(string Id, string Name, string Description, string? Gender = null);

    // ElevenLabs voices carry labels.gender ("male"/"female"); fall back to scanning name+description.
    private static string? VoiceGender(JsonElement v)
    {
        if (v.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object &&
            labels.TryGetProperty("gender", out var g) && g.ValueKind == JsonValueKind.String)
        {
            var val = g.GetString()?.Trim().ToLowerInvariant();
            if (val is "male" or "female") return val;
        }
        var text = $"{(v.TryGetProperty("name", out var n) ? n.GetString() : "")} {(v.TryGetProperty("description", out var d) ? d.GetString() : "")}";
        if (FemaleHint.IsMatch(text) && !MaleHint.IsMatch(text)) return "female";
        if (MaleHint.IsMatch(text) && !FemaleHint.IsMatch(text)) return "male";
        return null;
    }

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
                    return new Voice(id, name.Length > 0 ? name : id, desc.Length > 0 ? desc : "description not available", VoiceGender(v));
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
