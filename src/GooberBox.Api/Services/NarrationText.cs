using System.Text.RegularExpressions;

namespace GooberBox.Api.Services;

// Defensive cleanup of narration before TTS so the voice doesn't read non-spoken cues aloud (the
// "bark, playful sound effect" bug). The system prompt is the primary fix; this is belt-and-suspenders
// for the patterns models still slip in: bracketed/parenthetical asides and leading cue labels.
// Conservative — if stripping would empty the line, keep the original so TTS never gets empty text.
public static partial class NarrationText
{
    [GeneratedRegex(@"[\(\[\{][^\)\]\}]*[\)\]\}]", RegexOptions.Compiled)]
    private static partial Regex BracketedRegex();

    // Only known cue/speaker labels, so legitimate text like "Warning: stay back." is left alone.
    [GeneratedRegex(@"^\s*(?:sfx|fx|v\.?o\.?|voice[\s-]?over|narrator|narration|sound|music|ambien(?:ce|t)|cue|scene\s*\d*)\s*[:\-–—]\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LeadingCueRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var original = text.Trim();
        var s = BracketedRegex().Replace(original, " ");
        s = LeadingCueRegex().Replace(s, "");
        s = WhitespaceRegex().Replace(s, " ").Trim();
        return s.Length == 0 ? original : s;
    }
}
