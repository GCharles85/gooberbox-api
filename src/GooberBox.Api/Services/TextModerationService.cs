using System.Text;

namespace GooberBox.Api.Services;

public record ModerationResult(bool Flagged, string? Term = null);

// Local, offline dirty-input filter for text that is shown publicly or sent to an external API
// (comments, replies, feedback, generate prompts). NOT used on private messages. A deterrent, not
// airtight: it catches standalone banned words and common obfuscation (leetspeak, repeated letters,
// punctuation between letters), but it does NOT judge context — harassment/threats phrased without a
// flagged word slip through (a documented, accepted gap). See migration/content-moderation-plan.md.
public class TextModerationService
{
    // Shown to the user on a hit (never echoes the matched word).
    public const string Warning = "That contains language we don't allow here — please edit and try again.";

    private static readonly Dictionary<char, char> Leet = new()
    {
        ['0'] = 'o', ['1'] = 'i', ['3'] = 'e', ['4'] = 'a', ['5'] = 's', ['7'] = 't', ['@'] = 'a', ['$'] = 's',
    };

    public ModerationResult Check(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new ModerationResult(false);

        var spaced = Normalize(text);                       // canonical, spaces preserved
        var tokens = new HashSet<string>(spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var stripped = spaced.Replace(" ", "");             // joined form, for obfuscated long terms

        foreach (var term in BannedWords.Terms)
        {
            // Standalone word — safe even for short terms (a whole token, so no "Scunthorpe" substring hits).
            if (tokens.Contains(term)) return new ModerationResult(true, term);
            // Joined/spread obfuscation ("f.u.c.k", "f u c k"): only long terms, so short banned words
            // can't match inside ordinary words.
            if (term.Length >= 5 && stripped.Contains(term)) return new ModerationResult(true, term);
        }
        return new ModerationResult(false);
    }

    // lowercase -> leetspeak -> keep [a-z0-9] and spaces (drop other punctuation, so "f.u.c.k" -> "fuck")
    // -> collapse runs of 3+ identical chars to one ("fuuuck" -> "fuck"), keeping legit doubles.
    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var ch = char.ToLowerInvariant(raw);
            if (Leet.TryGetValue(ch, out var mapped)) ch = mapped;
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9')) sb.Append(ch);
            else if (char.IsWhiteSpace(ch)) sb.Append(' ');
        }
        return CollapseRuns(sb.ToString());
    }

    private static string CollapseRuns(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            var run = 1;
            while (i + 1 < s.Length && s[i + 1] == ch) { i++; run++; }
            sb.Append(ch, run >= 3 ? 1 : run);
        }
        return sb.ToString();
    }
}
